using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
public sealed partial class ReaderShelfViewModel : ViewModelBase
{
    /// <summary>Encoding choices on the import screen: label → web name (null = auto-detect).</summary>
    public static IReadOnlyList<(string Label, string? WebName)> ImportEncodingChoices { get; } =
    [
        ("自动识别", null),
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

    public IReadOnlyList<string> ImportEncodingLabels { get; } =
        ImportEncodingChoices.Select(choice => choice.Label).ToList();

    public IReadOnlyList<string> ReidentifyEncodingLabels { get; } =
        ReidentifyEncodingChoices.Select(choice => choice.Label).ToList();

    public bool IsSelectedBookTxt => SelectedBook?.Book.Format == ReaderFormats.Txt;

    private readonly IReaderRepository _repository;
    private readonly IReaderLibraryService _library;
    private readonly IFilePickerService _filePicker;

    private string? _stagedPath;
    private string _stagedFileName = string.Empty;

    public ReaderShelfViewModel(
        IReaderRepository repository,
        IReaderLibraryService library,
        IFilePickerService filePicker)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
    }

    public ObservableCollection<ReaderBookItemViewModel> Books { get; } = [];

    public ObservableCollection<string> ImportWarnings { get; } = [];

    [ObservableProperty]
    private ReaderShelfPage _page = ReaderShelfPage.Shelf;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private ReaderBookItemViewModel? _selectedBook;

    // ---- import confirmation state ----

    [ObservableProperty]
    private string _importFileName = string.Empty;

    [ObservableProperty]
    private ReaderImportPreview? _importPreview;

    [ObservableProperty]
    private string _selectedEncodingLabel = "自动识别";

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
            var parts = new List<string> { $"《{preview.Title}》", format };
            if (!string.IsNullOrWhiteSpace(preview.Author))
            {
                parts.Add(preview.Author);
            }

            parts.Add($"{preview.ChapterCount} 章");
            parts.Add($"{preview.TotalChars} 字");
            if (preview.Format == ReaderFormats.Txt && preview.DetectedEncodingName is not null)
            {
                parts.Add($"编码 {ReaderBookItemViewModel.DisplayEncoding(preview.DetectedEncodingName)}");
            }

            if (preview.TocConsistencyRate is { } rate)
            {
                parts.Add($"标题与目录一致率 {rate:P0}");
            }

            if (!preview.TilingExact)
            {
                parts.Add("文件可能损坏（字节对账未通过）");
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
        ErrorMessage = null;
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
            ErrorMessage = $"书架加载失败：{ex.Message}";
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

        ErrorMessage = null;
        PickedFileContent? picked;
        try
        {
            picked = await _filePicker.PickFileContentAsync(
                new FilePickerRequest("导入小说", [".txt", ".epub"], "书籍文件")).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"读取文件失败：{ex.Message}";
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
            SelectedEncodingLabel = "自动识别";
            MergeHardLineBreaks = true;
            await AnalyzeStagedAsync().ConfigureAwait(true);
            Page = ReaderShelfPage.ImportConfirm;
        }
        catch (ReaderImportException ex)
        {
            ErrorMessage = ex.Message;
            await DiscardStagedAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"导入失败：{ex.Message}";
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
        ErrorMessage = null;
        try
        {
            await AnalyzeStagedAsync().ConfigureAwait(true);
        }
        catch (ReaderImportException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"识别失败：{ex.Message}";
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
        ImportWarnings.Clear();
        foreach (var warning in preview.Warnings)
        {
            ImportWarnings.Add(warning);
        }
    }

    private ReaderImportOptions BuildImportOptions()
    {
        string? webName = null;
        foreach (var (label, name) in ImportEncodingChoices)
        {
            if (label == SelectedEncodingLabel)
            {
                webName = name;
                break;
            }
        }

        return new ReaderImportOptions
        {
            EncodingOverride = webName,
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
        ErrorMessage = null;
        try
        {
            var book = await _library.ImportAsync(_stagedPath, _stagedFileName, BuildImportOptions()).ConfigureAwait(true);
            _stagedPath = null;
            StatusMessage = $"已导入《{book.Title}》（{book.ChapterCount} 章）";
            Page = ReaderShelfPage.Shelf;
            IsBusy = false;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (ReaderImportException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"导入失败：{ex.Message}";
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
        ErrorMessage = null;
        try
        {
            var title = SelectedBook.Title;
            await _library.DeleteBookAsync(SelectedBook.Id).ConfigureAwait(true);
            StatusMessage = $"已删除《{title}》";
            PendingDelete = false;
            Page = ReaderShelfPage.Shelf;
            SelectedBook = null;
            IsBusy = false;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"删除失败：{ex.Message}";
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
        ErrorMessage = null;
        try
        {
            var updated = await _library.ReidentifyEncodingAsync(SelectedBook.Id, webName).ConfigureAwait(true);
            StatusMessage = $"《{updated.Title}》已按 {SelectedReidentifyLabel} 重新识别，阅读进度与书签已重置";
            PendingReidentify = false;
            SelectedBook = new ReaderBookItemViewModel(updated, null);
            IsBusy = false;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (ReaderImportException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"重新识别失败：{ex.Message}";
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
        ErrorMessage = null;
        try
        {
            var updated = await _library.ReprocessAsync(SelectedBook.Id).ConfigureAwait(true);
            StatusMessage = $"《{updated.Title}》已按当前管道（v{updated.TextPipelineVersion}）重新处理";
            SelectedBook = new ReaderBookItemViewModel(updated, await ComputeProgressAsync(updated).ConfigureAwait(true));
            IsBusy = false;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (ReaderImportException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"重新处理失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
