using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using FuX.Core.Aot.Localization;
using Shiguang.Infrastructure.Data;

namespace Shiguang.App.ViewModels;

/// <summary>What a card action changed, so the shell can refresh the affected lists.</summary>
public sealed class CardMutatedEventArgs : EventArgs
{
    public CardMutatedEventArgs(bool entryDeleted)
    {
        EntryDeleted = entryDeleted;
    }

    /// <summary>True when the entry was (soft-)deleted; statistics change too in that case.</summary>
    public bool EntryDeleted { get; }
}

/// <summary>
/// The card long-press menu shared by the diary, favorites and review
/// streams: a centered dialog (eDiary's long-press form) with six actions —
/// 置顶 / 收藏 / 复制内容 / 设置标签 / 分享 / 移入回收站. Split out of
/// MobileMainViewModel (architecture review item #1). All mutations go
/// through the repositories — delete is the repository's soft delete
/// (DeletedAt), the exact path the desktop list uses, and tag edits use
/// the same <see cref="IDiaryTagRepository"/> calls as the entry info
/// page's tag sheet, so the two editors can never diverge. List refreshes
/// and toasts are the shell's job, raised through <see cref="Mutated"/>
/// and <see cref="ToastRequested"/> so ordering (refresh first, then the
/// confirmation toast) matches the pre-split behavior.
/// </summary>
public sealed partial class MobileCardActionsViewModel : LocalizedViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiaryTagRepository _tagRepository;
    private readonly IShareService _shareService;
    private readonly ISecureClipboardService _clipboardService;
    private readonly IDiaryEncryptionSession? _encryptionSession;

    [ObservableProperty]
    private bool _isCardSheetOpen;

    [ObservableProperty]
    private string _cardSheetTitle = string.Empty;

    [ObservableProperty]
    private bool _isCardTagPanelOpen;

    [ObservableProperty]
    private string _newTagName = string.Empty;

    private MobileEntryCardViewModel? _sheetCard;

    private List<DiaryTag> _allTags = [];
    private HashSet<Guid> _assignedTagIds = [];

    private Guid _suppressOpenEntryId;

    public MobileCardActionsViewModel(
        IDiaryRepository diaryRepository,
        IDiaryTagRepository tagRepository,
        IShareService shareService,
        ISecureClipboardService clipboardService,
        IFuXLocalizer? localizer = null,
        IDiaryEncryptionSession? encryptionSession = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository;
        _tagRepository = tagRepository;
        _shareService = shareService;
        _clipboardService = clipboardService;
        _encryptionSession = encryptionSession;
    }

    /// <summary>The card the open menu acts on (used by the shell's 信息 flow).</summary>
    public MobileEntryCardViewModel? CurrentCard => _sheetCard;

    /// <summary>Lock cleanup (C2 R4): menu, tag panel and the current card (title/snippet plaintext) all go.</summary>
    public void ClearForLock()
    {
        IsCardSheetOpen = false;
        IsCardTagPanelOpen = false;
        _sheetCard = null;
        CardSheetTitle = string.Empty;
        TagOptions.Clear();
        NewTagName = string.Empty;
        _allTags = [];
        _assignedTagIds = [];
    }

    public string CardSheetPinText => _sheetCard?.IsPinned == true
        ? Localizer.GetString("Mobile.Card.Unpin")
        : Localizer.GetString("Diary.Editor.Pin");

    public string CardSheetFavoriteText => _sheetCard?.IsFavorite == true
        ? Localizer.GetString("Mobile.Card.Unfavorite")
        : Localizer.GetString("Mobile.Editor.Favorite");

    /// <summary>Toggle chips of the card tag panel (same row type as the info page's tag sheet).</summary>
    public ObservableCollection<MobileTagEditOptionViewModel> TagOptions { get; } = [];

    /// <summary>Raised after a mutation has been persisted; the shell refreshes its lists.</summary>
    public event Func<CardMutatedEventArgs, Task>? Mutated;

    /// <summary>
    /// Typed unlock intent (C2 R1): copy / share while locked submit
    /// an intent; after unlock the shell returns to the source tab
    /// for a fresh confirmation — external side effects never
    /// auto-replay (R2.2).
    /// </summary>
    public event Action<BookUnlockIntent>? BookUnlockRequested;

    /// <summary>Raised when a brief confirmation / failure message should be shown.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>
    /// Called by the view when a card long-press fires: the card button's
    /// click (open entry) still lands when the finger lifts, so the very
    /// next open request for this entry is swallowed instead of opening
    /// the editor on top of the action menu.
    /// </summary>
    /// <remarks>
    /// The suppression lives for the MENU SESSION, not for a
    /// wall-clock window: it is armed here, consumed by the release
    /// click whenever that lift comes, and cleared when the sheet
    /// closes (see <see cref="OnIsCardSheetOpenChanged"/>) in case
    /// the click never arrived (capture lost to a scroll after the
    /// menu had already opened). The original one-second TTL —
    /// counted from the tick — expired while the user was still
    /// holding the press and reading the menu, so the lift after
    /// that pause opened the entry on top of the menu (device
    /// defect, reproduced in LongPressReleaseSuppressionTests).
    /// While the sheet is open no card click can reach the open
    /// path anyway (the overlay covers the stream; a backdrop
    /// press closes the sheet first and clears), so a session-long
    /// suppression cannot leak into a later genuine tap.
    /// </remarks>
    public void SuppressNextCardOpen(Guid entryId)
    {
        _suppressOpenEntryId = entryId;
    }

    /// <summary>Consumes a pending open suppression for the entry, if one is active.</summary>
    public bool TryConsumeSuppression(Guid entryId)
    {
        if (entryId == _suppressOpenEntryId && entryId != Guid.Empty)
        {
            _suppressOpenEntryId = Guid.Empty;
            return true;
        }

        return false;
    }

    partial void OnIsCardSheetOpenChanged(bool value)
    {
        if (!value)
        {
            // However the sheet went away — a menu row, the backdrop,
            // the close button — any suppression the release click
            // never consumed dies with it, so the next genuine tap
            // on the card opens normally.
            _suppressOpenEntryId = Guid.Empty;
        }
    }

    [RelayCommand]
    private void OpenCardActions(MobileEntryCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        _sheetCard = card;
        CardSheetTitle = card.Title;
        OnPropertyChanged(nameof(CardSheetPinText));
        OnPropertyChanged(nameof(CardSheetFavoriteText));
        IsCardSheetOpen = true;
    }

    /// <summary>Closes the menu without acting (also used by the shell's 信息 flow).</summary>
    public void CloseSheet()
    {
        IsCardSheetOpen = false;
    }

    [RelayCommand]
    private void CloseCardSheet()
    {
        CloseSheet();
    }

    [RelayCommand]
    private async Task ToggleCardPinAsync()
    {
        var card = _sheetCard;
        IsCardSheetOpen = false;
        if (card is null)
        {
            return;
        }

        try
        {
            var entry = await _diaryRepository.GetByIdAsync(card.EntryId);
            if (entry is null)
            {
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Missing"));
                return;
            }

            entry.IsPinned = !entry.IsPinned;
            // Phase 3 B2 (plan §六.2 / M12): pin is metadata only — it
            // must never go through SaveAsync, whose full-row write
            // would overwrite an encrypted entry's ciphertext with the
            // locked placeholder content.
            await _diaryRepository.UpdateMetadataAsync(entry);
            await RaiseMutatedAsync(entryDeleted: false);
            ToastRequested?.Invoke(Localizer.GetString(entry.IsPinned ? "Mobile.Card.Pinned" : "Mobile.Card.Unpinned"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.ToggleCardPinAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Failed"));
        }
    }

    [RelayCommand]
    private async Task ToggleCardFavoriteAsync()
    {
        var card = _sheetCard;
        IsCardSheetOpen = false;
        if (card is null)
        {
            return;
        }

        try
        {
            var entry = await _diaryRepository.GetByIdAsync(card.EntryId);
            if (entry is null)
            {
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Missing"));
                return;
            }

            entry.IsFavorite = !entry.IsFavorite;
            // Phase 3 B2 (plan §六.2 / M12): favorite is metadata only —
            // see ToggleCardPinAsync.
            await _diaryRepository.UpdateMetadataAsync(entry);
            await RaiseMutatedAsync(entryDeleted: false);
            ToastRequested?.Invoke(Localizer.GetString(entry.IsFavorite ? "Mobile.Card.Favorited" : "Mobile.Card.Unfavorited"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.ToggleCardFavoriteAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Failed"));
        }
    }

    /// <summary>
    /// 复制内容： the entry's title plus its full body as plain text —
    /// loaded from the repository (never the card's truncated snippet) and
    /// converted through the same stored-content → plain-text path the
    /// search index uses. Goes to the ordinary clipboard through the
    /// clipboard service's plain copy: no sensitive flag and no
    /// auto-clear, unlike the vault's secret copies.
    ///
    /// Phase 3 B4 (plan §六.4): disabled while locked for an encrypted
    /// entry — the content is not available, and copying just the
    /// title would mislead. The shell navigates to the unlock page.
    /// </summary>
    [RelayCommand]
    private async Task CopyCardContentAsync()
    {
        var card = _sheetCard;
        IsCardSheetOpen = false;
        if (card is null)
        {
            return;
        }

        try
        {
            var entry = await _diaryRepository.GetByIdAsync(card.EntryId);
            if (entry is null)
            {
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Missing"));
                return;
            }

            if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
            {
                BookUnlockRequested?.Invoke(new BookUnlockIntent(
                    BookUnlockIntentKind.CopyEntry, BookUnlockSource.DiaryTab, EntryId: entry.Id));
                return;
            }

            // Phase 3 B4.5: same gate as export / share (§六.4) — a
            // row whose ciphertext fails to decrypt has no body to
            // copy, and copying just the title would mislead.
            if (entry.DecryptionFailed)
            {
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.CopyUndecryptable"));
                return;
            }

            await _clipboardService.CopyTextAsync(BuildCopyText(entry));
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Copied"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.CopyCardContentAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.CopyFailed"));
        }
    }

    /// <summary>
    /// The clipboard text for 复制内容： the trimmed title, a blank line,
    /// then the body converted to plain text with ragged whitespace
    /// normalized (per-line trailing spaces dropped, runs of blank lines
    /// collapsed). An entry without a real title copies just its body.
    /// </summary>
    public static string BuildCopyText(DiaryEntry entry)
    {
        var plain = TextStatistics.ToPlainText(entry.Content, entry.EditorMode);
        var lines = new List<string>();
        foreach (var rawLine in plain.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 && (lines.Count == 0 || lines[^1].Length == 0))
            {
                continue; // leading blank, or a run of blanks collapsing into one
            }

            lines.Add(line);
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var body = string.Join("\n", lines);
        var title = string.IsNullOrWhiteSpace(entry.Title) ? string.Empty : entry.Title.Trim();
        if (title.Length == 0 || title == "Untitled")
        {
            return body;
        }

        return body.Length == 0 ? title : $"{title}\n\n{body}";
    }

    /// <summary>
    /// 分享： the same system text share the entry info page offers — the
    /// entry rendered by <see cref="EntryMarkdownExporter"/> with its tag
    /// names, handed to the platform share service.
    ///
    /// Phase 3 B4 (plan §六.4): disabled while locked for an encrypted
    /// entry, like 复制内容 above.
    /// </summary>
    [RelayCommand]
    private async Task ShareCardAsync()
    {
        var card = _sheetCard;
        IsCardSheetOpen = false;
        if (card is null)
        {
            return;
        }

        try
        {
            var entry = await _diaryRepository.GetByIdAsync(card.EntryId);
            if (entry is null)
            {
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Missing"));
                return;
            }

            if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
            {
                BookUnlockRequested?.Invoke(new BookUnlockIntent(
                    BookUnlockIntentKind.ShareEntry, BookUnlockSource.DiaryTab, EntryId: entry.Id));
                return;
            }

            var namesByEntry = await _tagRepository.GetTagNamesByEntryAsync();
            var tagNames = namesByEntry.TryGetValue(entry.Id, out var names) ? names : [];
            var markdown = EntryMarkdownExporter.Build(entry, tagNames);
            var title = UiFormat.Title(Localizer, entry.Title);
            var shared = await _shareService.ShareTextAsync(title, markdown);
            if (!shared)
            {
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.ShareUnavailable"));
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.ShareCardAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.ShareFailed"));
        }
    }

    [RelayCommand]
    private async Task DeleteCardAsync()
    {
        var card = _sheetCard;
        IsCardSheetOpen = false;
        if (card is null)
        {
            return;
        }

        try
        {
            // Repository soft delete (sets DeletedAt) — the same call the
            // desktop DiaryListViewModel delete command makes; the entry
            // lands in the recycle bin and can be restored from there.
            await _diaryRepository.DeleteAsync(card.EntryId);
            await RaiseMutatedAsync(entryDeleted: true);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Recycled"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.DeleteCardAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.DeleteFailed"));
        }
    }

    // ---- Tag panel ----
    // Opened from the menu's 设置标签 row: the menu closes and the panel
    // (a second centered dialog in the same overlay family) takes its
    // place. The load / toggle / save flow mirrors the entry info page's
    // tag sheet exactly — same repository calls, same diff-on-save — so
    // edits made here and edits made on the info page stay consistent.

    [RelayCommand]
    private async Task OpenCardTagsAsync()
    {
        var card = _sheetCard;
        IsCardSheetOpen = false;
        if (card is null)
        {
            return;
        }

        try
        {
            _allTags = [.. await _tagRepository.ListAsync()];
            var namesByEntry = await _tagRepository.GetTagNamesByEntryAsync();
            var names = namesByEntry.TryGetValue(card.EntryId, out var assigned) ? assigned : [];
            _assignedTagIds = _allTags
                .Where(tag => names.Contains(tag.Name))
                .Select(tag => tag.Id)
                .ToHashSet();

            TagOptions.Clear();
            foreach (var tag in _allTags)
            {
                TagOptions.Add(new MobileTagEditOptionViewModel(tag.Id, tag.Name, _assignedTagIds.Contains(tag.Id), isNew: false));
            }

            NewTagName = string.Empty;
            IsCardTagPanelOpen = true;
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.OpenCardTagsAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.TagsLoadFailed"));
        }
    }

    [RelayCommand]
    private void CloseCardTagPanel()
    {
        IsCardTagPanelOpen = false;
    }

    [RelayCommand]
    private void ToggleCardTagOption(MobileTagEditOptionViewModel? option)
    {
        if (option is not null)
        {
            option.IsSelected = !option.IsSelected;
        }
    }

    [RelayCommand]
    private void AddCardTag()
    {
        var name = NewTagName.Trim();
        if (name.Length == 0)
        {
            return;
        }

        var existing = TagOptions.FirstOrDefault(option => string.Equals(option.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.IsSelected = true;
        }
        else
        {
            TagOptions.Add(new MobileTagEditOptionViewModel(null, name, isSelected: true, isNew: true));
        }

        NewTagName = string.Empty;
    }

    [RelayCommand]
    private async Task SaveCardTagsAsync()
    {
        var card = _sheetCard;
        if (card is null)
        {
            IsCardTagPanelOpen = false;
            return;
        }

        try
        {
            foreach (var option in TagOptions)
            {
                if (option.IsSelected && (option.TagId is null || !_assignedTagIds.Contains(option.TagId.Value)))
                {
                    var tag = option.TagId is { } id
                        ? _allTags.First(candidate => candidate.Id == id)
                        : await _tagRepository.GetOrCreateAsync(option.Name);
                    await _tagRepository.AssignAsync(card.EntryId, tag.Id);
                }
                else if (!option.IsSelected && option.TagId is { } removedId && _assignedTagIds.Contains(removedId))
                {
                    await _tagRepository.RemoveAsync(card.EntryId, removedId);
                }
            }

            IsCardTagPanelOpen = false;
            await RaiseMutatedAsync(entryDeleted: false);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.TagsSaved"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.SaveCardTagsAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.TagsFailed"));
        }
    }

    private async Task RaiseMutatedAsync(bool entryDeleted)
    {
        if (Mutated is { } handler)
        {
            await handler(new CardMutatedEventArgs(entryDeleted));
        }
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(CardSheetPinText));
        OnPropertyChanged(nameof(CardSheetFavoriteText));
        base.OnLanguageChanged();
    }
}
