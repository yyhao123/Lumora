using CommunityToolkit.Mvvm.ComponentModel;
using Shiguang.Core.Attachments;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed partial class DiaryEditorViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IEditorDocumentService _documentService;
    private readonly IAttachmentStorageService _attachmentStorageService;
    private DiaryEntry? _entry;
    private bool _suppressDirtyTracking;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _content = string.Empty;

    [ObservableProperty]
    private string _editorHtml = "<p><br></p>";

    [ObservableProperty]
    private bool _hasSelection;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private string _headerDateText = string.Empty;

    [ObservableProperty]
    private string _headerMetaText = string.Empty;

    [ObservableProperty]
    private string _tagHintText = "(click to add tags)";

    [ObservableProperty]
    private string _selectedFontFamily = "Default";

    [ObservableProperty]
    private int _selectedFontSize = 15;

    [ObservableProperty]
    private string _editorModeText = "Editing";

    public DiaryEditorViewModel(
        IDiaryRepository diaryRepository,
        IEditorDocumentService documentService,
        IAttachmentStorageService attachmentStorageService)
    {
        _diaryRepository = diaryRepository;
        _documentService = documentService;
        _attachmentStorageService = attachmentStorageService;
    }

    public IReadOnlyList<string> FontFamilies { get; } = ["Default", "Consolas", "Segoe UI", "Microsoft YaHei UI"];

    public IReadOnlyList<int> FontSizes { get; } = [14, 15, 16, 18, 20];

    public event Func<DiaryEntry, Task>? EntrySaved;

    public event EventHandler? StatusChanged;

    public event EventHandler? EditorDocumentReloadRequested;

    public void LoadEntry(DiaryEntry? entry)
    {
        _suppressDirtyTracking = true;
        _entry = entry;
        Title = entry?.Title ?? string.Empty;
        Content = entry?.Content ?? string.Empty;
        EditorHtml = _documentService.ToEditableHtml(Content);
        HasSelection = entry is not null;
        IsDirty = false;
        HeaderDateText = entry is null
            ? string.Empty
            : $"{entry.CreatedAt.LocalDateTime:yyyy-MM-dd dddd}";
        HeaderMetaText = entry is null
            ? string.Empty
            : $"{entry.UpdatedAt.LocalDateTime:HH:mm}  {(IsDirty ? "Draft" : "Saved")}";
        TagHintText = "(click to add tags)";
        EditorModeText = "Rich text";
        _suppressDirtyTracking = false;
        StatusChanged?.Invoke(this, EventArgs.Empty);
        EditorDocumentReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    public Core.Entries.EditorDocumentStatus GetStatus()
    {
        return _documentService.GetStatus(Content, IsDirty);
    }

    public async Task SaveAsync()
    {
        if (_entry is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            _entry.Title = string.IsNullOrWhiteSpace(Title) ? "Untitled" : Title.Trim();
            _entry.Content = _documentService.NormalizeStoredHtml(Content);
            Content = _entry.Content;

            await _diaryRepository.SaveAsync(_entry);
            IsDirty = false;
            HeaderMetaText = $"{_entry.UpdatedAt.LocalDateTime:HH:mm}  Saved";
            StatusChanged?.Invoke(this, EventArgs.Empty);

            if (EntrySaved is not null)
            {
                await EntrySaved.Invoke(_entry);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SaveFromEditorAsync(string editorHtml)
    {
        UpdateEditorHtml(editorHtml);
        await SaveAsync();
    }

    public void UpdateEditorHtml(string editorHtml)
    {
        if (_suppressDirtyTracking)
        {
            return;
        }

        EditorHtml = string.IsNullOrWhiteSpace(editorHtml) ? "<p><br></p>" : editorHtml;
        Content = _documentService.NormalizeStoredHtml(EditorHtml);
    }

    partial void OnTitleChanged(string value)
    {
        MarkDirty();
    }

    partial void OnContentChanged(string value)
    {
        MarkDirty();
    }

    private void MarkDirty()
    {
        if (_entry is null || _suppressDirtyTracking)
        {
            return;
        }

        IsDirty = true;
        HeaderMetaText = $"{_entry.UpdatedAt.LocalDateTime:HH:mm}  Draft";
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<EditorImageInsertResult?> SavePastedImageAsync(string dataUrl, CancellationToken cancellationToken = default)
    {
        if (_entry is null)
        {
            return null;
        }

        var commaIndex = dataUrl.IndexOf(',', StringComparison.Ordinal);
        if (commaIndex < 0)
        {
            return null;
        }

        var payload = dataUrl[(commaIndex + 1)..];
        var bytes = Convert.FromBase64String(payload);
        await using var stream = new MemoryStream(bytes);
        var result = await _attachmentStorageService.SaveImageAsync(_entry.Id, stream, cancellationToken);
        TagHintText = "(image attached)";
        StatusChanged?.Invoke(this, EventArgs.Empty);
        return new EditorImageInsertResult(dataUrl, result.RelativePath, result.FileName);
    }

    public void NotifyPasteState(string message)
    {
        TagHintText = message;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyDropState(string message)
    {
        TagHintText = message;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
