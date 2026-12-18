using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Platform;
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
    private readonly IMarkdownRenderService? _markdownRenderer;
    private readonly Theming.AppThemeService? _themeService;
    private readonly IAttachmentRepository? _attachmentRepository;
    private readonly IFileOpenService? _fileOpenService;
    private readonly IDiaryEncryptionSession? _encryptionSession;
    private readonly IDiaryLockCoordinator? _lockCoordinator;
    private DiaryEntry? _entry;
    private bool _pendingSwitchToMarkdown;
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

    /// <summary>
    /// Phase 3 B2 (plan §六.5): true when the last save was refused
    /// because the diary is locked. The entry stays dirty and unsaved
    /// — never silently dropped, never written as plaintext. The
    /// unlock prompt is B3's; until then the status bar keeps showing
    /// "未保存" and the next save retries. Cleared on a successful
    /// save and when another entry is loaded.
    /// </summary>
    [ObservableProperty]
    private bool _saveRequiresUnlock;

    /// <summary>
    /// Phase 3 B4.5: true while the entry open in the editor failed
    /// to decrypt. The editor shows the empty placeholder, and every
    /// save is refused (see <see
    /// cref="SaveBlockedDecryptionFailed"/>) so the stored ciphertext
    /// is never overwritten. Set from the loaded entry; cleared when
    /// another entry is loaded or the editor is emptied.
    /// </summary>
    [ObservableProperty]
    private bool _isDecryptionFailed;

    /// <summary>
    /// Phase 3 B4.5 (plan §六.1 / M12): true when the last save was
    /// refused because the open entry failed to decrypt. Like
    /// <see cref="SaveRequiresUnlock"/> the entry stays dirty and
    /// unsaved — never silently dropped — and the status bar shows
    /// 「无法解密」 until a fresh, decryptable read of the entry is
    /// loaded. Cleared on a successful save and when another entry
    /// is loaded.
    /// </summary>
    [ObservableProperty]
    private bool _saveBlockedDecryptionFailed;

    /// <summary>
    /// Phase 3 B3 (plan §六.5): the "有未保存内容，锁定已推迟" notice,
    /// set when the lock coordinator defers a lock for this editor's
    /// unsaved content. Cleared on the next save or lock.
    /// </summary>
    [ObservableProperty]
    private string _lockDeferredNotice = string.Empty;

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

    /// <summary>
    /// Whether the caret sits inside a table (tables phase 1).
    /// Written by the hosting view from the active surface's table
    /// state; read by the desktop Insert menu and the mobile insert
    /// bar to show the table-operation group only while in a table.
    /// </summary>
    [ObservableProperty]
    private bool _isCaretInTable;

    /// <summary>True while the open entry is authored as Markdown source (Phase 2 package D).</summary>
    [ObservableProperty]
    private bool _isMarkdownMode;

    /// <summary>The Markdown source being edited (Markdown mode only); kept in sync with <see cref="Content"/>.</summary>
    [ObservableProperty]
    private string _markdownSource = string.Empty;

    /// <summary>HTML fragment rendered from <see cref="MarkdownSource"/> for the live preview.</summary>
    [ObservableProperty]
    private string _markdownPreviewFragment = string.Empty;

    /// <summary>
    /// Accepts a Markdown source synced from the active surface
    /// (the Vditor page's edit reports and save-time pulls, or the
    /// native surface's binding): every surface writes through this
    /// single property, so the save path always reads one place.
    /// </summary>
    public void AcceptPulledMarkdownSource(string source)
    {
        if (IsMarkdownMode)
        {
            MarkdownSource = source;
        }
    }

    /// <summary>True while the mode-switch confirmation prompt (with its degradation notice) is open.</summary>
    [ObservableProperty]
    private bool _isModeSwitchPromptOpen;

    /// <summary>The mode-switch prompt body: what will happen and what will degrade.</summary>
    [ObservableProperty]
    private string _modeSwitchPromptText = string.Empty;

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
        IFuXLocalizer? localizer = null,
        IMarkdownRenderService? markdownRenderer = null,
        Theming.AppThemeService? themeService = null,
        IAttachmentRepository? attachmentRepository = null,
        IFileOpenService? fileOpenService = null,
        IDiaryEncryptionSession? encryptionSession = null,
        IDiaryLockCoordinator? lockCoordinator = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository;
        _documentService = documentService;
        _attachmentStorageService = attachmentStorageService;
        _settingsService = settingsService;
        _categoryRepository = categoryRepository;
        _markdownRenderer = markdownRenderer;
        _themeService = themeService;
        _attachmentRepository = attachmentRepository;
        _fileOpenService = fileOpenService;
        _encryptionSession = encryptionSession;
        _lockCoordinator = lockCoordinator;
        if (_themeService is not null)
        {
            _themeService.ThemeChanged += (_, _) => ThemePaletteChanged?.Invoke(this, EventArgs.Empty);
        }

        if (_lockCoordinator is not null)
        {
            // Phase 3 B3 (§六.5): the coordinator asks this editor
            // whether it has unsaved content before locking, so the
            // lock can be deferred instead of discarding the edit.
            _lockCoordinator.IsDirtyProvider = () => IsDirty;
            _lockCoordinator.LockDeferred += (_, message) =>
            {
                LockDeferredNotice = message;
                StatusChanged?.Invoke(this, EventArgs.Empty);
            };
        }

        if (_encryptionSession is not null)
        {
            // 落锁即清内存明文 (§六.5): the open editor holds the
            // entry's plaintext; on lock the page is emptied (a lock
            // only lands when nothing is unsaved — or the editor is
            // closed — so no content is lost by clearing here).
            _encryptionSession.StateChanged += (_, _) =>
            {
                if (!_encryptionSession.IsUnlocked)
                {
                    LoadEntry(null);
                    LockDeferredNotice = string.Empty;
                }
            };
        }
        MoodOptions = BuildMoodOptions();
        WeatherOptions = BuildWeatherOptions();
        ShowTagHint(_tagHintKey);
        EditorModeText = Localizer.GetString("Diary.Editor.RichText");
        _settingsService.SettingsChanged += OnSettingsChanged;
        _ = LoadSettingsAsync();
        _ = RefreshCategoriesAsync();
    }

    public IReadOnlyList<string> FontFamilies { get; } = ["Default", "LXGW WenKai", "Consolas", "Segoe UI", "Microsoft YaHei UI"];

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

    /// <summary>Raised when the user asks for the reading view of the open entry (Phase 2 package F).</summary>
    public event EventHandler? ReadingRequested;

    /// <summary>Raised by the header "⋯" menu (desktop redesign): the shell owns the template library, so it completes the save-as-template flow.</summary>
    public event EventHandler? SaveAsTemplateRequested;

    /// <summary>Raised by the header "⋯" menu (desktop redesign): the shell deletes through the diary list's own path so every panel refreshes.</summary>
    public event EventHandler? DeleteEntryRequested;

    public void RequestSaveAsTemplate()
    {
        if (HasEntry)
        {
            SaveAsTemplateRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RequestDeleteEntry()
    {
        if (HasEntry)
        {
            DeleteEntryRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Ask the shell to open the reading view for the open entry.</summary>
    public void RequestReading()
    {
        if (HasSelection && _entry is not null)
        {
            ReadingRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The entry currently open in the editor, if any (hosts build sibling views from it).</summary>
    public DiaryEntry? CurrentEntry => _entry;

    /// <summary>The WebView palette for the active global theme (Phase 2 package F).</summary>
    public Theming.EditorPalette CurrentPalette => _themeService?.GetEditorPalette() ?? Theming.EditorPalette.Dark;

    /// <summary>Raised when the global theme changed and the editor surface palette must be re-pushed.</summary>
    public event EventHandler? ThemePaletteChanged;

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

    /// <summary>Raised when a generic file should be inserted into the editor at the caret as an attachment card.</summary>
    public event EventHandler<EditorAttachmentInsertResult>? AttachmentInsertRequested;

    public void LoadEntry(DiaryEntry? entry)
    {
        if (entry is null)
        {
            // The editor closed (or was emptied by a lock): a lock
            // deferred for unsaved content may now proceed.
            _lockCoordinator?.NotifyEditorClosed();
        }

        _suppressDirtyTracking = true;
        _entry = entry;
        Title = entry is null || entry.Title == UiFormat.UntitledSentinel ? string.Empty : entry.Title;
        Content = entry?.Content ?? string.Empty;
        IsMarkdownMode = entry?.EditorMode == EntryEditorMode.Markdown;
        MarkdownSource = IsMarkdownMode ? Content : string.Empty;
        RefreshMarkdownPreview();
        EditorHtml = _documentService.ToEditableHtml(Content);
        HasSelection = entry is not null;
        IsDirty = false;
        IsSaving = false;
        SaveRequiresUnlock = false;
        IsDecryptionFailed = entry?.DecryptionFailed ?? false;
        SaveBlockedDecryptionFailed = false;
        IsModeSwitchPromptOpen = false;
        LastSavedAt = entry?.UpdatedAt;
        RefreshEntryChrome();
        ShowTagHint("Diary.Editor.AddTags");
        EditorModeText = Localizer.GetString(IsMarkdownMode ? "Diary.Editor.Mode.Markdown" : "Diary.Editor.RichText");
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
        var status = IsMarkdownMode
            ? _documentService.GetMarkdownStatus(Content, IsDirty)
            : _documentService.GetStatus(Content, IsDirty);
        // Phase 3 B4.5: an undecryptable open entry can never be
        // saved — say so in the status bar from the moment it opens
        // (not only after a refused save), and guide the user to
        // check the encryption state / unlock again. This is the
        // status both shells display (MainViewModel / MobileMainViewModel
        // feed EditorStatus from here), so no per-shell wiring is needed.
        var saveState = IsDecryptionFailed || SaveBlockedDecryptionFailed
            ? Localizer.GetString("Diary.Editor.DecryptionFailed")
            : IsSaving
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
            if (IsMarkdownMode)
            {
                // Markdown entries store the source verbatim — the
                // write → save → reopen loop must be lossless, so no
                // HTML normalization ever touches it.
                _entry.EditorMode = EntryEditorMode.Markdown;
                _entry.Content = MarkdownSource;
                Content = _entry.Content;
            }
            else
            {
                _entry.EditorMode = EntryEditorMode.RichText;
                _entry.Content = _documentService.NormalizeStoredHtml(Content);
                Content = _entry.Content;
            }

            await _diaryRepository.SaveAsync(_entry);
            SaveRequiresUnlock = false;
            SaveBlockedDecryptionFailed = false;
            IsDirty = false;
            LockDeferredNotice = string.Empty;
            LastSavedAt = DateTimeOffset.Now;
            // A successful save is user activity (resets the idle
            // clock) and releases any lock deferred for this editor.
            _encryptionSession?.Touch();
            _lockCoordinator?.NotifySaveCompleted();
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
        catch (DiaryEncryptionLockedException)
        {
            // Phase 3 B2 (plan §六.5): a locked content save is
            // refused, not failed — the entry stays dirty and the
            // in-memory content is untouched, so nothing is lost and
            // the next save (after unlock) retries. Swallowed here
            // (not rethrown) because the manual-save path is async
            // void in the view; the flag above is the signal B3's
            // unlock prompt reads, and the status bar keeps showing
            // "未保存" until the save lands.
            SaveRequiresUnlock = true;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (DiaryDecryptionFailedException)
        {
            // Phase 3 B4.5 (plan §六.1 / M12): same shape as the
            // locked refusal — the entry stays dirty, the in-memory
            // content is untouched, nothing is lost, and the status
            // bar shows 「无法解密」 until the user reloads a
            // decryptable read of the entry. Swallowed here for the
            // same async-void reason as the locked catch; the
            // auto-save tick's own try/catch would also swallow it,
            // so the flag + status text are the signal, never the
            // exception.
            SaveBlockedDecryptionFailed = true;
            StatusChanged?.Invoke(this, EventArgs.Empty);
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
        if (_suppressDirtyTracking || IsMarkdownMode)
        {
            // In Markdown mode the WebView shows the read-only preview;
            // its page holds no edits, and the hidden rich page's stale
            // content must never overwrite the Markdown source.
            return;
        }

        EditorHtml = string.IsNullOrWhiteSpace(editorHtml) ? "<p><br></p>" : editorHtml;
        Content = _documentService.NormalizeStoredHtml(EditorHtml);
    }

    partial void OnMarkdownSourceChanged(string value)
    {
        if (_suppressDirtyTracking)
        {
            RefreshMarkdownPreview();
            return;
        }

        if (IsMarkdownMode)
        {
            Content = value;
            RefreshMarkdownPreview();
            MarkDirty();
        }
    }

    private void RefreshMarkdownPreview()
    {
        MarkdownPreviewFragment = IsMarkdownMode && _markdownRenderer is not null
            ? _markdownRenderer.RenderPreview(MarkdownSource)
            : string.Empty;
    }

    /// <summary>
    /// Asks to switch the open entry's editing mode. Switching is
    /// never silent: the prompt (with the degradation notice for the
    /// rich-text → Markdown direction) opens first, and the conversion
    /// only runs on <see cref="ConfirmModeSwitch"/>.
    /// </summary>
    public void RequestModeSwitch(bool toMarkdown)
    {
        if (_entry is null || toMarkdown == IsMarkdownMode || IsModeSwitchPromptOpen)
        {
            return;
        }

        // Empty-body fast path (mode-model correction, MDLive
        // fallback): converting an empty document loses nothing in
        // either direction, so the degradation prompt — whose whole
        // purpose is warning about loss — must not gate it. A blank
        // new entry previously demanded the full warning before its
        // first character could be typed.
        if (IsCurrentBodyEmpty())
        {
            PerformModeSwitch(toMarkdown);
            return;
        }

        _pendingSwitchToMarkdown = toMarkdown;
        ModeSwitchPromptText = Localizer.GetString(
            toMarkdown ? "Diary.Editor.SwitchToMarkdown.Body" : "Diary.Editor.SwitchToRichText.Body");
        IsModeSwitchPromptOpen = true;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>True when the open body carries no text and no embedded media.</summary>
    private bool IsCurrentBodyEmpty()
    {
        if (IsMarkdownMode)
        {
            return string.IsNullOrWhiteSpace(MarkdownSource);
        }

        if (string.IsNullOrWhiteSpace(Content))
        {
            return true;
        }

        if (Content.Contains("<img", StringComparison.OrdinalIgnoreCase)
            || Content.Contains("<table", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var text = System.Net.WebUtility.HtmlDecode(
            System.Text.RegularExpressions.Regex.Replace(Content, "<[^>]+>", string.Empty));
        return string.IsNullOrWhiteSpace(text);
    }

    [RelayCommand]
    private void ConfirmModeSwitch()
    {
        if (!IsModeSwitchPromptOpen || _entry is null)
        {
            return;
        }

        IsModeSwitchPromptOpen = false;
        PerformModeSwitch(_pendingSwitchToMarkdown);
    }

    private void PerformModeSwitch(bool toMarkdown)
    {
        if (_entry is null)
        {
            return;
        }

        _pendingSwitchToMarkdown = toMarkdown;
        _suppressDirtyTracking = true;
        if (toMarkdown)
        {
            // Rich text → Markdown: EntryMarkdownExporter.ConvertBody
            // is the documented conversion (see its degradation list).
            MarkdownSource = EntryMarkdownExporter.ConvertBody(Content);
            Content = MarkdownSource;
            IsMarkdownMode = true;
        }
        else
        {
            // Markdown → rich text: render the source to HTML and
            // store that; the Markdown form is not recoverable after
            // this, which the prompt states.
            var html = _markdownRenderer?.RenderPreview(MarkdownSource) ?? string.Empty;
            Content = _documentService.NormalizeStoredHtml(html);
            EditorHtml = _documentService.ToEditableHtml(Content);
            IsMarkdownMode = false;
            MarkdownSource = string.Empty;
            MarkdownPreviewFragment = string.Empty;
        }

        _entry.EditorMode = IsMarkdownMode ? EntryEditorMode.Markdown : EntryEditorMode.RichText;
        RefreshMarkdownPreview();
        _suppressDirtyTracking = false;
        EditorModeText = Localizer.GetString(IsMarkdownMode ? "Diary.Editor.Mode.Markdown" : "Diary.Editor.RichText");
        MarkDirty();
        StatusChanged?.Invoke(this, EventArgs.Empty);
        EditorDocumentReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CancelModeSwitch()
    {
        IsModeSwitchPromptOpen = false;
    }

    /// <summary>
    /// The open entry's content as stored HTML, for "save as template"
    /// (templates are an HTML-format library): Markdown entries are
    /// rendered first so the template stays usable in both modes'
    /// creation flow.
    /// </summary>
    public string GetTemplateContent()
    {
        if (!IsMarkdownMode)
        {
            return Content;
        }

        var html = _markdownRenderer?.RenderPreview(MarkdownSource) ?? string.Empty;
        return _documentService.NormalizeStoredHtml(html);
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
        PersistFontSetting(SettingKeys.EditorFontFamily, value);
    }

    partial void OnSelectedFontSizeChanged(int value)
    {
        PersistFontSetting(SettingKeys.EditorFontSize, value);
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
        // Reload ONLY the key that changed. Reloading the whole set
        // here reverted the user's pick (2026-12-17 report: the
        // font-size selector did nothing): the old pair write
        // persisted family first, its SettingsChanged reload read
        // the not-yet-written old size back over the new pick, and
        // the pair write then stored the reverted value.
        if (key is not (SettingKeys.EditorFontFamily or SettingKeys.EditorFontSize
            or SettingKeys.AutoSaveEnabled or SettingKeys.AutoSaveIntervalSeconds))
        {
            return;
        }

        var wasLoading = _isLoadingSettings;
        _isLoadingSettings = true;
        try
        {
            switch (key)
            {
                case SettingKeys.EditorFontFamily:
                    SelectedFontFamily = await _settingsService.GetAsync(SettingKeys.EditorFontFamily, SettingKeys.DefaultEditorFontFamily);
                    break;
                case SettingKeys.EditorFontSize:
                    SelectedFontSize = await _settingsService.GetAsync(SettingKeys.EditorFontSize, SettingKeys.DefaultEditorFontSize);
                    break;
                case SettingKeys.AutoSaveEnabled:
                    AutoSaveEnabled = await _settingsService.GetAsync(SettingKeys.AutoSaveEnabled, SettingKeys.DefaultAutoSaveEnabled);
                    break;
                case SettingKeys.AutoSaveIntervalSeconds:
                    AutoSaveIntervalSeconds = await _settingsService.GetAsync(SettingKeys.AutoSaveIntervalSeconds, SettingKeys.DefaultAutoSaveIntervalSeconds);
                    break;
            }
        }
        finally
        {
            _isLoadingSettings = wasLoading;
        }
    }

    private void PersistFontSetting<T>(string key, T value)
    {
        if (_isLoadingSettings)
        {
            return;
        }

        // Write only the key that changed, capturing the picked
        // value now — never re-read the property after an await,
        // where a settings reload may have moved it.
        _ = _settingsService.SetAsync(key, value);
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

    /// <summary>
    /// Stores a picked generic file through the attachment pipeline
    /// and asks the view to insert an attachment card at the caret.
    /// Oversize files throw <see cref="AttachmentTooLargeException"/>
    /// (from the storage service) so the caller can show the specific
    /// limit message; the check here is only the cheap early-out.
    /// </summary>
    public async Task<EditorAttachmentInsertResult?> InsertAttachmentFromFileAsync(
        byte[] bytes,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        if (_entry is null)
        {
            return null;
        }

        if (bytes.Length > AttachmentLimits.MaxFileSizeBytes)
        {
            throw new AttachmentTooLargeException(AttachmentLimits.MaxFileSizeBytes);
        }

        var contentType = AttachmentContentType.FromFileName(fileName);
        await using var stream = new MemoryStream(bytes);
        var saved = await _attachmentStorageService.SaveFileAsync(_entry.Id, stream, fileName, contentType, cancellationToken);
        var result = new EditorAttachmentInsertResult(saved.AttachmentId, saved.FileName, bytes.Length, saved.RelativePath);
        ShowTagHint("Diary.Editor.FileAttached");
        StatusChanged?.Invoke(this, EventArgs.Empty);
        AttachmentInsertRequested?.Invoke(this, result);
        return result;
    }

    /// <summary>
    /// Opens a stored attachment with the system handler (the
    /// attachment-card tap flow). False when the attachment or the
    /// platform seam is unavailable or no handler accepted the file.
    /// </summary>
    public async Task<bool> OpenAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        if (_attachmentRepository is null || _fileOpenService is null)
        {
            return false;
        }

        var attachment = await _attachmentRepository.GetByIdAsync(attachmentId, cancellationToken);
        if (attachment is null)
        {
            return false;
        }

        return await _fileOpenService.OpenFileAsync(attachment.LocalPath, attachment.ContentType, cancellationToken);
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
        EditorModeText = Localizer.GetString(IsMarkdownMode ? "Diary.Editor.Mode.Markdown" : "Diary.Editor.RichText");
        if (IsModeSwitchPromptOpen)
        {
            ModeSwitchPromptText = Localizer.GetString(
                _pendingSwitchToMarkdown ? "Diary.Editor.SwitchToMarkdown.Body" : "Diary.Editor.SwitchToRichText.Body");
        }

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
