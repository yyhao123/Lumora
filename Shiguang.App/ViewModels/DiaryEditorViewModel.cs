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

    public DiaryEditorViewModel(IDiaryRepository diaryRepository, IEditorDocumentService documentService)
    {
        _diaryRepository = diaryRepository;
        _documentService = documentService;
    }

    public event Func<DiaryEntry, Task>? EntrySaved;

    public event EventHandler? StatusChanged;

    public void LoadEntry(DiaryEntry? entry)
    {
        _entry = entry;
        Title = entry?.Title ?? string.Empty;
        Content = entry?.Content ?? string.Empty;
        HasSelection = entry is not null;
        IsDirty = false;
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
        if (_entry is null)
        {
            return;
        }

        IsDirty = true;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
