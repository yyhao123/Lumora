using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The excerpt detail page (excerpt-diary batch): a full-screen page
/// at the entry info page's level in the mobile shell. Source header
/// （《书名》 · 章名 + 摘录时间）, the quoted snapshot as a read-only
/// quote block, and below it the user's own annotation （批注） — a
/// plain-text editor over the excerpt's Note column. The quote is a
/// quotation and the note is the text: the quote can never be edited
/// here (editing it would destroy the snapshot's value), the note is
/// edited in place with the diary app's standing save discipline —
/// 800 ms debounce auto-save plus a flush when the page closes.
/// Jumping back to the source passage is coordinated by the shell
/// (it owns the reader session); this view-model only raises
/// <see cref="JumpRequested"/>.
/// </summary>
public sealed partial class MobileExcerptDetailViewModel : LocalizedViewModelBase
{
    /// <summary>Soft cap for a note: generous for any annotation, stops a whole chapter pasted by accident.</summary>
    public const int MaxNoteLength = 5000;

    private static readonly TimeSpan DefaultNoteSaveDebounce = TimeSpan.FromMilliseconds(800);

    private readonly IReaderRepository _readerRepository;
    private readonly ISecureClipboardService _clipboardService;
    private readonly TimeSpan _noteSaveDebounce;

    private ReaderExcerptRecord? _excerpt;

    private bool _loading;

    private bool _noteDirty;

    private CancellationTokenSource? _pendingSave;

    [ObservableProperty]
    private string _noteText = string.Empty;

    [ObservableProperty]
    private string _noteStatusText = string.Empty;

    [ObservableProperty]
    private bool _isConfirmingDelete;

    public MobileExcerptDetailViewModel(
        IReaderRepository readerRepository,
        ISecureClipboardService clipboardService)
        : this(readerRepository, clipboardService, DefaultNoteSaveDebounce)
    {
    }

    /// <summary>Test seam: a shorter debounce so save timing is observable without wall-clock waits.</summary>
    public MobileExcerptDetailViewModel(
        IReaderRepository readerRepository,
        ISecureClipboardService clipboardService,
        TimeSpan noteSaveDebounce)
        : base(LocalizationService.Instance)
    {
        _readerRepository = readerRepository;
        _clipboardService = clipboardService;
        _noteSaveDebounce = noteSaveDebounce;
    }

    /// <summary>The excerpt on display; null before the first load.</summary>
    public ReaderExcerptRecord? Excerpt => _excerpt;

    public bool HasExcerpt => _excerpt is not null;

    /// <summary>Source line for the header: 《书名》 · 章名 (empty title snapshot renders 《佚名》).</summary>
    public string SourceText => _excerpt is null
        ? string.Empty
        : new MobileExcerptCardViewModel(_excerpt).SourceText;

    /// <summary>The quoted snapshot, in full — the detail page never truncates the quote.</summary>
    public string QuoteText => _excerpt?.Text ?? string.Empty;

    public string CreatedText => _excerpt is null
        ? string.Empty
        : LocalizationService.Instance.GetFormatString("Mobile.Excerpt.Created", _excerpt.CreatedAt.LocalDateTime);

    /// <summary>"批注于 …" line, shown once a note edit is on record.</summary>
    public string NoteUpdatedText => _excerpt?.NoteUpdatedAt is { } updated
        ? LocalizationService.Instance.GetFormatString("Mobile.Excerpt.Noted", updated.LocalDateTime)
        : string.Empty;

    public bool HasNoteUpdated => _excerpt?.NoteUpdatedAt is not null;

    /// <summary>True while the excerpt's book still exists and 跳回原文 can run.</summary>
    public bool CanJump => _excerpt?.BookExists == true;

    /// <summary>Shown in place of the jump action for orphan excerpts.</summary>
    public bool ShowBookDeleted => _excerpt is not null && !_excerpt.BookExists;

    /// <summary>The delete row shows until its in-page confirm replaces it.</summary>
    public bool ShowDeleteRow => !IsConfirmingDelete;

    partial void OnIsConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDeleteRow));
    }

    /// <summary>Raised when a brief confirmation / failure message should be shown.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>Raised after the excerpt was deleted from this page; the shell closes the page and refreshes.</summary>
    public event Func<Task>? Deleted;

    /// <summary>Raised by 跳回原文； the shell coordinates closing this page, opening the book and jumping.</summary>
    public event Action<ReaderExcerptRecord>? JumpRequested;

    /// <summary>
    /// Lock cleanup (C2 R4): the excerpt snapshot is plaintext — the
    /// quote, its note and any pending note save all go. (The note
    /// debounce is cancelled, not flushed: flushing would write
    /// diary-adjacent plaintext during the lock transition.)
    /// </summary>
    public void ClearForLock()
    {
        CancelPendingSave();
        _excerpt = null;
        _noteDirty = false;
        IsConfirmingDelete = false;
        NoteText = string.Empty;
        NoteStatusText = string.Empty;
        OnPropertyChanged(nameof(Excerpt));
        OnPropertyChanged(nameof(HasExcerpt));
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(QuoteText));
        OnPropertyChanged(nameof(CreatedText));
        OnPropertyChanged(nameof(NoteUpdatedText));
        OnPropertyChanged(nameof(HasNoteUpdated));
        OnPropertyChanged(nameof(CanJump));
        OnPropertyChanged(nameof(ShowBookDeleted));
    }

    /// <summary>Loads an excerpt into the page, discarding any unsaved note state of the previous one.</summary>
    public void Load(ReaderExcerptRecord excerpt)
    {
        ArgumentNullException.ThrowIfNull(excerpt);
        CancelPendingSave();
        _excerpt = excerpt;
        _noteDirty = false;
        IsConfirmingDelete = false;
        NoteStatusText = string.Empty;

        _loading = true;
        NoteText = excerpt.Note ?? string.Empty;
        _loading = false;

        OnPropertyChanged(nameof(Excerpt));
        OnPropertyChanged(nameof(HasExcerpt));
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(QuoteText));
        OnPropertyChanged(nameof(CreatedText));
        OnPropertyChanged(nameof(NoteUpdatedText));
        OnPropertyChanged(nameof(HasNoteUpdated));
        OnPropertyChanged(nameof(CanJump));
        OnPropertyChanged(nameof(ShowBookDeleted));
    }

    partial void OnNoteTextChanged(string value)
    {
        if (_loading || _excerpt is null)
        {
            return;
        }

        _noteDirty = true;
        NoteStatusText = string.Empty;
        ScheduleNoteSave();
    }

    private void ScheduleNoteSave()
    {
        CancelPendingSave();
        var source = new CancellationTokenSource();
        _pendingSave = source;
        _ = SaveNoteAfterDelayAsync(source.Token);
    }

    private async Task SaveNoteAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_noteSaveDebounce, cancellationToken);
            await SaveNoteAsync();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer edit or by the page closing (which flushes).
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileExcerptDetailViewModel.SaveNoteAfterDelayAsync", ex);
        }
    }

    private void CancelPendingSave()
    {
        _pendingSave?.Cancel();
        _pendingSave?.Dispose();
        _pendingSave = null;
    }

    /// <summary>
    /// Persists the note if it changed: the Note column of the same
    /// record (the repository upsert already carries it), stamped
    /// with the edit time. Overlong notes are truncated at the cap
    /// with a toast, per the evaluation's soft-limit ruling.
    /// </summary>
    public async Task SaveNoteAsync()
    {
        if (_excerpt is null || !_noteDirty)
        {
            return;
        }

        var text = NoteText;
        if (text.Length > MaxNoteLength)
        {
            text = text[..MaxNoteLength];
            _loading = true;
            NoteText = text;
            _loading = false;
            ToastRequested?.Invoke(Localizer.GetFormatString("Mobile.Excerpt.Truncated", MaxNoteLength));
        }

        try
        {
            _excerpt.Note = text.Length == 0 ? null : text;
            _excerpt.NoteUpdatedAt = DateTimeOffset.UtcNow;
            await _readerRepository.SaveExcerptAsync(_excerpt);
            _noteDirty = false;
            NoteStatusText = Localizer.GetString("Mobile.Excerpt.Saved");
            OnPropertyChanged(nameof(NoteUpdatedText));
            OnPropertyChanged(nameof(HasNoteUpdated));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileExcerptDetailViewModel.SaveNoteAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Excerpt.SaveFailed"));
        }
    }

    /// <summary>The page-closing flush: cancel the pending debounce and save immediately if dirty.</summary>
    public async Task FlushNoteAsync()
    {
        CancelPendingSave();
        await SaveNoteAsync();
    }

    [RelayCommand]
    private void JumpToSource()
    {
        if (_excerpt is not null && CanJump)
        {
            JumpRequested?.Invoke(_excerpt);
        }
    }

    [RelayCommand]
    private async Task CopyQuoteAsync()
    {
        if (_excerpt is null)
        {
            return;
        }

        try
        {
            await _clipboardService.CopyTextAsync(_excerpt.Text);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Excerpt.Copied"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileExcerptDetailViewModel.CopyQuoteAsync", ex);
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
        if (_excerpt is null)
        {
            return;
        }

        try
        {
            CancelPendingSave();
            await _readerRepository.DeleteExcerptAsync(_excerpt.Id);
            _excerpt = null;
            if (Deleted is { } handler)
            {
                await handler();
            }

            ToastRequested?.Invoke(Localizer.GetString("Mobile.Excerpt.Deleted"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileExcerptDetailViewModel.ConfirmDeleteAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.DeleteFailed"));
        }
    }
}
