using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed partial class DiaryEditorViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IEditorDocumentService _documentService;
    private DiaryEntry? _entry;
    private bool _suppressDirtyTracking;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _content = string.Empty;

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

    public DiaryEditorViewModel(IDiaryRepository diaryRepository, IEditorDocumentService documentService)
    {
        _diaryRepository = diaryRepository;
        _documentService = documentService;
    }

    public IReadOnlyList<string> FontFamilies { get; } = ["Default", "Consolas", "Segoe UI", "Microsoft YaHei UI"];

    public IReadOnlyList<int> FontSizes { get; } = [14, 15, 16, 18, 20];

    public event Func<DiaryEntry, Task>? EntrySaved;

    public event EventHandler? StatusChanged;

    public void LoadEntry(DiaryEntry? entry)
    {
        _suppressDirtyTracking = true;
        _entry = entry;
        Title = entry?.Title ?? string.Empty;
        Content = entry?.Content ?? string.Empty;
        HasSelection = entry is not null;
        IsDirty = false;
        HeaderDateText = entry is null
            ? string.Empty
            : $"{entry.CreatedAt.LocalDateTime:yyyy年M月d日 dddd}";
        HeaderMetaText = entry is null
            ? string.Empty
            : $"{entry.UpdatedAt.LocalDateTime:HH:mm}  {(IsDirty ? "Draft" : "Saved")}";
        TagHintText = "(click to add tags)";
        EditorModeText = "Editing";
        _suppressDirtyTracking = false;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public Core.Entries.EditorDocumentStatus GetStatus()
    {
        return _documentService.GetStatus(Content, IsDirty);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (_entry is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            // Markdown stays as plain text for now; rendering and rich editing remain replaceable.
            _entry.Title = string.IsNullOrWhiteSpace(Title) ? "Untitled" : Title.Trim();
            _entry.Content = Content;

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

    [RelayCommand]
    private void InsertHeading()
    {
        InsertSnippet("# ", string.Empty);
    }

    [RelayCommand]
    private void InsertBold()
    {
        InsertSnippet("**", "**");
    }

    [RelayCommand]
    private void InsertItalic()
    {
        InsertSnippet("*", "*");
    }

    [RelayCommand]
    private void InsertStrike()
    {
        InsertSnippet("~~", "~~");
    }

    [RelayCommand]
    private void InsertBulletList()
    {
        InsertSnippet("- ", string.Empty);
    }

    [RelayCommand]
    private void InsertNumberedList()
    {
        InsertSnippet("1. ", string.Empty);
    }

    [RelayCommand]
    private void InsertQuote()
    {
        InsertSnippet("> ", string.Empty);
    }

    [RelayCommand]
    private void InsertCodeBlock()
    {
        InsertSnippet("```text" + Environment.NewLine, Environment.NewLine + "```");
    }

    [RelayCommand]
    private void InsertDivider()
    {
        InsertSnippet(Environment.NewLine + "---" + Environment.NewLine, string.Empty);
    }

    private void InsertSnippet(string prefix, string suffix)
    {
        if (!HasSelection)
        {
            return;
        }

        var spacer = string.IsNullOrWhiteSpace(Content) ? string.Empty : Environment.NewLine;
        Content += spacer + prefix + suffix;
    }
}
