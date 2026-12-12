using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>One row of the recycle bin: a soft-deleted entry with its original date and deletion time.</summary>
public sealed partial class RecycleBinItemViewModel : ObservableObject
{
    private readonly IFuXLocalizer _localizer;
    private readonly DateOnly _diaryDate;
    private readonly DateTimeOffset? _deletedAt;

    public RecycleBinItemViewModel(DiaryEntry entry, IFuXLocalizer localizer)
    {
        _localizer = localizer;
        EntryId = entry.Id;
        _storedTitle = entry.Title;
        _diaryDate = entry.DiaryDate;
        _deletedAt = entry.DeletedAt;
        DecryptionFailed = entry.DecryptionFailed;
        // Same rule as the list / timeline / search marks: the
        // 「已加密」 mark shows only while the content is unavailable
        // (locked encrypted row — the repository returns empty
        // content for it). Unlocked, the row is readable and shows
        // no mark.
        IsLockedEncrypted = entry.IsEncrypted && string.IsNullOrEmpty(entry.Content);
    }

    public Guid EntryId { get; }

    /// <summary>True when the recycled row is ciphertext and currently locked (its content is unavailable).</summary>
    public bool IsLockedEncrypted { get; }

    /// <summary>True when the recycled row's ciphertext fails authentication.</summary>
    public bool DecryptionFailed { get; }

    /// <summary>
    /// The encryption mark for the row (Phase 3 B4, §六.4 — same rule
    /// as the list / timeline / search marks): a locked encrypted row
    /// shows 「已加密」, an undecryptable row shows 「无法解密」,
    /// anything else shows nothing.
    /// </summary>
    public string EncryptionStatusText => DecryptionFailed
        ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.UndecryptableSnippet
        : IsLockedEncrypted
            ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.EncryptedSnippet
            : string.Empty;

    public bool HasEncryptionStatus => EncryptionStatusText.Length > 0;

    private readonly string _storedTitle;

    public string Title => string.IsNullOrWhiteSpace(_storedTitle)
        ? _localizer.GetString("Mobile.Recycle.Untitled")
        : _storedTitle.Trim();

    /// <summary>The date the entry belongs to, in the current language's date pattern.</summary>
    public string DiaryDateText => UiFormat.Date(_localizer, _diaryDate);

    public string OriginalDateText => _localizer.GetFormatString("Mobile.Recycle.OriginalDate", DiaryDateText);

    /// <summary>When the entry was soft-deleted, in local time.</summary>
    public string DeletedAtText => _deletedAt is { } deletedAt
        ? _localizer.GetFormatString("Mobile.Recycle.DeletedAt", deletedAt.LocalDateTime)
        : string.Empty;

    /// <summary>Two-step guard for the destructive action: first tap arms, second tap purges.</summary>
    [ObservableProperty]
    private bool _confirmingDelete;

    public string DeleteButtonText => ConfirmingDelete
        ? _localizer.GetString("Mobile.Recycle.ConfirmPurge")
        : _localizer.GetString("Mobile.Recycle.Purge");

    partial void OnConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(DeleteButtonText));
    }

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DiaryDateText));
        OnPropertyChanged(nameof(OriginalDateText));
        OnPropertyChanged(nameof(DeletedAtText));
        OnPropertyChanged(nameof(DeleteButtonText));
    }
}

/// <summary>
/// The mobile recycle bin: soft-deleted entries (see
/// <see cref="IDiaryRepository.ListDeletedAsync"/>) can be restored to the
/// diary or purged for good. Purging is always a two-step action (tap to
/// arm, tap again to confirm), mirroring the vault's delete flow. The
/// shell opens this page from the 我的 tab and refreshes the diary lists
/// in response to <see cref="Mutated"/>.
/// </summary>
public sealed partial class MobileRecycleBinViewModel : LocalizedViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;

    [ObservableProperty]
    private bool _confirmingEmpty;

    public MobileRecycleBinViewModel(IDiaryRepository diaryRepository, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository;
    }

    public ObservableCollection<RecycleBinItemViewModel> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    /// <summary>Lock cleanup (C2 R4/R5.3): deleted-entry titles leave memory.</summary>
    public void ClearForLock()
    {
        Items.Clear();
        ConfirmingEmpty = false;
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
    }

    public bool IsEmpty => Items.Count == 0;

    public string EmptyButtonText => ConfirmingEmpty
        ? Localizer.GetString("Mobile.Recycle.ConfirmEmpty")
        : Localizer.GetString("Mobile.Recycle.EmptyBin");

    protected override void OnLanguageChanged()
    {
        foreach (var item in Items)
        {
            item.RefreshTexts();
        }

        base.OnLanguageChanged();
    }

    /// <summary>Raised for brief user feedback （已恢复 / 已彻底删除 …), surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>Raised after a restore / purge changed the live entry set, so the shell can refresh its lists.</summary>
    public event EventHandler? Mutated;

    partial void OnConfirmingEmptyChanged(bool value)
    {
        OnPropertyChanged(nameof(EmptyButtonText));
    }

    public async Task RefreshAsync()
    {
        try
        {
            var deleted = await _diaryRepository.ListDeletedAsync();
            Items.Clear();
            foreach (var entry in deleted)
            {
                Items.Add(new RecycleBinItemViewModel(entry, Localizer));
            }

            ConfirmingEmpty = false;
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileRecycleBinViewModel.RefreshAsync", ex);
        }
    }

    [RelayCommand]
    private async Task RestoreAsync(RecycleBinItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        await _diaryRepository.RestoreAsync(item.EntryId);
        await RefreshAsync();
        Mutated?.Invoke(this, EventArgs.Empty);
        ToastRequested?.Invoke(Localizer.GetString("Mobile.Recycle.Restored"));
    }

    [RelayCommand]
    private async Task DeleteAsync(RecycleBinItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (!item.ConfirmingDelete)
        {
            // Arm this row only; any other armed row (or an armed
            // empty-bin action) is reset so one stray tap can never purge.
            foreach (var other in Items)
            {
                other.ConfirmingDelete = false;
            }

            ConfirmingEmpty = false;
            item.ConfirmingDelete = true;
            return;
        }

        await _diaryRepository.DeletePermanentlyAsync(item.EntryId);
        await RefreshAsync();
        Mutated?.Invoke(this, EventArgs.Empty);
        ToastRequested?.Invoke(Localizer.GetString("Mobile.Recycle.Purged"));
    }

    [RelayCommand]
    private async Task EmptyAsync()
    {
        if (Items.Count == 0)
        {
            return;
        }

        if (!ConfirmingEmpty)
        {
            foreach (var item in Items)
            {
                item.ConfirmingDelete = false;
            }

            ConfirmingEmpty = true;
            return;
        }

        foreach (var item in Items.ToList())
        {
            await _diaryRepository.DeletePermanentlyAsync(item.EntryId);
        }

        await RefreshAsync();
        Mutated?.Invoke(this, EventArgs.Empty);
        ToastRequested?.Invoke(Localizer.GetString("Mobile.Recycle.Emptied"));
    }
}
