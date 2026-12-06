using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Repositories;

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
/// The card long-press action sheet （置顶 / 收藏 / 信息 / 删除） shared by
/// the diary, favorites and review streams. Split out of
/// MobileMainViewModel (architecture review item #1). All mutations go
/// through IDiaryRepository — delete is the repository's soft delete
/// (DeletedAt), the exact path the desktop list uses. List refreshes and
/// toasts are the shell's job, raised through <see cref="Mutated"/> and
/// <see cref="ToastRequested"/> so ordering (refresh first, then the
/// confirmation toast) matches the pre-split behavior.
/// </summary>
public sealed partial class MobileCardActionsViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;

    [ObservableProperty]
    private bool _isCardSheetOpen;

    [ObservableProperty]
    private string _cardSheetTitle = string.Empty;

    private MobileEntryCardViewModel? _sheetCard;

    private Guid _suppressOpenEntryId;

    private DateTimeOffset _suppressOpenUntil;

    public MobileCardActionsViewModel(IDiaryRepository diaryRepository)
    {
        _diaryRepository = diaryRepository;
    }

    /// <summary>The card the open sheet acts on (used by the shell's 信息 flow).</summary>
    public MobileEntryCardViewModel? CurrentCard => _sheetCard;

    public string CardSheetPinText => _sheetCard?.IsPinned == true ? "取消置顶" : "置顶";

    public string CardSheetFavoriteText => _sheetCard?.IsFavorite == true ? "取消收藏" : "收藏";

    /// <summary>Raised after a mutation has been persisted; the shell refreshes its lists.</summary>
    public event Func<CardMutatedEventArgs, Task>? Mutated;

    /// <summary>Raised when a brief confirmation / failure message should be shown.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>
    /// Called by the view when a card long-press fires: the card button's
    /// click (open entry) still lands when the finger lifts, so the very
    /// next open request for this entry is swallowed instead of opening
    /// the editor on top of the action sheet.
    /// </summary>
    public void SuppressNextCardOpen(Guid entryId)
    {
        _suppressOpenEntryId = entryId;
        _suppressOpenUntil = DateTimeOffset.UtcNow.AddSeconds(1);
    }

    /// <summary>Consumes a pending open suppression for the entry, if one is active.</summary>
    public bool TryConsumeSuppression(Guid entryId)
    {
        if (entryId == _suppressOpenEntryId && DateTimeOffset.UtcNow < _suppressOpenUntil)
        {
            _suppressOpenEntryId = Guid.Empty;
            return true;
        }

        return false;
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

    /// <summary>Closes the sheet without acting (also used by the shell's 信息 flow).</summary>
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
                ToastRequested?.Invoke("日记不存在");
                return;
            }

            entry.IsPinned = !entry.IsPinned;
            await _diaryRepository.SaveAsync(entry);
            await RaiseMutatedAsync(entryDeleted: false);
            ToastRequested?.Invoke(entry.IsPinned ? "已置顶" : "已取消置顶");
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.ToggleCardPinAsync", ex);
            ToastRequested?.Invoke("操作失败");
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
                ToastRequested?.Invoke("日记不存在");
                return;
            }

            entry.IsFavorite = !entry.IsFavorite;
            await _diaryRepository.SaveAsync(entry);
            await RaiseMutatedAsync(entryDeleted: false);
            ToastRequested?.Invoke(entry.IsFavorite ? "已收藏" : "已取消收藏");
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.ToggleCardFavoriteAsync", ex);
            ToastRequested?.Invoke("操作失败");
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
            // desktop DiaryListViewModel delete command makes; the row is
            // recoverable from the recycle bin in a later phase.
            await _diaryRepository.DeleteAsync(card.EntryId);
            await RaiseMutatedAsync(entryDeleted: true);
            ToastRequested?.Invoke("已删除");
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileCardActionsViewModel.DeleteCardAsync", ex);
            ToastRequested?.Invoke("删除失败");
        }
    }

    private async Task RaiseMutatedAsync(bool entryDeleted)
    {
        if (Mutated is { } handler)
        {
            await handler(new CardMutatedEventArgs(entryDeleted));
        }
    }
}
