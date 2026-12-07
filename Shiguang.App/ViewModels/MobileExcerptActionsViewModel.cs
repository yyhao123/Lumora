using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The excerpt card's long-press menu (excerpt-diary batch) —
/// deliberately a SEPARATE sheet from the diary card menu: an
/// excerpt is not an entry, so it gets only the actions that make
/// sense for it — 打开 / 复制引文 / 删除书摘 — and never 置顶/收藏.
/// Deleting here deletes the excerpt itself (hard delete, no
/// recycle bin — excerpts never had one), so the sheet runs a
/// two-step confirm in place. List refreshes and toasts are the
/// shell's job, raised through <see cref="Mutated"/> and
/// <see cref="ToastRequested"/>, mirroring the diary card actions.
/// </summary>
public sealed partial class MobileExcerptActionsViewModel : LocalizedViewModelBase
{
    private readonly IReaderRepository _readerRepository;
    private readonly ISecureClipboardService _clipboardService;

    [ObservableProperty]
    private bool _isSheetOpen;

    [ObservableProperty]
    private bool _isConfirmingDelete;

    [ObservableProperty]
    private string _sheetTitle = string.Empty;

    private MobileExcerptCardViewModel? _sheetCard;

    private Guid _suppressOpenExcerptId;

    public MobileExcerptActionsViewModel(
        IReaderRepository readerRepository,
        ISecureClipboardService clipboardService,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _readerRepository = readerRepository;
        _clipboardService = clipboardService;
    }

    /// <summary>The excerpt card the open menu acts on.</summary>
    public MobileExcerptCardViewModel? CurrentCard => _sheetCard;

    /// <summary>The action rows show until the delete confirm replaces them in the same sheet.</summary>
    public bool ShowActionRows => !IsConfirmingDelete;

    partial void OnIsConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowActionRows));
    }

    /// <summary>Raised when the menu's 打开 row is tapped; the shell opens the detail page.</summary>
    public event Action<MobileExcerptCardViewModel>? OpenRequested;

    /// <summary>Raised after the excerpt was deleted; the shell refreshes the diary stream.</summary>
    public event Func<Task>? Mutated;

    /// <summary>Raised when a brief confirmation / failure message should be shown.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>
    /// Called by the view when an excerpt card long-press fires: the
    /// card button's click (open detail) still lands when the finger
    /// lifts, so the very next open request for this excerpt is
    /// swallowed instead of opening the detail page over the menu.
    /// Same contract as the diary card actions' suppression: it
    /// lives for the menu session — armed here, consumed by the
    /// release click whenever the lift comes, cleared when the
    /// sheet closes. (The original one-second wall-clock TTL,
    /// counted from the tick, expired while the user was still
    /// holding and reading the menu, and the lift after that pause
    /// opened the page anyway — the diary card defect, fixed in
    /// the same round.)
    /// </summary>
    public void SuppressNextOpen(Guid excerptId)
    {
        _suppressOpenExcerptId = excerptId;
    }

    /// <summary>Consumes a pending open suppression for the excerpt, if one is active.</summary>
    public bool TryConsumeSuppression(Guid excerptId)
    {
        if (excerptId == _suppressOpenExcerptId && excerptId != Guid.Empty)
        {
            _suppressOpenExcerptId = Guid.Empty;
            return true;
        }

        return false;
    }

    partial void OnIsSheetOpenChanged(bool value)
    {
        if (!value)
        {
            _suppressOpenExcerptId = Guid.Empty;
        }
    }

    [RelayCommand]
    private void OpenSheet(MobileExcerptCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        _sheetCard = card;
        SheetTitle = card.SourceText;
        IsConfirmingDelete = false;
        IsSheetOpen = true;
    }

    /// <summary>Closes the menu without acting.</summary>
    public void CloseSheet()
    {
        IsSheetOpen = false;
        IsConfirmingDelete = false;
    }

    [RelayCommand]
    private void CloseExcerptSheet()
    {
        CloseSheet();
    }

    [RelayCommand]
    private void OpenDetail()
    {
        var card = _sheetCard;
        CloseSheet();
        if (card is not null)
        {
            OpenRequested?.Invoke(card);
        }
    }

    /// <summary>复制引文： the snapshot text, verbatim, through the ordinary clipboard (no sensitive flag, no auto-clear).</summary>
    [RelayCommand]
    private async Task CopyQuoteAsync()
    {
        var card = _sheetCard;
        CloseSheet();
        if (card is null)
        {
            return;
        }

        try
        {
            await _clipboardService.CopyTextAsync(card.Excerpt.Text);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Excerpt.Copied"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileExcerptActionsViewModel.CopyQuoteAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.CopyFailed"));
        }
    }

    [RelayCommand]
    private void RequestDelete()
    {
        IsConfirmingDelete = true;
    }

    [RelayCommand]
    private void CancelDelete()
    {
        IsConfirmingDelete = false;
    }

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        var card = _sheetCard;
        CloseSheet();
        if (card is null)
        {
            return;
        }

        try
        {
            await _readerRepository.DeleteExcerptAsync(card.ExcerptId);
            if (Mutated is { } handler)
            {
                await handler();
            }

            ToastRequested?.Invoke(Localizer.GetString("Mobile.Excerpt.Deleted"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileExcerptActionsViewModel.ConfirmDeleteAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.DeleteFailed"));
        }
    }
}
