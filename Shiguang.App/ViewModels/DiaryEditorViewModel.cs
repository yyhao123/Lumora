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
    private readonly IEntrySnapshotRepository? _snapshotRepository;
    private readonly IDiaryTagRepository? _tagRepository;
    private readonly object _saveTaskLock = new();
    private readonly List<(Guid EntryId, Task SaveTask)> _inFlightSaves = [];
    private DiaryEntry? _entry;
    // Status-bar counts for the OPEN entry (desktop bottom bar:
    // 附件：N 标签：N). They were never assigned anywhere, so the
    // bar permanently showed 0/0 even for tagged entries with
    // attachments (2026-12-21 user report). Refreshed on load and
    // after attachment inserts; generation-guarded so a slow read
    // for a previous entry cannot overwrite the current counts.
    private int _attachmentCount;
    private int _tagCount;
    private int _statusCountsGeneration;
    // Markdown-unique model: a legacy rich-text entry converts to
    // Markdown only when its BODY was actually edited and then
    // saved. _loadedBodyContent is the normalized body as loaded;
    // _legacyBodyEdited tracks a real body change against it
    // (metadata/title edits never convert).
    private string _loadedBodyContent = string.Empty;
    private bool _legacyBodyEdited;
    private Guid? _lastConversionSnapshotId;
    private IReadOnlyList<RichTextLoss> _pendingConversionLosses = [];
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
    private string _headerDateTimeText = string.Empty;

    /// <summary>Mobile top bar, bold part: 2026年12月19日.</summary>
    [ObservableProperty]
    private string _headerDateOnlyText = string.Empty;

    /// <summary>Mobile top bar, muted part: 21:56 周六.</summary>
    [ObservableProperty]
    private string _headerTimeWeekdayText = string.Empty;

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
    private bool _defaultSourceView;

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
            // The wysiwyg surface holds display form (attachment
            // images as data URIs); the stored source keeps the
            // relative attachments/… reference.
            MarkdownSource = _documentService.FromDisplayMarkdown(source, CurrentEntryId);
        }
    }

    /// <summary>
    /// The Markdown source in the form the wysiwyg surface must
    /// receive: stored attachment image references resolved to
    /// data URIs (a WebView page cannot resolve the relative
    /// stored path, so synced images rendered broken).
    /// </summary>
    public string DisplayMarkdownSource => _documentService.ToDisplayMarkdown(MarkdownSource);

    /// <summary>
    /// True while the open entry is a legacy rich-text entry not
    /// yet converted. It renders and edits exactly as before;
    /// conversion happens lazily on the first body-edit save.
    /// </summary>
    [ObservableProperty]
    private bool _isLegacyRichText;

    /// <summary>
    /// Source view of a Markdown entry: the same stored Markdown,
    /// shown as source (native surface) instead of wysiwyg
    /// (Vditor). A pure view switch — toggling never converts,
    /// never dirties, and an unedited document's bytes are
    /// untouched (the Vditor dirty gate still owns pulls).
    /// </summary>
    [ObservableProperty]
    private bool _isSourceView;

    /// <summary>Quiet inline notice shown while a legacy entry's body edit awaits its converting save.</summary>
    [ObservableProperty]
    private bool _isConversionBannerVisible;

    [ObservableProperty]
    private string _conversionBannerText = string.Empty;

    /// <summary>Post-conversion notice with undo (restore the pre-conversion snapshot).</summary>
    [ObservableProperty]
    private bool _isConvertedNoticeVisible;

    [ObservableProperty]
    private string _convertedNoticeText = string.Empty;

    /// <summary>True while the history-version panel is open.</summary>
    [ObservableProperty]
    private bool _isHistoryOpen;

    [ObservableProperty]
    private string _historyStatusText = string.Empty;

    /// <summary>More-menu label for the source/wysiwyg view toggle.</summary>
    public string SourceViewMenuText => Localizer.GetString(
        IsSourceView ? "Diary.Editor.View.Wysiwyg" : "Diary.Editor.View.Source");

    partial void OnIsSourceViewChanged(bool value)
    {
        OnPropertyChanged(nameof(SourceViewMenuText));
    }

    /// <summary>History rows for the open entry, newest first.</summary>
    public ObservableCollection<EntrySnapshotItemViewModel> HistoryItems { get; } = [];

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
        IDiaryLockCoordinator? lockCoordinator = null,
        IEntrySnapshotRepository? snapshotRepository = null,
        IDiaryTagRepository? tagRepository = null)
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
        _snapshotRepository = snapshotRepository;
        _tagRepository = tagRepository;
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

    /// <summary>
    /// Monotonic load generation: bumped on every LoadEntry (and
    /// on the lazy rich→Markdown conversion reload). The Vditor
    /// surface records which generation its page actually holds;
    /// the host keeps the pane hidden while they differ, so
    /// reopening the editor can never flash the previous entry's
    /// document while the new one is still being pushed into the
    /// page (stale-content incident, 2026-12-20).
    /// </summary>
    public int DocumentGeneration { get; private set; }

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

    /// <summary>「这一天」消费卡：编辑页正文下方（与阅读页同口径）。</summary>
    public event EventHandler? DayCardLedgerRequested;
    public event EventHandler? DayCardLoadRequested;

    [ObservableProperty] private bool _hasDayCard;
    [ObservableProperty] private string _dayCardTotalText = string.Empty;
    [ObservableProperty] private bool _dayCardAmountsHidden;
    [ObservableProperty] private IReadOnlyList<AccountingTxItemViewModel> _dayCardItems = [];
    private string _dayCardRawTotal = string.Empty;
    private IReadOnlyList<AccountingTxItemViewModel> _dayCardRawItems = [];

    public void SetDayCard(AccountingDayCard? card)
    {
        if (card is null) { HasDayCard=false; DayCardItems=[]; DayCardTotalText=string.Empty; _dayCardRawItems=[]; _dayCardRawTotal=string.Empty; return; }
        _dayCardRawTotal=card.TotalText; _dayCardRawItems=card.Items; DayCardAmountsHidden=card.AmountsHidden;
        ApplyDayCardVisibility(); HasDayCard=true;
    }
    [RelayCommand] private void ToggleDayCardAmounts(){ DayCardAmountsHidden=!DayCardAmountsHidden; ApplyDayCardVisibility(); }
    [RelayCommand] private void OpenDayCardLedger()=>DayCardLedgerRequested?.Invoke(this,EventArgs.Empty);
    private void ApplyDayCardVisibility(){
        var hidden=Localizer.GetString("Accounting.Hidden");
        DayCardTotalText=DayCardAmountsHidden?hidden:_dayCardRawTotal;
        DayCardItems=DayCardAmountsHidden?_dayCardRawItems.Select(i=>new AccountingTxItemViewModel{Id=i.Id,Title=i.Title,Subtitle=i.Subtitle,AmountText=hidden,IconPath=i.IconPath}).ToList():_dayCardRawItems;
    }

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
        DocumentGeneration++;
        _entry = entry;
        _attachmentCount = 0;
        _tagCount = 0;
        var countsGeneration = ++_statusCountsGeneration;
        Title = entry is null || entry.Title == UiFormat.UntitledSentinel ? string.Empty : entry.Title;
        Content = entry?.Content ?? string.Empty;
        IsMarkdownMode = entry?.EditorMode == EntryEditorMode.Markdown;
        MarkdownSource = IsMarkdownMode ? Content : string.Empty;
        RefreshMarkdownPreview();
        // The rich HTML form is only ever shown for legacy
        // rich-text entries. Converting a Markdown entry here
        // re-read and base64-inlined every attachment image a
        // second time (the wysiwyg apply does it once) on the UI
        // thread before the editor could even open — the
        // large-entry slow-open complaint (2026-12-20).
        EditorHtml = IsMarkdownMode
            ? string.Empty
            : _documentService.ToEditableHtml(Content);
        HasSelection = entry is not null;
        IsDirty = false;
        IsSaving = false;
        SaveRequiresUnlock = false;
        IsDecryptionFailed = entry?.DecryptionFailed ?? false;
        SaveBlockedDecryptionFailed = false;
        IsLegacyRichText = entry is { EditorMode: EntryEditorMode.RichText };
        IsSourceView = _defaultSourceView && IsMarkdownMode;
        _loadedBodyContent = IsLegacyRichText ? _documentService.NormalizeStoredHtml(Content) : string.Empty;
        _legacyBodyEdited = false;
        _pendingConversionLosses = [];
        IsConversionBannerVisible = false;
        IsConvertedNoticeVisible = false;
        _lastConversionSnapshotId = null;
        IsHistoryOpen = false;
        HistoryStatusText = string.Empty;
        HistoryItems.Clear();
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
        if (entry is not null)
        {
            _ = RefreshStatusCountsAsync(entry.Id, countsGeneration);
        }

        SetDayCard(null);
        EditorDocumentReloadRequested?.Invoke(this, EventArgs.Empty);
        if (entry is not null) DayCardLoadRequested?.Invoke(this, EventArgs.Empty);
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
        return status with
        {
            SaveState = saveState,
            AttachmentCount = _attachmentCount,
            TagCount = _tagCount,
        };
    }

    /// <summary>
    /// Re-reads the open entry's attachment/tag counts for the
    /// status bar. Shells call this after surfaces refresh (sync
    /// landing, external tag edits) so the counts cannot go stale
    /// while the entry stays open.
    /// </summary>
    public async Task RefreshStatusCountsAsync()
    {
        if (_entry is { } entry)
        {
            await RefreshStatusCountsAsync(entry.Id, ++_statusCountsGeneration);
        }
    }

    private async Task RefreshStatusCountsAsync(Guid entryId, int generation)
    {
        try
        {
            var attachments = _attachmentRepository is null
                ? 0
                : (await _attachmentRepository.ListByEntryAsync(entryId)).Count;
            var tags = _tagRepository is null
                ? 0
                : await _tagRepository.CountTagsByEntryAsync(entryId);

            if (generation != _statusCountsGeneration || _entry?.Id != entryId)
            {
                return;
            }

            if (_attachmentCount != attachments || _tagCount != tags)
            {
                _attachmentCount = attachments;
                _tagCount = tags;
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            // A status-bar count must never take the editor down.
            Diagnostics.CrashLog.WriteCrash("DiaryEditorViewModel.RefreshStatusCountsAsync", ex);
        }
    }

    /// <summary>
    /// Waits for all in-flight local save transactions (including
    /// saves started for a previously open entry before switching)
    /// to finish committing to SQLite.
    /// </summary>
    public async Task WaitForPendingSavesAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task[] snapshot;
            lock (_saveTaskLock)
            {
                if (_inFlightSaves.Count == 0)
                {
                    return;
                }

                snapshot = _inFlightSaves.Select(item => item.SaveTask).ToArray();
            }

            await Task.WhenAll(snapshot).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task SaveAsync(bool isAutoSave = false)
    {
        var entry = _entry;
        if (entry is null)
        {
            return Task.CompletedTask;
        }

        // Capture editor state synchronously before any await so
        // switching to another entry mid-save never mixes fields
        // or drops the original entry's commit.
        var snapshotTitle = string.IsNullOrWhiteSpace(Title) ? UiFormat.UntitledSentinel : Title.Trim();
        var shouldConvertLegacy = IsLegacyRichText && _legacyBodyEdited && !IsDecryptionFailed;
        var isMarkdown = IsMarkdownMode;
        var snapshotMarkdown = MarkdownSource;
        var snapshotContent = Content;

        IsBusy = true;
        IsSaving = true;
        StatusChanged?.Invoke(this, EventArgs.Empty);

        var entryId = entry.Id;
        var saveTask = SaveEntryCoreAsync(
            entry, snapshotTitle, shouldConvertLegacy, isMarkdown,
            snapshotMarkdown, snapshotContent, isAutoSave);
        var record = (entryId, saveTask);
        lock (_saveTaskLock)
        {
            _inFlightSaves.Add(record);
        }

        _ = saveTask.ContinueWith(
            _ =>
            {
                lock (_saveTaskLock)
                {
                    _inFlightSaves.Remove(record);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return saveTask;
    }

    private async Task SaveEntryCoreAsync(
        DiaryEntry entry,
        string snapshotTitle,
        bool shouldConvertLegacy,
        bool isMarkdown,
        string snapshotMarkdown,
        string snapshotContent,
        bool isAutoSave)
    {
        var convertedThisSave = false;
        try
        {
            entry.Title = snapshotTitle;
            if (shouldConvertLegacy)
            {
                // Lazy conversion (Markdown-unique model): the body
                // was really edited, so this save converts. The
                // edited rich state is snapshotted FIRST — if the
                // snapshot is refused (locked diary) nothing has
                // mutated yet and the entry stays dirty for retry.
                var richHtml = _documentService.NormalizeStoredHtml(snapshotContent);
                EntrySnapshot? snapshot = null;
                if (_snapshotRepository is not null)
                {
                    snapshot = await _snapshotRepository.CreateAsync(
                        entry.Id, EntrySnapshotReason.BeforeMarkdownConversion,
                        EntryEditorMode.RichText, entry.Title, richHtml);
                }

                var convertedMarkdown = EntryMarkdownExporter.ConvertBody(richHtml);
                var losses = RichTextLossAnalyzer.Analyze(richHtml);
                if (ReferenceEquals(_entry, entry))
                {
                    _pendingConversionLosses = losses;
                    _suppressDirtyTracking = true;
                    MarkdownSource = convertedMarkdown;
                    Content = convertedMarkdown;
                    IsMarkdownMode = true;
                    IsLegacyRichText = false;
                    IsSourceView = false;
                    _suppressDirtyTracking = false;
                    _legacyBodyEdited = false;
                    IsConversionBannerVisible = false;
                    _lastConversionSnapshotId = snapshot?.Id;
                    EditorModeText = Localizer.GetString("Diary.Editor.Mode.Markdown");
                    DocumentGeneration++;
                }

                isMarkdown = true;
                snapshotMarkdown = convertedMarkdown;
                convertedThisSave = true;
            }

            if (isMarkdown)
            {
                // Markdown entries store the source verbatim — the
                // write → save → reopen loop must be lossless, so no
                // HTML normalization ever touches it.
                entry.EditorMode = EntryEditorMode.Markdown;
                entry.Content = snapshotMarkdown;
                if (ReferenceEquals(_entry, entry))
                {
                    Content = entry.Content;
                }
            }
            else
            {
                entry.EditorMode = EntryEditorMode.RichText;
                entry.Content = _documentService.NormalizeStoredHtml(snapshotContent);
                if (ReferenceEquals(_entry, entry))
                {
                    Content = entry.Content;
                }
            }

            await _diaryRepository.SaveAsync(entry);
            var stillCurrent = ReferenceEquals(_entry, entry);
            if (stillCurrent)
            {
                SaveRequiresUnlock = false;
                SaveBlockedDecryptionFailed = false;
                IsDirty = false;
                LockDeferredNotice = string.Empty;
                LastSavedAt = DateTimeOffset.Now;
            }

            // A successful save is user activity (resets the idle
            // clock) and releases any lock deferred for this editor.
            _encryptionSession?.Touch();
            if (stillCurrent)
            {
                _lockCoordinator?.NotifySaveCompleted();
                RefreshEntryChrome();
                if (convertedThisSave)
                {
                    // Quiet post-conversion notice + undo; the surface
                    // switch to wysiwyg rides the reload below.
                    ConvertedNoticeText = BuildConvertedNoticeText(_pendingConversionLosses);
                    IsConvertedNoticeVisible = _lastConversionSnapshotId is not null;
                    EditorDocumentReloadRequested?.Invoke(this, EventArgs.Empty);
                }

                StatusChanged?.Invoke(this, EventArgs.Empty);
            }

            if (isAutoSave)
            {
                if (EntryAutoSaved is not null)
                {
                    await EntryAutoSaved.Invoke(entry);
                }
            }
            else if (EntrySaved is not null)
            {
                await EntrySaved.Invoke(entry);
            }
        }
        catch (DiaryEncryptionLockedException)
        {
            if (ReferenceEquals(_entry, entry))
            {
                SaveRequiresUnlock = true;
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (DiaryDecryptionFailedException)
        {
            if (ReferenceEquals(_entry, entry))
            {
                SaveBlockedDecryptionFailed = true;
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            if (ReferenceEquals(_entry, entry))
            {
                IsSaving = false;
                IsBusy = false;
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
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

    /// <summary>
    /// Opens an attachment referenced by its stored relative path
    /// (attachments/…) — the Markdown attachment link's click
    /// target in the wysiwyg surface. The reference itself is
    /// preserved verbatim in the source; resolution is by path
    /// against this entry's attachment rows.
    /// </summary>
    public async Task<bool> OpenAttachmentByPathAsync(string storedPath, CancellationToken cancellationToken = default)
    {
        if (_entry is null || _attachmentRepository is null || _fileOpenService is null
            || string.IsNullOrWhiteSpace(storedPath))
        {
            return false;
        }

        var normalized = Uri.UnescapeDataString(storedPath.Trim()).Replace('\\', '/');
        normalized = Shiguang.Core.Attachments.AttachmentFileName.PortableReference(normalized) ?? normalized;
        var attachments = await _attachmentRepository.ListByEntryAsync(_entry.Id, cancellationToken);
        var match = attachments.FirstOrDefault(attachment =>
            Shiguang.Core.Attachments.AttachmentCrypto.LogicalName(
                attachment.LocalPath.Replace('\\', '/'))
                .EndsWith(normalized, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            // Entries synced before the landing-name alignment hold
            // the file under a fresh random stored name; match the
            // single row sharing the referenced {base}_…{ext} shape.
            var referencedName = normalized[(normalized.LastIndexOf('/') + 1)..];
            var extension = Path.GetExtension(referencedName);
            var stem = extension.Length > 0 ? referencedName[..^extension.Length] : referencedName;
            var underscore = stem.LastIndexOf('_');
            if (underscore > 0)
            {
                var baseName = stem[..underscore];
                var candidates = attachments.Where(attachment =>
                {
                    var name = Shiguang.Core.Attachments.AttachmentCrypto.LogicalName(
                        Path.GetFileName(attachment.LocalPath));
                    return name.StartsWith(baseName + "_", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
                }).ToList();
                match = candidates.Count == 1 ? candidates[0] : null;
            }
        }
        return match is not null
            && await OpenAttachmentCoreAsync(match, cancellationToken);
    }

    /// <param name="fromUserEdit">
    /// True for input-driven reports from the page; false for the
    /// save-time pull, whose normalized page HTML must never by
    /// itself count as a body edit (a metadata-only save of a
    /// legacy entry must not convert it).
    /// </param>
    public void UpdateEditorHtml(string editorHtml, bool fromUserEdit = true)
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
        if (fromUserEdit)
        {
            NoteLegacyBodyEditState();
        }
    }

    /// <summary>
    /// Recomputes whether the legacy body really changed and
    /// refreshes the quiet conversion banner with the measured
    /// loss list for the CURRENT body (无损 when nothing hits).
    /// </summary>
    private void NoteLegacyBodyEditState()
    {
        if (!IsLegacyRichText || IsDecryptionFailed)
        {
            return;
        }

        _legacyBodyEdited = !string.Equals(Content, _loadedBodyContent, StringComparison.Ordinal);
        if (!_legacyBodyEdited)
        {
            IsConversionBannerVisible = false;
            return;
        }

        _pendingConversionLosses = RichTextLossAnalyzer.Analyze(Content);
        ConversionBannerText = _pendingConversionLosses.Count == 0
            ? Localizer.GetString("Diary.Editor.Conversion.BannerLossless")
            : Localizer.GetFormatString(
                "Diary.Editor.Conversion.BannerLossy", DescribeLosses(_pendingConversionLosses));
        IsConversionBannerVisible = true;
    }

    private string DescribeLosses(IReadOnlyList<RichTextLoss> losses)
    {
        return string.Join(
            Localizer.GetString("Diary.Editor.Conversion.LossSeparator"),
            losses.Select(loss => Localizer.GetFormatString(
                "Diary.Editor.Conversion.LossItem",
                Localizer.GetString($"Diary.Editor.Conversion.Loss.{loss.Kind}"),
                loss.Count)));
    }

    private string BuildConvertedNoticeText(IReadOnlyList<RichTextLoss> losses)
    {
        return losses.Count == 0
            ? Localizer.GetString("Diary.Editor.Conversion.DoneLossless")
            : Localizer.GetFormatString(
                "Diary.Editor.Conversion.DoneLossy", DescribeLosses(losses));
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

    private bool _markdownPreviewStale = true;

    /// <summary>
    /// Marks the preview fragment stale WITHOUT rendering it.
    /// Rendering inlines every attachment image as a data URI and
    /// runs Markdig over the whole document; doing that on load
    /// and on every keystroke (the old behaviour) made
    /// image-bearing entries slow to open and laggy to type in,
    /// although the preview half is almost never on screen — the
    /// wysiwyg surface is the production view. The fragment is
    /// built on demand by <see cref="EnsureMarkdownPreview"/>
    /// when the native surface actually flips to preview.
    /// </summary>
    private void RefreshMarkdownPreview()
    {
        _markdownPreviewStale = true;
        if (!IsMarkdownMode)
        {
            MarkdownPreviewFragment = string.Empty;
        }
    }

    /// <summary>Builds the preview fragment if the source changed since it was last built.</summary>
    public void EnsureMarkdownPreview()
    {
        if (!_markdownPreviewStale)
        {
            return;
        }

        _markdownPreviewStale = false;
        MarkdownPreviewFragment = IsMarkdownMode && _markdownRenderer is not null
            ? _markdownRenderer.RenderPreview(_documentService.ToDisplayMarkdown(MarkdownSource))
            : string.Empty;
    }

    /// <summary>
    /// Toggles between wysiwyg and source view of a Markdown
    /// entry. View-only: the hosting view pulls the Vditor page
    /// (dirty-gated) before showing source and re-applies the
    /// document when returning, so unedited bytes never change.
    /// Legacy rich-text entries have no source view — they keep
    /// their original surface until lazy conversion.
    /// </summary>
    [RelayCommand]
    private void ToggleSourceView()
    {
        if (_entry is null || !IsMarkdownMode)
        {
            return;
        }

        IsSourceView = !IsSourceView;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Opens the history panel and loads this entry's snapshots.</summary>
    [RelayCommand]
    private async Task OpenHistoryAsync()
    {
        if (_entry is null)
        {
            return;
        }

        IsHistoryOpen = true;
        await RefreshHistoryAsync();
    }

    [RelayCommand]
    private void CloseHistory()
    {
        IsHistoryOpen = false;
    }

    private async Task RefreshHistoryAsync()
    {
        HistoryItems.Clear();
        HistoryStatusText = string.Empty;
        if (_entry is null || _snapshotRepository is null)
        {
            HistoryStatusText = Localizer.GetString("Diary.History.Empty");
            return;
        }

        try
        {
            var snapshots = await _snapshotRepository.ListByEntryAsync(_entry.Id);
            foreach (var snapshot in snapshots)
            {
                HistoryItems.Add(new EntrySnapshotItemViewModel(snapshot, Localizer));
            }

            if (HistoryItems.Count == 0)
            {
                HistoryStatusText = Localizer.GetString("Diary.History.Empty");
            }
        }
        catch (Exception)
        {
            HistoryStatusText = Localizer.GetString("Diary.History.LoadFailed");
        }
    }

    /// <summary>
    /// Restores one snapshot: the current state is snapshotted
    /// first (so a mistaken restore is itself undoable), then
    /// title/content/mode are written through the normal save
    /// path. Attachment rows are never touched. Refused for a
    /// decryption-failed entry or snapshot — stored ciphertext
    /// is never overwritten.
    /// </summary>
    [RelayCommand]
    private async Task RestoreSnapshotAsync(EntrySnapshotItemViewModel? item)
    {
        if (item is null || _entry is null || IsDecryptionFailed || item.Snapshot.DecryptionFailed)
        {
            return;
        }

        var snapshot = item.Snapshot;
        if (snapshot.EntryId != _entry.Id)
        {
            return;
        }

        try
        {
            if (_snapshotRepository is not null)
            {
                var currentContent = IsMarkdownMode
                    ? MarkdownSource
                    : _documentService.NormalizeStoredHtml(Content);
                await _snapshotRepository.CreateAsync(
                    _entry.Id, EntrySnapshotReason.BeforeRestore,
                    IsMarkdownMode ? EntryEditorMode.Markdown : EntryEditorMode.RichText,
                    string.IsNullOrWhiteSpace(Title) ? UiFormat.UntitledSentinel : Title.Trim(),
                    currentContent);
            }

            _entry.Title = snapshot.Title;
            _entry.Content = snapshot.Content;
            _entry.EditorMode = snapshot.EditorMode;
            await _diaryRepository.SaveAsync(_entry);
            var restored = _entry;
            LoadEntry(restored);
            IsHistoryOpen = true;
            ConvertedNoticeText = Localizer.GetString("Diary.History.Restored");
            IsConvertedNoticeVisible = true;
            _lastConversionSnapshotId = null;
            await RefreshHistoryAsync();
            StatusChanged?.Invoke(this, EventArgs.Empty);
            if (EntrySaved is not null)
            {
                await EntrySaved.Invoke(restored);
            }
        }
        catch (DiaryEncryptionLockedException)
        {
            HistoryStatusText = Localizer.GetString("Diary.History.Locked");
        }
        catch (DiaryDecryptionFailedException)
        {
            HistoryStatusText = Localizer.GetString("Diary.Editor.DecryptionFailed");
        }
    }

    /// <summary>Undo of the lazy conversion: restore its pre-conversion snapshot.</summary>
    [RelayCommand]
    private async Task UndoConversionAsync()
    {
        if (_entry is null || _snapshotRepository is null || _lastConversionSnapshotId is not { } snapshotId)
        {
            return;
        }

        var snapshots = await _snapshotRepository.ListByEntryAsync(_entry.Id);
        var target = snapshots.FirstOrDefault(snapshot => snapshot.Id == snapshotId);
        IsConvertedNoticeVisible = false;
        if (target is not null)
        {
            await RestoreSnapshotAsync(new EntrySnapshotItemViewModel(target, Localizer));
            IsHistoryOpen = false;
        }
    }

    [RelayCommand]
    private void DismissConvertedNotice()
    {
        IsConvertedNoticeVisible = false;
    }

    /// <summary>
    /// The open entry's content as Markdown, for "save as
    /// template" (templates are a Markdown library under the
    /// Markdown-unique model): a legacy rich-text entry converts
    /// on the way into the template, the entry itself is untouched.
    /// </summary>
    public string GetTemplateContent()
    {
        return IsMarkdownMode
            ? MarkdownSource
            : EntryMarkdownExporter.ConvertBody(Content);
    }

    /// <summary>
    /// Replaces the open (Markdown) entry's body with template
    /// content picked from inside the editor — the 写日记 flow now
    /// opens a blank page first and offers 「选择模板」 in-page, so
    /// applying happens here instead of seeding at creation. Null
    /// clears back to blank. The caller only offers this while the
    /// body is still untouched, so nothing the user typed can be
    /// overwritten. Returns the normalized Markdown now in the
    /// editor (the caller's pristine-seed reference).
    /// </summary>
    public string ApplyTemplateContent(string? templateContent)
    {
        if (_entry is null || !IsMarkdownMode || IsDecryptionFailed)
        {
            return MarkdownSource;
        }

        var markdown = templateContent is null
            ? string.Empty
            : TemplateContent.ToMarkdown(templateContent);
        // Setting the source marks dirty (autosave persists it)
        // and the reload pushes the new document into the
        // wysiwyg surface, replacing the blank page in place.
        MarkdownSource = markdown;
        DocumentGeneration++;
        EditorDocumentReloadRequested?.Invoke(this, EventArgs.Empty);
        return markdown;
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
            _defaultSourceView = await _settingsService.GetAsync(SettingKeys.NewEntryEditorMode, "RichText") == "Markdown";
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
            or SettingKeys.AutoSaveEnabled or SettingKeys.AutoSaveIntervalSeconds
            or SettingKeys.NewEntryEditorMode))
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
                case SettingKeys.NewEntryEditorMode:
                    _defaultSourceView = await _settingsService.GetAsync(SettingKeys.NewEntryEditorMode, "RichText") == "Markdown";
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
        await RefreshStatusCountsAsync();
        ShowTagHint("Diary.Editor.ImageAttached");
        StatusChanged?.Invoke(this, EventArgs.Empty);
        // Enter the page as a display thumbnail, not the full-size
        // photo: megabytes of base64 through the JS bridge and a
        // full-size WebView decode made image entries crawl. The
        // pull path maps the thumbnail back to RelativePath, so
        // the saved body still references the original file.
        // Thumbnail generation (decode + scale + encode) off the
        // UI thread; it also warms the disk cache so the next open
        // of this entry is a cache hit.
        var displaySource = await Task.Run(
            () => _documentService.ToDisplayImageDataUri(result.RelativePath)) ?? dataUrl;
        return new EditorImageInsertResult(displaySource, result.RelativePath, result.FileName);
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
        await RefreshStatusCountsAsync();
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

        return await OpenAttachmentCoreAsync(attachment, cancellationToken);
    }

    /// <summary>
    /// External open, stage 2: an encrypted attachment is served
    /// to the system handler from memory (Android content
    /// provider, URI grant) — never via a plaintext temp file.
    /// Desktop has no equivalent mechanism and returns false;
    /// the caller shows the open-failed hint and the attachment
    /// can still be viewed in-app or exported (export is
    /// plaintext, labelled as such). A plaintext row (pre-
    /// migration) opens by path as before.
    /// </summary>
    private async Task<bool> OpenAttachmentCoreAsync(
        DiaryAttachment attachment, CancellationToken cancellationToken)
    {
        if (_fileOpenService is null)
        {
            return false;
        }

        if (attachment.EncryptionVersion == 0)
        {
            return await _fileOpenService.OpenFileAsync(
                attachment.LocalPath, attachment.ContentType, cancellationToken);
        }

        if (_encryptionSession is not { IsUnlocked: true } session
            || attachment.WrappedDek is not { Length: > 0 } wrappedDek)
        {
            return false;
        }

        return await _fileOpenService.OpenEncryptedAttachmentAsync(
            new EncryptedAttachmentOpenRequest(
                attachment.Id, attachment.DiaryEntryId, attachment.LocalPath,
                attachment.FileName, attachment.ContentType, attachment.SizeBytes,
                wrappedDek, session)
            {
                ReadPlaintextAsync = _attachmentStorageService is { } storage
                    ? () => storage.ReadAllBytesAsync(attachment)
                    : null,
            },
            cancellationToken);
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
        if (IsConversionBannerVisible)
        {
            NoteLegacyBodyEditState();
        }

        OnPropertyChanged(nameof(SourceViewMenuText));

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
            HeaderDateTimeText = string.Empty;
            HeaderDateOnlyText = string.Empty;
            HeaderTimeWeekdayText = string.Empty;
            HeaderMetaText = string.Empty;
            return;
        }

        HeaderDateText = UiFormat.DateWithWeekday(Localizer, _entry.DiaryDate);
        HeaderDateOnlyText = UiFormat.Date(Localizer, _entry.DiaryDate);
        HeaderTimeWeekdayText =
            $"{_entry.UpdatedAt.LocalDateTime:HH:mm} {UiFormat.WeekdayShort(Localizer, _entry.DiaryDate)}";
        HeaderDateTimeText = $"{HeaderDateOnlyText}  {HeaderTimeWeekdayText}";
        var state = IsDirty
            ? Localizer.GetString("Diary.Editor.Draft")
            : Localizer.GetString("Diary.Editor.Saved");
        HeaderMetaText = Localizer.GetFormatString("Diary.Editor.HeaderMeta", _entry.UpdatedAt.LocalDateTime, state);
    }
}
