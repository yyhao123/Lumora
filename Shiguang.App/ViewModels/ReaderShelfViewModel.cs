using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Reader;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>The novel reader's three B1 surfaces.</summary>
public enum ReaderShelfPage
{
    Shelf,
    ImportConfirm,
    BookDetail,
}

/// <summary>
/// Novel reader B1: bookshelf + import confirmation + book detail.
/// The reading page itself is B2 — opening a book lands on its detail
/// page, which says so plainly instead of faking a reader.
/// Flow rules that live here (review conditions 5 + ruling 4.2):
/// - import analyzes first; the user may change the encoding or the
///   hard-line-break merge and re-analyze before confirming;
/// - re-identifying a TXT book's encoding from the detail page RESETS
///   its progress and bookmarks, and the confirmation copy says so.
/// </summary>
public sealed partial class ReaderShelfViewModel : LocalizedViewModelBase
{
    /// <summary>Encoding choices on the import screen: label → web name (null = auto-detect).</summary>
    public static IReadOnlyList<(string Label, string? WebName)> ImportEncodingChoices { get; } =
    [
        ("", null),
        ("UTF-8", "utf-8"),
        ("GBK", "gbk"),
        ("UTF-16", "utf-16"),
        ("Big5", "big5"),
    ];

    /// <summary>Encoding choices for re-identification: a specific encoding is the whole point.</summary>
    public static IReadOnlyList<(string Label, string WebName)> ReidentifyEncodingChoices { get; } =
    [
        ("GBK", "gbk"),
        ("UTF-8", "utf-8"),
        ("UTF-16", "utf-16"),
        ("Big5", "big5"),
    ];

    public IReadOnlyList<string> ImportEncodingLabels =>
        ImportEncodingChoices.Select(choice => choice.WebName is null
            ? Localizer.GetString("Reader.Encoding.Auto")
            : choice.Label).ToList();

    public IReadOnlyList<string> ReidentifyEncodingLabels { get; } =
        ReidentifyEncodingChoices.Select(choice => choice.Label).ToList();

    public bool IsSelectedBookTxt => SelectedBook?.Book.Format == ReaderFormats.Txt;

    private readonly IReaderRepository _repository;
    private readonly IReaderLibraryService _library;
    private readonly IFilePickerService _filePicker;

    private string? _stagedPath;
    private string _stagedFileName = string.Empty;
    private string? _selectedEncodingWebName;
    private string? _errorKey;
    private object?[] _errorArgs = [];
    private string? _errorLiteral;
    private string? _statusKey;
    private object?[] _statusArgs = [];
    private readonly List<string> _importWarningKeys = [];

    public ReaderShelfViewModel(
        IReaderRepository repository,
        IReaderLibraryService library,
        IFilePickerService filePicker,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
    }

    public string? ErrorMessage => _errorKey is not null
        ? Localizer.GetFormatString(_errorKey, _errorArgs)
        : _errorLiteral;

    public string? StatusMessage => _statusKey is null
        ? null
        : Localizer.GetFormatString(_statusKey, _statusArgs);

    public string SelectedEncodingLabel
    {
        get => _selectedEncodingWebName is null
            ? Localizer.GetString("Reader.Encoding.Auto")
            : ImportEncodingChoices.First(choice => choice.WebName == _selectedEncodingWebName).Label;
        set
        {
            string? webName = null;
            if (value != Localizer.GetString("Reader.Encoding.Auto"))
            {
                foreach (var (label, name) in ImportEncodingChoices)
                {
                    if (name is not null && value == label)
                    {
                        webName = name;
                        break;
                    }
                }
            }

            if (_selectedEncodingWebName == webName)
            {
                return;
            }

            _selectedEncodingWebName = webName;
            OnPropertyChanged(nameof(SelectedEncodingLabel));
        }
    }

    private void ClearError()
    {
        _errorKey = null;
        _errorArgs = [];
        _errorLiteral = null;
        OnPropertyChanged(nameof(ErrorMessage));
    }

    private void SetError(string key, params object?[] args)
    {
        _errorKey = key;
        _errorArgs = args;
        _errorLiteral = null;
        OnPropertyChanged(nameof(ErrorMessage));
    }

    private void SetErrorLiteral(string message)
    {
        _errorKey = null;
        _errorArgs = [];
        _errorLiteral = message;
        OnPropertyChanged(nameof(ErrorMessage));
    }

    private void ShowImportFailure(ReaderImportException ex)
    {
        if (!string.IsNullOrEmpty(ex.LocalizationKey))
        {
            SetError(ex.LocalizationKey);
        }
        else
        {
            SetErrorLiteral(ex.Message);
        }
    }

    private void ReplaceImportWarnings(IReadOnlyList<string> warnings)
    {
        _importWarningKeys.Clear();
        _importWarningKeys.AddRange(warnings);
        PublishImportWarnings();
    }

    private void PublishImportWarnings()
    {
        ImportWarnings.Clear();
        foreach (var warning in _importWarningKeys)
        {
            ImportWarnings.Add(LocalizeNotice(warning));
        }
    }

    private string LocalizeNotice(string value) =>
        value.StartsWith("Reader.", StringComparison.Ordinal) && !value.Contains(' ')
            ? Localizer.GetString(value)
            : value;

    private void SetStatus(string key, params object?[] args)
    {
        _statusKey = key;
        _statusArgs = args;
        OnPropertyChanged(nameof(StatusMessage));
    }

    protected override void OnLanguageChanged()
    {
        var pendingDelete = PendingDelete;
        var pendingReidentify = PendingReidentify;
        var books = Books.Select(book => new ReaderBookItemViewModel(book.Book, book.ProgressFraction)).ToList();
        Books.Clear();
        foreach (var book in books)
        {
            Books.Add(book);
        }

        if (SelectedBook is { } selected)
        {
            SelectedBook = Books.FirstOrDefault(book => book.Id == selected.Id)
                ?? new ReaderBookItemViewModel(selected.Book, selected.ProgressFraction);
        }

        PendingDelete = pendingDelete;
        PendingReidentify = pendingReidentify;
        PublishImportWarnings();
        OnPropertyChanged(nameof(ImportEncodingLabels));
        OnPropertyChanged(nameof(SelectedEncodingLabel));
        base.OnLanguageChanged();
    }

    public ObservableCollection<ReaderBookItemViewModel> Books { get; } = [];

    public ObservableCollection<string> ImportWarnings { get; } = [];

    [ObservableProperty]
    private ReaderShelfPage _page = ReaderShelfPage.Shelf;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private ReaderBookItemViewModel? _selectedBook;

    // ---- import confirmation state ----

    [ObservableProperty]
    private string _importFileName = string.Empty;

    [ObservableProperty]
    private ReaderImportPreview? _importPreview;

    [ObservableProperty]
    private bool _mergeHardLineBreaks = true;

    [ObservableProperty]
    private bool _pendingDelete;

    [ObservableProperty]
    private bool _pendingReidentify;

    [ObservableProperty]
    private string _selectedReidentifyLabel = "GBK";

    public bool IsShelfPage => Page == ReaderShelfPage.Shelf;

    public bool IsImportPage => Page == ReaderShelfPage.ImportConfirm;

    public bool IsDetailPage => Page == ReaderShelfPage.BookDetail;

    public bool HasBooks => Books.Count > 0;

    public bool IsEmpty => !IsBusy && Books.Count == 0;

    public bool IsTxtImport => ImportPreview?.Format == ReaderFormats.Txt;

    /// <summary>The analysis result, formatted for the confirmation screen.</summary>
    public string ImportPreviewSummary
    {
        get
        {
            if (ImportPreview is not { } preview)
            {
                return string.Empty;
            }

            var format = preview.Format == ReaderFormats.Epub ? "EPUB" : "TXT";
            var parts = new List<string> { Localizer.GetFormatString("Reader.Preview.Title", preview.Title), format };
            if (!string.IsNullOrWhiteSpace(preview.Author))
            {
                parts.Add(preview.Author);
            }

            parts.Add(Localizer.GetFormatString("Reader.ChapterCount", preview.ChapterCount));
            parts.Add(Localizer.GetFormatString("Reader.Chars", preview.TotalChars));
            if (preview.Format == ReaderFormats.Txt && preview.DetectedEncodingName is not null)
            {
                parts.Add(Localizer.GetFormatString(
                    "Reader.Meta.Encoding",
                    ReaderBookItemViewModel.DisplayEncoding(preview.DetectedEncodingName)));
            }

            if (preview.TocConsistencyRate is { } rate)
            {
                parts.Add(Localizer.GetFormatString("Reader.Preview.TocRate", rate.ToString("P0")));
            }

            if (!preview.TilingExact)
            {
                parts.Add(Localizer.GetString("Reader.Preview.Damaged"));
            }

            return string.Join(" · ", parts);
        }
    }

    partial void OnPageChanged(ReaderShelfPage value)
    {
        OnPropertyChanged(nameof(IsShelfPage));
        OnPropertyChanged(nameof(IsImportPage));
        OnPropertyChanged(nameof(IsDetailPage));
    }

    partial void OnImportPreviewChanged(ReaderImportPreview? value)
    {
        OnPropertyChanged(nameof(ImportPreviewSummary));
        OnPropertyChanged(nameof(IsTxtImport));
    }

    partial void OnSelectedBookChanged(ReaderBookItemViewModel? value)
    {
        PendingDelete = false;
        PendingReidentify = false;
        OnPropertyChanged(nameof(IsSelectedBookTxt));
    }

    public async Task LoadAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ClearError();
        try
        {
            var books = await _repository.ListBooksAsync().ConfigureAwait(true);
            Books.Clear();
            foreach (var book in books)
            {
                Books.Add(new ReaderBookItemViewModel(book, await ComputeProgressAsync(book).ConfigureAwait(true)));
            }

            OnPropertyChanged(nameof(HasBooks));
            OnPropertyChanged(nameof(IsEmpty));
        }
        catch (Exception ex)
        {
            SetError("Reader.Error.Load", ex.Message);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private async Task<double?> ComputeProgressAsync(ReaderBookRecord book)
    {
        if (book.TotalChars <= 0)
        {
            return null;
        }

        var progress = await _repository.GetProgressAsync(book.Id).ConfigureAwait(true);
        if (progress is null)
        {
            return null;
        }

        var chapters = await _repository.GetChaptersAsync(book.Id).ConfigureAwait(true);
        long read = 0;
        foreach (var chapter in chapters)
        {
            if (chapter.Ordinal < progress.ChapterIndex)
            {
                read += chapter.CharLength;
            }
            else if (chapter.Ordinal == progress.ChapterIndex)
            {
                read += Math.Clamp(progress.CharOffset, 0, chapter.CharLength);
            }
        }

        return Math.Clamp((double)read / book.TotalChars, 0, 1);
    }

    [RelayCommand]
    private async Task ImportBookAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearError();
        PickedFileContent? picked;
        try
        {
            picked = await _filePicker.PickFileContentAsync(
                new FilePickerRequest(
                    Localizer.GetString("Reader.Picker.Title"),
                    [".txt", ".epub"],
                    Localizer.GetString("Reader.Picker.FileType"))).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetError("Reader.Error.ReadFile", ex.Message);
            return;
        }

        if (picked is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            _stagedPath = await _library.StagePickedFileAsync(picked.FileName, picked.Bytes).ConfigureAwait(true);
            _stagedFileName = picked.FileName;
            ImportFileName = picked.FileName;
            SelectedEncodingLabel = Localizer.GetString("Reader.Encoding.Auto");
            MergeHardLineBreaks = true;
            await AnalyzeStagedAsync().ConfigureAwait(true);
            Page = ReaderShelfPage.ImportConfirm;
        }
        catch (ReaderImportException ex)
        {
            ShowImportFailure(ex);
            await DiscardStagedAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetError("Reader.Error.Import", ex.Message);
            await DiscardStagedAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Re-runs the analysis under the currently chosen encoding / merge switch.</summary>
    [RelayCommand]
    private async Task ReanalyzeAsync()
    {
        if (IsBusy || _stagedPath is null)
        {
            return;
        }

        IsBusy = true;
        ClearError();
        try
        {
            await AnalyzeStagedAsync().ConfigureAwait(true);
        }
        catch (ReaderImportException ex)
        {
            ShowImportFailure(ex);
        }
        catch (Exception ex)
        {
            SetError("Reader.Error.Analyze", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AnalyzeStagedAsync()
    {
        var preview = await _library.AnalyzeAsync(_stagedPath!, BuildImportOptions()).ConfigureAwait(true);
        ImportPreview = preview;
        ReplaceImportWarnings(preview.Warnings);
    }

    private ReaderImportOptions BuildImportOptions()
    {
        return new ReaderImportOptions
        {
            EncodingOverride = _selectedEncodingWebName,
            MergeHardLineBreaks = MergeHardLineBreaks,
            TitleHint = Path.GetFileNameWithoutExtension(_stagedFileName),
        };
    }

    [RelayCommand]
    private async Task ConfirmImportAsync()
    {
        if (IsBusy || _stagedPath is null)
        {
            return;
        }

        IsBusy = true;
        ClearError();
        try
        {
            var book = await _library.ImportAsync(_stagedPath, _stagedFileName, BuildImportOptions()).ConfigureAwait(true);
            _stagedPath = null;
            SetStatus("Reader.Status.Imported", book.Title, book.ChapterCount);
            Page = ReaderShelfPage.Shelf;
            IsBusy = false;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (ReaderImportException ex)
        {
            ShowImportFailure(ex);
        }
        catch (Exception ex)
        {
            SetError("Reader.Error.Import", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CancelImportAsync()
    {
        await DiscardStagedAsync().ConfigureAwait(true);
        ImportPreview = null;
        Page = ReaderShelfPage.Shelf;
    }

    private async Task DiscardStagedAsync()
    {
        if (_stagedPath is not null)
        {
            await _library.DiscardStagedFileAsync(_stagedPath).ConfigureAwait(true);
            _stagedPath = null;
        }
    }

    [RelayCommand]
    private void OpenBook(ReaderBookItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        SelectedBook = item;
        Page = ReaderShelfPage.BookDetail;
    }

    [RelayCommand]
    private void BackToShelf()
    {
        Page = ReaderShelfPage.Shelf;
        SelectedBook = null;
    }

    /// <summary>
    /// Raised when the user taps 开始阅读 on the detail page (B2):
    /// the shells own the reading surface (mobile: full-screen
    /// overlay; desktop: its own window), so the shelf only signals.
    /// </summary>
    public event Action<Guid>? ReadRequested;

    [RelayCommand]
    private void StartReading()
    {
        if (SelectedBook is not null)
        {
            ReadRequested?.Invoke(SelectedBook.Book.Id);
        }
    }

    [RelayCommand]
    private void RequestDelete()
    {
        PendingDelete = true;
    }

    [RelayCommand]
    private void CancelDelete()
    {
        PendingDelete = false;
    }

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        if (IsBusy || SelectedBook is null)
        {
            return;
        }

        IsBusy = true;
        ClearError();
        try
        {
            var title = SelectedBook.Title;
            await _library.DeleteBookAsync(SelectedBook.Id).ConfigureAwait(true);
            SetStatus("Reader.Status.Deleted", title);
            PendingDelete = false;
            Page = ReaderShelfPage.Shelf;
            SelectedBook = null;
            IsBusy = false;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetError("Reader.Error.Delete", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void RequestReidentify()
    {
        PendingReidentify = true;
    }

    [RelayCommand]
    private void CancelReidentify()
    {
        PendingReidentify = false;
    }

    /// <summary>
    /// Re-runs the book with the chosen encoding. The service resets
    /// progress and bookmarks (positions decoded under the wrong
    /// encoding are meaningless) — the confirmation UI states this
    /// before the user gets here.
    /// </summary>
    [RelayCommand]
    private async Task ConfirmReidentifyAsync()
    {
        if (IsBusy || SelectedBook is null)
        {
            return;
        }

        string? webName = null;
        foreach (var (label, name) in ReidentifyEncodingChoices)
        {
            if (label == SelectedReidentifyLabel)
            {
                webName = name;
                break;
            }
        }

        if (webName is null)
        {
            return;
        }

        IsBusy = true;
        ClearError();
        try
        {
            var updated = await _library.ReidentifyEncodingAsync(SelectedBook.Id, webName).ConfigureAwait(true);
            SetStatus("Reader.Status.Reidentified", updated.Title, SelectedReidentifyLabel);
            PendingReidentify = false;
            SelectedBook = new ReaderBookItemViewModel(updated, null);
            IsBusy = false;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (ReaderImportException ex)
        {
            ShowImportFailure(ex);
        }
        catch (Exception ex)
        {
            SetError("Reader.Error.Reidentify", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Re-runs the stored source through the current text pipeline (anchors relocate, never copy over).</summary>
    [RelayCommand]
    private async Task ReprocessAsync()
    {
        if (IsBusy || SelectedBook is null)
        {
            return;
        }

        IsBusy = true;
        ClearError();
        try
        {
            var updated = await _library.ReprocessAsync(SelectedBook.Id).ConfigureAwait(true);
            SetStatus("Reader.Status.Reprocessed", updated.Title, updated.TextPipelineVersion);
            SelectedBook = new ReaderBookItemViewModel(updated, await ComputeProgressAsync(updated).ConfigureAwait(true));
            IsBusy = false;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (ReaderImportException ex)
        {
            ShowImportFailure(ex);
        }
        catch (Exception ex)
        {
            SetError("Reader.Error.Reprocess", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
