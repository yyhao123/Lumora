using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Attachments;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed partial class DiaryEditorViewModel : LocalizedViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IEditorDocumentService _documentService;
    private readonly IAttachmentStorageService _attachmentStorageService;
    private readonly ISettingsService _settingsService;
    private readonly IDiaryCategoryRepository _categoryRepository;
    private DiaryEntry? _entry;
    private bool _suppressDirtyTracking;
    private bool _isLoadingSettings = true;
    private string _tagHintKey = "Diary.Editor.AddTags";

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
    private bool _isSaving;

    [ObservableProperty]
    private DateTimeOffset? _lastSavedAt;

    [ObservableProperty]
    private bool _autoSaveEnabled = SettingKeys.DefaultAutoSaveEnabled;

    [ObservableProperty]
    private int _autoSaveIntervalSeconds = SettingKeys.DefaultAutoSaveIntervalSeconds;

    [ObservableProperty]
    private string _headerDateText = string.Empty;

    [ObservableProperty]
    private string _headerMetaText = string.Empty;

    [ObservableProperty]
    private string _tagHintText = string.Empty;

    [ObservableProperty]
    private string _selectedFontFamily = SettingKeys.DefaultEditorFontFamily;

    [ObservableProperty]
    private int _selectedFontSize = SettingKeys.DefaultEditorFontSize;

    [ObservableProperty]
    private string _editorModeText = string.Empty;

    [ObservableProperty]
    private CategoryChoice? _selectedCategoryChoice;

    [ObservableProperty]
    private EntryMetaOption? _selectedMoodOption;

    [ObservableProperty]
    private EntryMetaOption? _selectedWeatherOption;

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isFavorite;

    public DiaryEditorViewModel(
        IDiaryRepository diaryRepository,
        IEditorDocumentService documentService,
        IAttachmentStorageService attachmentStorageService,
        ISettingsService settingsService,
        IDiaryCategoryRepository categoryRepository,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository;
        _documentService = documentService;
        _attachmentStorageService = attachmentStorageService;
        _settingsService = settingsService;
        _categoryRepository = categoryRepository;
        MoodOptions = BuildMoodOptions();
        WeatherOptions = BuildWeatherOptions();
        ShowTagHint(_tagHintKey);
        EditorModeText = Localizer.GetString("Diary.Editor.RichText");
        _settingsService.SettingsChanged += OnSettingsChanged;
        _ = LoadSettingsAsync();
        _ = RefreshCategoriesAsync();
    }

    public IReadOnlyList<string> FontFamilies { get; } = ["Default", "Consolas", "Segoe UI", "Microsoft YaHei UI"];

    public IReadOnlyList<int> FontSizes { get; } = [14, 15, 16, 18, 20];

    /// <summary>Category picker choices; the first entry is always "Uncategorized" (null id).</summary>
    public ObservableCollection<CategoryChoice> CategoryChoices { get; } = [];

    public IReadOnlyList<EntryMetaOption> MoodOptions { get; private set; }

    public IReadOnlyList<EntryMetaOption> WeatherOptions { get; private set; }

    public bool HasEntry => _entry is not null;

    /// <summary>Id of the entry currently loaded in the editor, if any (read-only; used by the mobile entry info page).</summary>
    public Guid? CurrentEntryId => _entry?.Id;

    public event Func<DiaryEntry, Task>? EntrySaved;

    /// <summary>Auto-save completed; listeners should refresh quietly without touching the editor.</summary>
    public event Func<DiaryEntry, Task>? EntryAutoSaved;

    public event EventHandler? StatusChanged;

    public event EventHandler? EditorDocumentReloadRequested;

    /// <summary>
    /// The view (which owns the WebView) should pull the current HTML and call
    /// SaveFromEditorAsync. Raised by menu/shortcut save commands.
    /// </summary>
    public event EventHandler? SaveRequested;

    /// <summary>Raised for editor commands the view must run in the WebView (e.g. "undo", "redo").</summary>
    public event EventHandler<string>? EditorCommandRequested;

    /// <summary>Raised when an image should be inserted into the WebView editor at the caret.</summary>
    public event EventHandler<EditorImageInsertResult>? ImageInsertRequested;

    /// <summary>Raised when plain text (e.g. the current date/time from the mobile insert bar) should be inserted at the caret.</summary>
    public event EventHandler<string>? TextInsertRequested;

    public void LoadEntry(DiaryEntry? entry)
    {
        _suppressDirtyTracking = true;
        _entry = entry;
        Title = entry is null || entry.Title == UiFormat.UntitledSentinel ? string.Empty : entry.Title;
        Content = entry?.Content ?? string.Empty;
        EditorHtml = _documentService.ToEditableHtml(Content);
        HasSelection = entry is not null;
        IsDirty = false;
        IsSaving = false;
        LastSavedAt = entry?.UpdatedAt;
        RefreshEntryChrome();
        ShowTagHint("Diary.Editor.AddTags");
        EditorModeText = Localizer.GetString("Diary.Editor.RichText");
        SelectedCategoryChoice = FindCategoryChoice(entry?.CategoryId);
        SelectedMoodOption = MoodOptions.FirstOrDefault(option => option.Value == entry?.Mood) ?? MoodOptions[0];
        SelectedWeatherOption = WeatherOptions.FirstOrDefault(option => option.Value == entry?.Weather) ?? WeatherOptions[0];
        IsPinned = entry?.IsPinned ?? false;
        IsFavorite = entry?.IsFavorite ?? false;
        _suppressDirtyTracking = false;
        StatusChanged?.Invoke(this, EventArgs.Empty);
        EditorDocumentReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Reloads the category picker from the repository (after categories are
    /// managed in the Categories panel) and re-syncs the picker to the open
    /// entry without marking it dirty.
    /// </summary>
    public async Task RefreshCategoriesAsync()
    {
        var categories = await _categoryRepository.ListAsync();
        CategoryChoices.Clear();
        CategoryChoices.Add(new CategoryChoice(null, Localizer.GetString("Search.Uncategorized"), IsUncategorized: true));
        foreach (var category in categories)
        {
            CategoryChoices.Add(new CategoryChoice(category.Id, category.Name));
        }

        var wasSuppressing = _suppressDirtyTracking;
        _suppressDirtyTracking = true;
        SelectedCategoryChoice = FindCategoryChoice(_entry?.CategoryId);
        _suppressDirtyTracking = wasSuppressing;
    }

    private CategoryChoice? FindCategoryChoice(Guid? categoryId)
    {
        return CategoryChoices.FirstOrDefault(choice => !choice.IsUncategorized && choice.CategoryId == categoryId)
            ?? CategoryChoices.FirstOrDefault(choice => choice.IsUncategorized);
    }

    public Core.Entries.EditorDocumentStatus GetStatus()
    {
        var status = _documentService.GetStatus(Content, IsDirty);
        var saveState = IsSaving
            ? Localizer.GetString("Diary.Editor.Saving")
            : IsDirty
                ? Localizer.GetString("Diary.Editor.Unsaved")
                : LastSavedAt is { } savedAt
                    ? Localizer.GetFormatString("Diary.Editor.SavedAt", savedAt.LocalDateTime)
                    : Localizer.GetString(IsDirty ? "Diary.Editor.Unsaved" : "Diary.Editor.Saved");
        return status with { SaveState = saveState };
    }

    public async Task SaveAsync(bool isAutoSave = false)
    {
        if (_entry is null)
        {
            return;
        }

        IsBusy = true;
        IsSaving = true;
        StatusChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            _entry.Title = string.IsNullOrWhiteSpace(Title) ? UiFormat.UntitledSentinel : Title.Trim();
            _entry.Content = _documentService.NormalizeStoredHtml(Content);
            Content = _entry.Content;

            await _diaryRepository.SaveAsync(_entry);
            IsDirty = false;
            LastSavedAt = DateTimeOffset.Now;
            RefreshEntryChrome();
            StatusChanged?.Invoke(this, EventArgs.Empty);

            if (isAutoSave)
            {
                if (EntryAutoSaved is not null)
                {
                    await EntryAutoSaved.Invoke(_entry);
                }
            }
            else if (EntrySaved is not null)
            {
                await EntrySaved.Invoke(_entry);
            }
        }
        finally
        {
            IsSaving = false;
            IsBusy = false;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task SaveFromEditorAsync(string editorHtml, bool isAutoSave = false)
    {
        UpdateEditorHtml(editorHtml);
        await SaveAsync(isAutoSave);
    }

    /// <summary>
    /// Asks the hosting view to save using fresh WebView HTML; falls back to a
    /// direct save when no view is attached.
    /// </summary>
    public void RequestSave()
    {
        if (_entry is null)
        {
            return;
        }

        if (SaveRequested is not null)
        {
            SaveRequested.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _ = SaveAsync();
        }
    }

    public void RequestEditorCommand(string command)
    {
        EditorCommandRequested?.Invoke(this, command);
    }

    public void RequestTextInsert(string text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            TextInsertRequested?.Invoke(this, text);
        }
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

    partial void OnSelectedFontFamilyChanged(string value)
    {
        PersistFontSettings();
    }

    partial void OnSelectedFontSizeChanged(int value)
    {
        PersistFontSettings();
    }

    // Entry metadata pickers (category / mood / weather / pin / favorite):
    // changes are written onto the open entry and marked dirty, so they are
    // persisted by the next manual or automatic save through the exact same
    // path as title/content edits — no separate save channel to keep in sync.

    partial void OnSelectedCategoryChoiceChanged(CategoryChoice? value)
    {
        if (_entry is null || _suppressDirtyTracking)
        {
            return;
        }

        _entry.CategoryId = value?.IsUncategorized == true ? null : value?.CategoryId;
        MarkDirty();
    }

    partial void OnSelectedMoodOptionChanged(EntryMetaOption? value)
    {
        if (_entry is null || _suppressDirtyTracking)
        {
            return;
        }

        _entry.Mood = value?.Value;
        MarkDirty();
    }

    partial void OnSelectedWeatherOptionChanged(EntryMetaOption? value)
    {
        if (_entry is null || _suppressDirtyTracking)
        {
            return;
        }

        _entry.Weather = value?.Value;
        MarkDirty();
    }

    partial void OnIsPinnedChanged(bool value)
    {
        if (_entry is null || _suppressDirtyTracking)
        {
            return;
        }

        _entry.IsPinned = value;
        MarkDirty();
    }

    partial void OnIsFavoriteChanged(bool value)
    {
        if (_entry is null || _suppressDirtyTracking)
        {
            return;
        }

        _entry.IsFavorite = value;
        MarkDirty();
    }

    private void MarkDirty()
    {
        if (_entry is null || _suppressDirtyTracking)
        {
            return;
        }

        IsDirty = true;
        RefreshEntryChrome();
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            SelectedFontFamily = await _settingsService.GetAsync(SettingKeys.EditorFontFamily, SettingKeys.DefaultEditorFontFamily);
            SelectedFontSize = await _settingsService.GetAsync(SettingKeys.EditorFontSize, SettingKeys.DefaultEditorFontSize);
            AutoSaveEnabled = await _settingsService.GetAsync(SettingKeys.AutoSaveEnabled, SettingKeys.DefaultAutoSaveEnabled);
            AutoSaveIntervalSeconds = await _settingsService.GetAsync(SettingKeys.AutoSaveIntervalSeconds, SettingKeys.DefaultAutoSaveIntervalSeconds);
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private async void OnSettingsChanged(object? sender, string key)
    {
        // Font settings are written by this view-model too; reloading the same
        // values is a no-op because ObservableProperty only fires on change.
        if (key is SettingKeys.EditorFontFamily or SettingKeys.EditorFontSize
            or SettingKeys.AutoSaveEnabled or SettingKeys.AutoSaveIntervalSeconds)
        {
            var wasLoading = _isLoadingSettings;
            _isLoadingSettings = true;
            try
            {
                await LoadSettingsAsync();
            }
            finally
            {
                _isLoadingSettings = wasLoading;
            }
        }
    }

    private void PersistFontSettings()
    {
        if (_isLoadingSettings)
        {
            return;
        }

        _ = PersistFontSettingsAsync();
    }

    private async Task PersistFontSettingsAsync()
    {
        await _settingsService.SetAsync(SettingKeys.EditorFontFamily, SelectedFontFamily);
        await _settingsService.SetAsync(SettingKeys.EditorFontSize, SelectedFontSize);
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
        ShowTagHint("Diary.Editor.ImageAttached");
        StatusChanged?.Invoke(this, EventArgs.Empty);
        return new EditorImageInsertResult(dataUrl, result.RelativePath, result.FileName);
    }

    /// <summary>
    /// Saves an image picked from disk through the same attachment pipeline as
    /// pasted images and asks the view to insert it at the caret.
    /// </summary>
    public async Task<EditorImageInsertResult?> InsertImageFromFileAsync(byte[] bytes, string fileName, CancellationToken cancellationToken = default)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var mimeType = extension switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".svg" => "image/svg+xml",
            _ => "image/png"
        };

        var dataUrl = $"data:{mimeType};base64,{Convert.ToBase64String(bytes)}";
        var result = await SavePastedImageAsync(dataUrl, cancellationToken);
        if (result is not null)
        {
            ImageInsertRequested?.Invoke(this, result);
        }

        return result;
    }

    public void NotifyPasteState(string key) => ShowTagHint(key);

    public void NotifyDropState(string key) => ShowTagHint(key);

    protected override void OnLanguageChanged()
    {
        var mood = SelectedMoodOption?.Value;
        var weather = SelectedWeatherOption?.Value;
        var categoryId = SelectedCategoryChoice?.CategoryId;
        var uncategorized = SelectedCategoryChoice?.IsUncategorized ?? true;
        _suppressDirtyTracking = true;
        MoodOptions = BuildMoodOptions();
        WeatherOptions = BuildWeatherOptions();
        SelectedMoodOption = MoodOptions.FirstOrDefault(option => option.Value == mood) ?? MoodOptions[0];
        SelectedWeatherOption = WeatherOptions.FirstOrDefault(option => option.Value == weather) ?? WeatherOptions[0];
        if (CategoryChoices.Count > 0)
        {
            CategoryChoices[0] = new CategoryChoice(null, Localizer.GetString("Search.Uncategorized"), IsUncategorized: true);
            SelectedCategoryChoice = uncategorized
                ? CategoryChoices[0]
                : CategoryChoices.FirstOrDefault(choice => choice.CategoryId == categoryId) ?? CategoryChoices[0];
        }

        _suppressDirtyTracking = false;
        EditorModeText = Localizer.GetString("Diary.Editor.RichText");
        ShowTagHint(_tagHintKey);
        RefreshEntryChrome();
        base.OnLanguageChanged();
    }

    private EntryMetaOption[] BuildMoodOptions() =>
    [
        new EntryMetaOption(null, Localizer.GetString("Diary.Meta.None")),
        .. DiaryMoods.All.Select(mood => new EntryMetaOption(mood, UiFormat.Mood(Localizer, mood))),
    ];

    private EntryMetaOption[] BuildWeatherOptions() =>
    [
        new EntryMetaOption(null, Localizer.GetString("Diary.Meta.None")),
        .. DiaryWeathers.All.Select(weather => new EntryMetaOption(weather, UiFormat.Weather(Localizer, weather))),
    ];

    private void ShowTagHint(string key)
    {
        _tagHintKey = key;
        TagHintText = Localizer.GetString(key);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshEntryChrome()
    {
        if (_entry is null)
        {
            HeaderDateText = string.Empty;
            HeaderMetaText = string.Empty;
            return;
        }

        HeaderDateText = UiFormat.DateWithWeekday(Localizer, _entry.DiaryDate);
        var state = IsDirty
            ? Localizer.GetString("Diary.Editor.Draft")
            : Localizer.GetString("Diary.Editor.Saved");
        HeaderMetaText = Localizer.GetFormatString("Diary.Editor.HeaderMeta", _entry.UpdatedAt.LocalDateTime, state);
    }
}
