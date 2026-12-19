using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The mobile entry "信息" page (eDiary's editor ⋮ → info page): one entry's
/// metadata hub — title + pin switch, diary date, lunar date, weather,
/// last-modified, word / size / image statistics, tag editing, a read-only
/// attachment list, and the four square actions （收藏 / 导出 / 分享 / 删除）.
///
/// Mutation routing: when the page is opened on the entry the editor
/// currently has open, pin / weather / favorite changes are applied to the
/// <see cref="DiaryEditorViewModel"/> so they persist through the editor's
/// own save / auto-save path and can never be overwritten by a stale editor
/// copy. Otherwise (opened from a list card) changes are saved straight
/// through <see cref="IDiaryRepository"/>, the same GetById → mutate →
/// Save pipeline the card action sheet uses. Tags always go through
/// <see cref="IDiaryTagRepository"/> immediately — they live outside the
/// entry row, so there is no editor copy to conflict with.
/// </summary>
public sealed partial class MobileEntryInfoViewModel : LocalizedViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IAttachmentRepository _attachmentRepository;
    private readonly IDiaryTagRepository _tagRepository;
    private readonly IEditorDocumentService _documentService;
    private readonly IShareService _shareService;
    private readonly IExportFileService _exportFileService;
    private readonly DiaryEditorViewModel _editor;
    private readonly IMarkdownRenderService? _markdownRenderer;
    private readonly Theming.AppThemeService? _themeService;
    private readonly IDiaryEncryptionSession? _encryptionSession;

    private DiaryEntry? _entry;
    private bool _routeViaEditor;
    private bool _loading;
    private List<DiaryTag> _allTags = [];
    private HashSet<Guid> _assignedTagIds = [];

    public MobileEntryInfoViewModel(
        IDiaryRepository diaryRepository,
        IAttachmentRepository attachmentRepository,
        IDiaryTagRepository tagRepository,
        IEditorDocumentService documentService,
        IShareService shareService,
        IExportFileService exportFileService,
        DiaryEditorViewModel editor,
        IFuXLocalizer? localizer = null,
        IMarkdownRenderService? markdownRenderer = null,
        Theming.AppThemeService? themeService = null,
        IDiaryEncryptionSession? encryptionSession = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository;
        _attachmentRepository = attachmentRepository;
        _tagRepository = tagRepository;
        _documentService = documentService;
        _shareService = shareService;
        _exportFileService = exportFileService;
        _editor = editor;
        _markdownRenderer = markdownRenderer;
        _themeService = themeService;
        _encryptionSession = encryptionSession;
    }

    /// <summary>The entry this page loaded, if any — the shell reads it for the lock gate before opening the page.</summary>
    public DiaryEntry? CurrentEntry => _entry;

    /// <summary>
    /// Lock cleanup (C2 R4): the loaded entry and every derived text
    /// (title, counts, attachment names, tag chips) are dropped, not
    /// merely covered by the login page.
    /// </summary>
    public void ClearForLock()
    {
        _entry = null;
        _routeViaEditor = false;
        HasEntry = false;
        TitleText = string.Empty;
        IsPinned = false;
        IsFavorite = false;
        DiaryDateText = string.Empty;
        LunarText = string.Empty;
        WeatherText = string.Empty;
        CategoryText = string.Empty;
        MoodText = string.Empty;
        UpdatedAtText = string.Empty;
        WordCountText = "0";
        SizeText = "0 B";
        ImageCountText = "0";
        TagsText = string.Empty;
        AttachmentsHeaderText = string.Empty;
        Attachments.Clear();
        WeatherOptions.Clear();
        CategoryOptions.Clear();
        MoodOptions.Clear();
        TagOptions.Clear();
        NewTagName = string.Empty;
        IsWeatherSheetOpen = false;
        IsCategorySheetOpen = false;
        IsMoodSheetOpen = false;
        IsTagSheetOpen = false;
        IsAttachmentSheetOpen = false;
        _allTags = [];
        _assignedTagIds = [];
    }

    /// <summary>
    /// True when the loaded entry is ciphertext and the diary is
    /// locked (Phase 3 B4, plan §六): the page must not open — the
    /// shell navigates to the unlock page instead.
    /// </summary>
    public bool RequiresUnlock => _entry is not null && DiaryEntryLockGate.RequiresUnlock(_entry, _encryptionSession);

    /// <summary>Raised with a user-facing message the shell should toast.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>
    /// Typed unlock intent (C2 R1): reading / export / share while
    /// locked submit an intent. Reading replays after unlock;
    /// export / share only return here for a fresh confirmation
    /// (R2.2).
    /// </summary>
    public event Action<BookUnlockIntent>? BookUnlockRequested;

    /// <summary>Raised after pin / favorite / weather / tag changes so the shell can refresh its lists quietly.</summary>
    public event Action? Mutated;

    /// <summary>Raised after the entry was soft-deleted; the shell closes the page (and the editor) and refreshes.</summary>
    public event Action? Deleted;

    /// <summary>Raised with a built reading view-model; the shell opens the reading page (Phase 2 package F).</summary>
    public event Action<ReadingViewModel>? ReadingRequested;

    /// <summary>
    /// Reading mode (Phase 3 B4, plan §六): same lock gate as
    /// export / share — a locked encrypted entry opens the unlock
    /// page instead of a reading view of its empty placeholder.
    /// </summary>
    [RelayCommand]
    private void OpenReading()
    {
        if (_entry is null || _markdownRenderer is null)
        {
            return;
        }

        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            BookUnlockRequested?.Invoke(new BookUnlockIntent(
                BookUnlockIntentKind.ReadEntry, BookUnlockSource.EntryInfo, EntryId: _entry.Id));
            return;
        }

        var viewModel = ReadingViewModel.Create(
            BuildExportEntry(),
            _documentService,
            _markdownRenderer,
            _themeService?.GetEditorPalette() ?? Theming.EditorPalette.Dark,
            _editor.SelectedFontFamily,
            _editor.SelectedFontSize,
            Localizer);
        ReadingRequested?.Invoke(viewModel);
    }

    [ObservableProperty]
    private bool _hasEntry;

    [ObservableProperty]
    private string _titleText = string.Empty;

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    private string _diaryDateText = string.Empty;

    [ObservableProperty]
    private string _lunarText = string.Empty;

    [ObservableProperty]
    private string _weatherText = string.Empty;

    [ObservableProperty]
    private string _categoryText = string.Empty;

    [ObservableProperty]
    private string _moodText = string.Empty;

    [ObservableProperty]
    private string _updatedAtText = string.Empty;

    [ObservableProperty]
    private string _wordCountText = "0";

    [ObservableProperty]
    private string _sizeText = "0 B";

    [ObservableProperty]
    private string _imageCountText = "0";

    [ObservableProperty]
    private string _tagsText = string.Empty;

    [ObservableProperty]
    private string _attachmentsHeaderText = string.Empty;

    [ObservableProperty]
    private bool _isWeatherSheetOpen;

    [ObservableProperty]
    private bool _isCategorySheetOpen;

    [ObservableProperty]
    private bool _isMoodSheetOpen;

    [ObservableProperty]
    private bool _isTagSheetOpen;

    [ObservableProperty]
    private bool _isAttachmentSheetOpen;

    [ObservableProperty]
    private string _newTagName = string.Empty;

    public ObservableCollection<MobileInfoAttachmentViewModel> Attachments { get; } = [];

    /// <summary>Rows of the info page's weather picker (same sheet chrome and row type as the editor meta sheets).</summary>
    public ObservableCollection<MetaSheetOptionViewModel> WeatherOptions { get; } = [];

    public ObservableCollection<MetaSheetOptionViewModel> CategoryOptions { get; } = [];

    public ObservableCollection<MetaSheetOptionViewModel> MoodOptions { get; } = [];

    /// <summary>Toggle chips of the tag editing sheet.</summary>
    public ObservableCollection<MobileTagEditOptionViewModel> TagOptions { get; } = [];

    public string FavoriteActionText => IsFavorite
        ? Localizer.GetString("Mobile.Card.Unfavorite")
        : Localizer.GetString("Mobile.Editor.Favorite");

    /// <summary>The lunar row is meaningful only in Chinese.</summary>
    public bool ShowLunar => MobileDiaryText.ShowLunar(Localizer);

    public string FavoriteStarForeground => IsFavorite ? "#F59E0B" : "#9BA1A5";

    public bool HasNoAttachments => Attachments.Count == 0;

    partial void OnIsFavoriteChanged(bool value)
    {
        OnPropertyChanged(nameof(FavoriteActionText));
        OnPropertyChanged(nameof(FavoriteStarForeground));
        if (_loading || _entry is null)
        {
            return;
        }

        _ = ApplyFavoriteAsync(value);
    }

    partial void OnIsPinnedChanged(bool value)
    {
        if (_loading || _entry is null)
        {
            return;
        }

        _ = ApplyPinAsync(value);
    }

    public async Task LoadAsync(Guid entryId, bool routeViaEditor)
    {
        _routeViaEditor = routeViaEditor;
        _loading = true;
        try
        {
            var entry = await _diaryRepository.GetByIdAsync(entryId);
            _entry = entry;
            HasEntry = entry is not null;
            if (entry is null)
            {
                return;
            }

            TitleText = UiFormat.Title(Localizer, entry.Title);
            IsPinned = entry.IsPinned;
            IsFavorite = entry.IsFavorite;

            var weekday = MobileEntryCardViewModel.WeekdayName(entry.DiaryDate.DayOfWeek);
            DiaryDateText = Localizer.GetFormatString(
                "Mobile.Info.Date",
                entry.DiaryDate.ToDateTime(TimeOnly.MinValue),
                weekday);
            var lunar = LunarDateText.Format(entry.DiaryDate);
            LunarText = lunar.Length > 0 ? lunar : "—";
            CategoryText = _editor.CategoryChoices
                .FirstOrDefault(choice => !choice.IsUncategorized && choice.CategoryId == entry.CategoryId)?.Name
                ?? Localizer.GetString("Search.Uncategorized");
            MoodText = string.IsNullOrWhiteSpace(entry.Mood)
                ? Localizer.GetString("Mobile.Info.None")
                : UiFormat.Mood(Localizer, entry.Mood);
            WeatherText = string.IsNullOrWhiteSpace(entry.Weather)
                ? Localizer.GetString("Mobile.Info.None")
                : UiFormat.Weather(Localizer, entry.Weather);
            UpdatedAtText = Localizer.GetFormatString("Format.DateTime", entry.UpdatedAt.LocalDateTime);
            OnPropertyChanged(nameof(ShowLunar));

            // Same counting rules as the desktop editor status bar.
            WordCountText = _documentService.GetStatus(entry.Content, false).WordCount.ToString();

            var attachments = await _attachmentRepository.ListByEntryAsync(entry.Id);
            Attachments.Clear();
            long totalBytes = Encoding.UTF8.GetByteCount(entry.Content ?? string.Empty);
            var imageCount = 0;
            foreach (var attachment in attachments)
            {
                long size = 0;
                try
                {
                    if (File.Exists(attachment.LocalPath))
                    {
                        size = new FileInfo(attachment.LocalPath).Length;
                    }
                }
                catch (Exception ex)
                {
                    CrashLog.Step($"EntryInfo attachment size skip '{attachment.LocalPath}': {ex.Message}");
                }

                totalBytes += size;
                if (attachment.ContentType.StartsWith("image", StringComparison.OrdinalIgnoreCase))
                {
                    imageCount++;
                }

                Attachments.Add(new MobileInfoAttachmentViewModel(attachment.FileName, FormatSize(size)));
            }

            SizeText = FormatSize(totalBytes);
            ImageCountText = imageCount.ToString();
            AttachmentsHeaderText = Localizer.GetFormatString("Mobile.Info.Attachments", attachments.Count);
            OnPropertyChanged(nameof(HasNoAttachments));

            await LoadTagsAsync(entry.Id);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.LoadAsync", ex);
            HasEntry = false;
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task LoadTagsAsync(Guid entryId)
    {
        _allTags = [.. await _tagRepository.ListAsync()];
        var namesByEntry = await _tagRepository.GetTagNamesByEntryAsync();
        var names = namesByEntry.TryGetValue(entryId, out var assigned) ? assigned : [];
        _assignedTagIds = _allTags
            .Where(tag => names.Contains(tag.Name))
            .Select(tag => tag.Id)
            .ToHashSet();
        TagsText = names.Count > 0 ? string.Join("、", names) : Localizer.GetString("Mobile.Info.None");
    }

    private bool RouteViaEditor => _routeViaEditor && _entry is not null && _editor.CurrentEntryId == _entry.Id;

    private async Task ApplyPinAsync(bool value)
    {
        try
        {
            if (RouteViaEditor)
            {
                _editor.IsPinned = value;
            }
            else if (_entry is not null)
            {
                _entry.IsPinned = value;
                // Phase 3 B2 (plan §六.2 / M12): pin is metadata only —
                // never through SaveAsync (it would overwrite an
                // encrypted entry's ciphertext with the locked
                // placeholder content).
                await _diaryRepository.UpdateMetadataAsync(_entry);
            }

            Mutated?.Invoke();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.ApplyPinAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Failed"));
        }
    }

    private async Task ApplyFavoriteAsync(bool value)
    {
        try
        {
            if (RouteViaEditor)
            {
                _editor.IsFavorite = value;
            }
            else if (_entry is not null)
            {
                _entry.IsFavorite = value;
                // Phase 3 B2 (plan §六.2 / M12): favorite is metadata
                // only — see ApplyPinAsync.
                await _diaryRepository.UpdateMetadataAsync(_entry);
            }

            Mutated?.Invoke();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.ApplyFavoriteAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Failed"));
        }
    }

    [RelayCommand]
    private void ToggleFavorite()
    {
        IsFavorite = !IsFavorite;
    }

    // ---- Weather sheet (same options and row type as the editor's weather sheet) ----

    [RelayCommand]
    private void OpenWeatherSheet()
    {
        var current = RouteViaEditor ? _editor.SelectedWeatherOption?.Value : _entry?.Weather;
        WeatherOptions.Clear();
        CategoryOptions.Clear();
        MoodOptions.Clear();
        foreach (var option in _editor.WeatherOptions)
        {
            WeatherOptions.Add(new MetaSheetOptionViewModel(
                option.Value is null ? Localizer.GetString("Mobile.Editor.Unset") : option.Display,
                option.Value == current,
                option));
        }

        IsWeatherSheetOpen = true;
    }

    [RelayCommand]
    private void CloseWeatherSheet()
    {
        IsWeatherSheetOpen = false;
        IsCategorySheetOpen = false;
        IsMoodSheetOpen = false;
    }

    [RelayCommand]
    private async Task SelectWeatherAsync(MetaSheetOptionViewModel? row)
    {
        IsWeatherSheetOpen = false;
        IsCategorySheetOpen = false;
        IsMoodSheetOpen = false;
        if (row?.Value is not EntryMetaOption option || _entry is null)
        {
            return;
        }

        try
        {
            if (RouteViaEditor)
            {
                _editor.SelectedWeatherOption = option;
            }
            else
            {
                _entry.Weather = option.Value;
                // Phase 3 B2 (plan §六.2 / M12): weather is metadata
                // only — see ApplyPinAsync.
                await _diaryRepository.UpdateMetadataAsync(_entry);
            }

            WeatherText = string.IsNullOrWhiteSpace(option.Value)
                ? Localizer.GetString("Mobile.Info.None")
                : UiFormat.Weather(Localizer, option.Value);
            Mutated?.Invoke();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.SelectWeatherAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Failed"));
        }
    }

    // ---- Category / mood sheets (same options and row type as the editor's meta sheets) ----

    [RelayCommand]
    private void OpenCategorySheet()
    {
        var currentId = RouteViaEditor
            ? _editor.SelectedCategoryChoice?.CategoryId
            : _entry?.CategoryId;
        CategoryOptions.Clear();
        foreach (var choice in _editor.CategoryChoices)
        {
            CategoryOptions.Add(new MetaSheetOptionViewModel(
                choice.IsUncategorized ? Localizer.GetString("Search.Uncategorized") : choice.Name,
                choice.CategoryId == currentId,
                choice));
        }

        IsCategorySheetOpen = true;
    }

    [RelayCommand]
    private void CloseCategorySheet()
    {
        IsCategorySheetOpen = false;
    }

    [RelayCommand]
    private async Task SelectCategoryAsync(MetaSheetOptionViewModel? row)
    {
        IsCategorySheetOpen = false;
        if (row?.Value is not CategoryChoice choice || _entry is null)
        {
            return;
        }

        try
        {
            if (RouteViaEditor)
            {
                _editor.SelectedCategoryChoice = choice;
            }
            else
            {
                _entry.CategoryId = choice.CategoryId;
                await _diaryRepository.UpdateMetadataAsync(_entry);
            }

            CategoryText = choice.IsUncategorized
                ? Localizer.GetString("Search.Uncategorized")
                : choice.Name;
            Mutated?.Invoke();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.SelectCategoryAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Failed"));
        }
    }

    [RelayCommand]
    private void OpenMoodSheet()
    {
        var current = RouteViaEditor ? _editor.SelectedMoodOption?.Value : _entry?.Mood;
        MoodOptions.Clear();
        foreach (var option in _editor.MoodOptions)
        {
            MoodOptions.Add(new MetaSheetOptionViewModel(
                option.Value is null ? Localizer.GetString("Mobile.Editor.Unset") : option.Display,
                option.Value == current,
                option));
        }

        IsMoodSheetOpen = true;
    }

    [RelayCommand]
    private void CloseMoodSheet()
    {
        IsMoodSheetOpen = false;
    }

    [RelayCommand]
    private async Task SelectMoodAsync(MetaSheetOptionViewModel? row)
    {
        IsMoodSheetOpen = false;
        if (row?.Value is not EntryMetaOption option || _entry is null)
        {
            return;
        }

        try
        {
            if (RouteViaEditor)
            {
                _editor.SelectedMoodOption = option;
            }
            else
            {
                _entry.Mood = option.Value;
                await _diaryRepository.UpdateMetadataAsync(_entry);
            }

            MoodText = string.IsNullOrWhiteSpace(option.Value)
                ? Localizer.GetString("Mobile.Info.None")
                : UiFormat.Mood(Localizer, option.Value);
            Mutated?.Invoke();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.SelectMoodAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Failed"));
        }
    }

    // ---- Tag editing sheet ----

    [RelayCommand]
    private void OpenTagSheet()
    {
        TagOptions.Clear();
        foreach (var tag in _allTags)
        {
            TagOptions.Add(new MobileTagEditOptionViewModel(tag.Id, tag.Name, _assignedTagIds.Contains(tag.Id), isNew: false));
        }

        NewTagName = string.Empty;
        IsTagSheetOpen = true;
    }

    [RelayCommand]
    private void CloseTagSheet()
    {
        IsTagSheetOpen = false;
    }

    [RelayCommand]
    private void ToggleTagOption(MobileTagEditOptionViewModel? option)
    {
        if (option is not null)
        {
            option.IsSelected = !option.IsSelected;
        }
    }

    [RelayCommand]
    private void AddNewTag()
    {
        var name = NewTagName.Trim();
        if (name.Length == 0)
        {
            return;
        }

        var existing = TagOptions.FirstOrDefault(option => string.Equals(option.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.IsSelected = true;
        }
        else
        {
            TagOptions.Add(new MobileTagEditOptionViewModel(null, name, isSelected: true, isNew: true));
        }

        NewTagName = string.Empty;
    }

    [RelayCommand]
    private async Task SaveTagsAsync()
    {
        if (_entry is null)
        {
            IsTagSheetOpen = false;
            return;
        }

        try
        {
            foreach (var option in TagOptions)
            {
                if (option.IsSelected && (option.TagId is null || !_assignedTagIds.Contains(option.TagId.Value)))
                {
                    var tag = option.TagId is { } id
                        ? _allTags.First(candidate => candidate.Id == id)
                        : await _tagRepository.GetOrCreateAsync(option.Name);
                    await _tagRepository.AssignAsync(_entry.Id, tag.Id);
                }
                else if (!option.IsSelected && option.TagId is { } removedId && _assignedTagIds.Contains(removedId))
                {
                    await _tagRepository.RemoveAsync(_entry.Id, removedId);
                }
            }

            IsTagSheetOpen = false;
            await LoadTagsAsync(_entry.Id);
            Mutated?.Invoke();
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.TagsSaved"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.SaveTagsAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.TagsFailed"));
        }
    }

    // ---- Attachment list sheet (read-only this batch) ----

    [RelayCommand]
    private void OpenAttachmentSheet()
    {
        IsAttachmentSheetOpen = true;
    }

    [RelayCommand]
    private void CloseAttachmentSheet()
    {
        IsAttachmentSheetOpen = false;
    }

    // ---- Export / share / delete ----

    /// <summary>
    /// The entry as it should be exported: when the editor has this entry
    /// open, its in-memory title / content / meta are fresher than the last
    /// persisted copy (auto-save may not have run yet).
    /// </summary>
    private DiaryEntry BuildExportEntry()
    {
        var entry = _entry!;
        if (!RouteViaEditor)
        {
            return entry;
        }

        return new DiaryEntry
        {
            Id = entry.Id,
            Title = _editor.Title,
            Content = _editor.Content,
            DiaryDate = entry.DiaryDate,
            BookId = entry.BookId,
            CategoryId = entry.CategoryId,
            Mood = _editor.SelectedMoodOption?.Value,
            Weather = _editor.SelectedWeatherOption?.Value,
            IsPinned = _editor.IsPinned,
            IsFavorite = _editor.IsFavorite,
            EditorMode = _editor.IsMarkdownMode ? EntryEditorMode.Markdown : EntryEditorMode.RichText,
            CreatedAt = entry.CreatedAt,
            UpdatedAt = entry.UpdatedAt
        };
    }

    private async Task<string> BuildMarkdownAsync()
    {
        var entry = BuildExportEntry();
        var namesByEntry = await _tagRepository.GetTagNamesByEntryAsync();
        var tagNames = namesByEntry.TryGetValue(entry.Id, out var names) ? names : [];
        return EntryMarkdownExporter.Build(entry, tagNames);
    }

    /// <summary>
    /// Single-entry export (Phase 3 B4, plan §六/§六.4): a locked
    /// encrypted entry goes to the unlock page first; an
    /// undecryptable entry is refused with its own message (the
    /// whole-book rule — skip and list in the report — has no report
    /// to list into for one entry, so the export itself is refused).
    /// </summary>
    [RelayCommand]
    private async Task ExportAsync()
    {
        if (_entry is null)
        {
            return;
        }

        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            BookUnlockRequested?.Invoke(new BookUnlockIntent(
                BookUnlockIntentKind.ExportEntry, BookUnlockSource.EntryInfo, EntryId: _entry.Id));
            return;
        }

        if (_entry.DecryptionFailed)
        {
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Info.ExportUndecryptable"));
            return;
        }

        try
        {
            var markdown = await BuildMarkdownAsync();
            var title = UiFormat.Title(Localizer, _entry.Title);
            var fileName = $"{_entry.DiaryDate:yyyy-MM-dd}-{SanitizeFileName(title)}.md";
            var path = await _exportFileService.SaveTextFileAsync(fileName, markdown);
            ToastRequested?.Invoke(path is null
                ? Localizer.GetString("Mobile.Info.ExportFailed")
                : Localizer.GetFormatString("Mobile.Info.Exported", path));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.ExportAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Info.ExportFailed"));
        }
    }

    /// <summary>Share (Phase 3 B4, plan §六.4): same gates as export.</summary>
    [RelayCommand]
    private async Task ShareAsync()
    {
        if (_entry is null)
        {
            return;
        }

        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            BookUnlockRequested?.Invoke(new BookUnlockIntent(
                BookUnlockIntentKind.ShareEntry, BookUnlockSource.EntryInfo, EntryId: _entry.Id));
            return;
        }

        if (_entry.DecryptionFailed)
        {
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Info.ShareUndecryptable"));
            return;
        }

        try
        {
            var markdown = await BuildMarkdownAsync();
            var title = UiFormat.Title(Localizer, _entry.Title);
            var shared = await _shareService.ShareTextAsync(title, markdown);
            if (!shared)
            {
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.ShareUnavailable"));
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.ShareAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.ShareFailed"));
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_entry is null)
        {
            return;
        }

        try
        {
            // Repository soft delete (sets DeletedAt) — the same call the
            // card action sheet and the desktop list use.
            await _diaryRepository.DeleteAsync(_entry.Id);
            Deleted?.Invoke();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEntryInfoViewModel.DeleteAsync", ex);
            ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.DeleteFailed"));
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        if (cleaned.Length > 40)
        {
            cleaned = cleaned[..40].Trim();
        }

        return cleaned.Length == 0 ? "entry" : cleaned;
    }

    internal static string FormatSize(long bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.00} KB",
            _ => $"{bytes / 1024.0 / 1024.0:0.00} MB"
        };
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(ShowLunar));
        OnPropertyChanged(nameof(FavoriteActionText));
        if (_entry is not null)
        {
            _ = LoadAsync(_entry.Id, _routeViaEditor);
        }

        if (IsWeatherSheetOpen)
        {
            OpenWeatherSheet();
        }

        base.OnLanguageChanged();
    }
}

/// <summary>One row of the info page's attachment list sheet.</summary>
public sealed class MobileInfoAttachmentViewModel
{
    public MobileInfoAttachmentViewModel(string fileName, string sizeText)
    {
        FileName = fileName;
        SizeText = sizeText;
    }

    public string FileName { get; }

    public string SizeText { get; }
}

/// <summary>One toggle chip in the tag editing sheet; a null <see cref="TagId"/> is a not-yet-created new tag.</summary>
public sealed partial class MobileTagEditOptionViewModel : ViewModelBase
{
    public MobileTagEditOptionViewModel(Guid? tagId, string name, bool isSelected, bool isNew)
    {
        TagId = tagId;
        Name = name;
        IsNew = isNew;
        _isSelected = isSelected;
    }

    public Guid? TagId { get; }

    public string Name { get; }

    public bool IsNew { get; }

    [ObservableProperty]
    private bool _isSelected;

    public string CheckMark => IsSelected ? " ✓" : string.Empty;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(CheckMark));
    }
}
