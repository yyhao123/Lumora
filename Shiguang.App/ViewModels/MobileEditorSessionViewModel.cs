using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.App.Views;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entries;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The mobile editor session: opening entries, creating entries for
/// arbitrary dates （补记）, the meta chips + bottom sheets that replace
/// the desktop meta bar, and the insert bar above the keyboard. Split out
/// of MobileMainViewModel (architecture review item #1). Coordination
/// that spans features (list refreshes after close / create, shell status
/// text) is raised as events for the shell to handle.
/// </summary>
public sealed partial class MobileEditorSessionViewModel : LocalizedViewModelBase
{
    private readonly DiaryListViewModel _diaryList;
    private readonly IDiaryRepository _diaryRepository;
    private readonly IFilePickerService _filePickerService;
    private readonly ICameraCaptureService? _cameraCaptureService;
    private readonly MobileCardActionsViewModel _cardActions;
    private readonly TemplateLibraryViewModel? _templateLibrary;
    private readonly ISettingsService? _settingsService;
    private readonly IDiaryEncryptionSession? _encryptionSession;

    // Direct-create tracking (2026-12-24 写日记直达编辑页）: the
    // entry this session just created, the date it was created
    // for, and the body it was seeded with (default template, or
    // a template picked in-page; empty = blank). While the body
    // still equals the seed the editor shows the 「选择模板」
    // capsule; leaving with title/body/meta untouched discards
    // the draft instead of leaving an empty entry behind.
    private Guid? _createdEntryId;
    private DateOnly _createdDate;
    private string _seededBody = string.Empty;

    [ObservableProperty]
    private bool _isEditorOpen;

    [ObservableProperty]
    private bool _isTemplateSheetOpen;

    // Backfill badge （补记）: set only when this session created the
    // open entry for a non-today date via the day group's
    // 「＋ 再记」 capsule (or the calendar's empty-day flow) — editing
    // an old entry never claims to be a backfill.
    private bool _createdAsBackfill;

    [ObservableProperty]
    private string _backfillBadgeText = string.Empty;

    public bool ShowBackfillBadge => BackfillBadgeText.Length > 0;

    partial void OnBackfillBadgeTextChanged(string value) =>
        OnPropertyChanged(nameof(ShowBackfillBadge));

    private void RefreshBackfillBadge()
    {
        var date = DiaryEditor.CurrentEntry?.DiaryDate;
        if (!_createdAsBackfill || date is null
            || date.Value == DateOnly.FromDateTime(DateTime.Now))
        {
            BackfillBadgeText = string.Empty;
            return;
        }

        var key = date.Value.Year == DateTime.Now.Year
            ? "Mobile.Editor.BackfillBadge"
            : "Mobile.Editor.BackfillBadgeWithYear";
        BackfillBadgeText = Localizer.GetFormatString(
            key, date.Value.ToDateTime(TimeOnly.MinValue));
    }

    private void ClearBackfillBadge()
    {
        _createdAsBackfill = false;
        BackfillBadgeText = string.Empty;
    }

    /// <summary>
    /// The in-editor 「选择模板」 capsule: only on a just-created
    /// entry whose body is still exactly the seed (blank or the
    /// applied template). The first real keystroke hides it, so a
    /// template can never overwrite typed content.
    /// </summary>
    public bool ShowTemplateEntry =>
        IsEditorOpen
        && _templateLibrary is not null
        && _createdEntryId is { } createdId
        && createdId == DiaryEditor.CurrentEntryId
        && BodyMatchesSeed();

    private bool BodyMatchesSeed() =>
        NormalizeBody(DiaryEditor.MarkdownSource) == NormalizeBody(_seededBody);

    private static string NormalizeBody(string? body) =>
        string.Join("\n", (body ?? string.Empty)
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(line => line.TrimEnd()))
            .Trim();

    /// <summary>
    /// True while the just-created entry is exactly as created:
    /// no title, body still the seed, no meta/tag/attachment
    /// touches, date unmoved. Leaving in this state discards the
    /// draft (no empty entry, no recycle-bin row, no pending
    /// sync). A template seed alone does not count as content —
    /// the user typed nothing.
    /// </summary>
    private bool IsPristineCreatedEntry()
    {
        var entry = DiaryEditor.CurrentEntry;
        if (_createdEntryId is not { } createdId
            || entry is null
            || entry.Id != createdId
            || entry.DiaryDate != _createdDate
            || !string.IsNullOrWhiteSpace(DiaryEditor.Title)
            || !BodyMatchesSeed()
            || entry.CategoryId is not null
            || entry.Mood is not null
            || entry.Weather is not null
            || entry.IsPinned
            || entry.IsFavorite)
        {
            return false;
        }

        var status = DiaryEditor.GetStatus();
        return status.AttachmentCount == 0 && status.TagCount == 0;
    }

    private void ClearCreatedTracking()
    {
        _createdEntryId = null;
        _seededBody = string.Empty;
        OnPropertyChanged(nameof(ShowTemplateEntry));
    }

    // Markdown-unique model: new entries are always Markdown +
    // wysiwyg — the template sheet no longer asks the user to
    // pick a format. (SettingKeys.NewEntryEditorMode remains in
    // the sync settings list for compatibility; nothing reads it.)

    [ObservableProperty]
    private bool _isMetaSheetOpen;

    [ObservableProperty]
    private string _metaSheetTitle = string.Empty;

    private string _activeMetaSheet = string.Empty;

    public MobileEditorSessionViewModel(
        DiaryEditorViewModel diaryEditor,
        DiaryListViewModel diaryList,
        IDiaryRepository diaryRepository,
        IFilePickerService filePickerService,
        MobileCardActionsViewModel cardActions,
        ITemplateService? templateService = null,
        IFuXLocalizer? localizer = null,
        ISettingsService? settingsService = null,
        ICameraCaptureService? cameraCaptureService = null,
        IDiaryEncryptionSession? encryptionSession = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        DiaryEditor = diaryEditor;
        _diaryList = diaryList;
        _diaryRepository = diaryRepository;
        _filePickerService = filePickerService;
        _cameraCaptureService = cameraCaptureService;
        _cardActions = cardActions;
        _settingsService = settingsService;
        _encryptionSession = encryptionSession;
        _templateLibrary = templateService is null
            ? null
            : new TemplateLibraryViewModel(templateService, Localizer);
        DiaryEditor.PropertyChanged += OnDiaryEditorPropertyChanged;
    }

    /// <summary>The template library behind the new-entry bottom sheet (null in hand-built test graphs without a template service).</summary>
    public TemplateLibraryViewModel? TemplateLibrary => _templateLibrary;

    public DiaryEditorViewModel DiaryEditor { get; }

    /// <summary>Rows of the currently open editor meta bottom sheet (category / mood / weather).</summary>
    public ObservableCollection<MetaSheetOptionViewModel> MetaSheetOptions { get; } = [];

    /// <summary>Raised when the editor page closes via Back; the shell refreshes whichever tab is underneath.</summary>
    public event EventHandler? Closed;

    /// <summary>Raised after a new entry was created and opened; the shell refreshes the diary stream underneath.</summary>
    public event EventHandler? EntryCreated;

    /// <summary>Raised for status-line messages (insert failures, missing entries) the shell displays.</summary>
    public event Action<string>? StatusMessageRequested;

    /// <summary>
    /// Typed unlock intent (C2 R1): opening / creating while the
    /// book is locked submits an intent; the shell alone presents
    /// the whole-book login page and replays after unlock.
    /// </summary>
    public event Action<BookUnlockIntent>? BookUnlockRequested;

    // ---- Editor meta chips (mobile replacement for the desktop meta bar) ----

    public string CategoryChipText
    {
        get
        {
            var choice = DiaryEditor.SelectedCategoryChoice;
            var name = choice is { IsUncategorized: false }
                ? choice.Name
                : Localizer.GetString("Search.Uncategorized");
            return Localizer.GetFormatString("Mobile.Editor.CategoryChip", name);
        }
    }

    public string MoodChipText => Localizer.GetFormatString(
        "Mobile.Editor.MoodChip",
        DiaryEditor.SelectedMoodOption?.Value is null
            ? Localizer.GetString("Mobile.Editor.Unset")
            : DiaryEditor.SelectedMoodOption.Display);

    public string WeatherChipText => Localizer.GetFormatString(
        "Mobile.Editor.WeatherChip",
        DiaryEditor.SelectedWeatherOption?.Value is null
            ? Localizer.GetString("Mobile.Editor.Unset")
            : DiaryEditor.SelectedWeatherOption.Display);

    /// <summary>
    /// The mode-switch chip (Phase 2 package D): labelled with the
    /// mode a tap will switch TO; the switch itself goes through the
    /// editor's confirmation prompt (with the degradation notice).
    /// </summary>
    /// <summary>
    /// Source/wysiwyg view toggle chip (Markdown entries only):
    /// shows the TARGET view, a pure view switch over the same
    /// stored Markdown — never a format conversion.
    /// </summary>
    public string ModeChipText => DiaryEditor.IsSourceView
        ? Localizer.GetString("Diary.Editor.View.Wysiwyg")
        : Localizer.GetString("Diary.Editor.View.Source");

    [RelayCommand]
    private void SwitchEditorMode()
    {
        DiaryEditor.ToggleSourceViewCommand.Execute(null);
    }

    private void OnDiaryEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DiaryEditorViewModel.SelectedCategoryChoice):
                OnPropertyChanged(nameof(CategoryChipText));
                break;
            case nameof(DiaryEditorViewModel.SelectedMoodOption):
                OnPropertyChanged(nameof(MoodChipText));
                break;
            case nameof(DiaryEditorViewModel.SelectedWeatherOption):
                OnPropertyChanged(nameof(WeatherChipText));
                break;
            case nameof(DiaryEditorViewModel.IsPinned):
            case nameof(DiaryEditorViewModel.IsFavorite):
                // The pin / favorite chips carry no derived text of
                // their own; their active look is the meta-chip "on"
                // style class, driven by IsPinned / IsFavorite
                // bindings in the view.
                break;
            case nameof(DiaryEditorViewModel.HeaderDateOnlyText):
                // The entry date can move via the info page; the
                // badge follows it (and hides if it lands on today).
                RefreshBackfillBadge();
                break;
            case nameof(DiaryEditorViewModel.IsSourceView):
            case nameof(DiaryEditorViewModel.IsMarkdownMode):
                OnPropertyChanged(nameof(ModeChipText));
                break;
            case nameof(DiaryEditorViewModel.MarkdownSource):
            case nameof(DiaryEditorViewModel.Content):
            case nameof(DiaryEditorViewModel.Title):
                // First keystroke hides the 「选择模板」 capsule.
                OnPropertyChanged(nameof(ShowTemplateEntry));
                break;
        }
    }

    partial void OnIsEditorOpenChanged(bool value) =>
        OnPropertyChanged(nameof(ShowTemplateEntry));

    // ---- Opening entries ----

    [RelayCommand]
    private async Task OpenCardAsync(MobileEntryCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        // A click that lands right after a long-press on the same card is
        // the finger lifting off the action-sheet gesture, not a tap.
        if (_cardActions.TryConsumeSuppression(card.EntryId))
        {
            return;
        }

        await OpenEntryAsync(card.EntryId);
    }

    [RelayCommand]
    private async Task OpenSearchResultAsync(SearchResultViewModel? result)
    {
        if (result is not null)
        {
            await OpenEntryAsync(result.EntryId);
        }
    }

    public async Task OpenEntryAsync(Guid entryId)
    {
        try
        {
            var entry = await _diaryRepository.GetByIdAsync(entryId);
            if (entry is null)
            {
                StatusMessageRequested?.Invoke(Localizer.GetString("Shell.Status.EntryNotFound"));
                return;
            }

            // Phase 3 B4 (plan §六): a locked encrypted entry opens
            // the unlock page instead of an editor holding its empty
            // placeholder — the same gate as the desktop open path and
            // the entry info page. Covers card taps, search results,
            // favorites and on-this-day cards: they all funnel here.
            if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
            {
                BookUnlockRequested?.Invoke(new BookUnlockIntent(
                    BookUnlockIntentKind.OpenEntry, BookUnlockSource.DiaryTab, EntryId: entryId));
                return;
            }

            ClearBackfillBadge();
            ClearCreatedTracking();
            DiaryEditor.LoadEntry(entry);
            IsEditorOpen = true;
            _encryptionSession?.Touch();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.OpenEntryAsync", ex);
            StatusMessageRequested?.Invoke(Localizer.GetFormatString("Mobile.Editor.OpenFailed", ex.Message));
        }
    }

    // True from the moment Back starts closing the page until
    // the draft discard (if any) has landed and Closed fired.
    // The shell's back dispatch consumes presses while this is
    // set: the page is already gone visually, so a repeat
    // side-swipe in this window must not fall through to the
    // top-level decline that exits the app (2026-12-24 device:
    // swipes queued behind the discard, then one more swipe
    // left the app).
    public bool IsClosing { get; private set; }

    [RelayCommand]
    private async Task BackAsync()
    {
        if (IsClosing || !IsEditorOpen)
        {
            return;
        }

        IsClosing = true;
        try
        {
            var draftId = IsPristineCreatedEntry() ? _createdEntryId : null;

            // Close the page FIRST (2026-12-24 device: side-swipe
            // appeared dead for ~8 s). The old order awaited the
            // blank-draft discard — pending autosave + SQLite
            // delete, both able to queue behind a sync write
            // lock — with the editor still on screen, so every
            // swipe looked swallowed. The discard now runs after
            // the page is gone; Closed still fires only once it
            // lands, so the shell's list refresh / exit-sync
            // never sees the blank draft (no empty card flash,
            // no pending-sync count).
            IsTemplateSheetOpen = false;
            IsMetaSheetOpen = false;
            ClearBackfillBadge();
            ClearCreatedTracking();
            IsEditorOpen = false;

            if (draftId is { } id)
            {
                await DiscardDraftAsync(id);
            }
        }
        finally
        {
            IsClosing = false;
            Closed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Erases an untouched draft. Unload the editor first so a
    /// late autosave cannot resurrect the row, then discard;
    /// when the draft already synced meanwhile the repository
    /// refuses the traceless erase and the deletion goes through
    /// soft-delete + permanent-delete so it propagates.
    /// </summary>
    private async Task DiscardDraftAsync(Guid draftId)
    {
        try
        {
            await DiaryEditor.WaitForPendingSavesAsync();
            // The page closed before this ran: the user may
            // already have opened/created another entry. Only
            // unload when the editor still holds THIS draft —
            // never yank a fresh page out from under them.
            if (DiaryEditor.CurrentEntryId == draftId)
            {
                DiaryEditor.LoadEntry(null);
            }
            if (!await _diaryRepository.DiscardEntryAsync(draftId))
            {
                await _diaryRepository.DeleteAsync(draftId);
                await _diaryRepository.DeletePermanentlyAsync(draftId);
            }
        }
        catch (Exception ex)
        {
            // Worst case the empty draft stays, exactly like the
            // old flow — never block leaving the editor on it.
            CrashLog.WriteCrash("MobileEditorSessionViewModel.DiscardDraftAsync", ex);
        }
    }

    // ---- Creating entries ----
    // 写日记 / 「＋ 再记」 go STRAIGHT to the editor (2026-12-24
    // user: the template sheet first was a needless step). No
    // default template = blank page; a marked default seeds the
    // page directly. Templates are picked afterwards from the
    // in-editor 「选择模板」 capsule, which only shows while the
    // body is still untouched.

    /// <summary>写日记 quick action: straight into today's editor page.</summary>
    [RelayCommand]
    private async Task NewEntryAsync()
    {
        await CreateDirectEntryForDateAsync(DateOnly.FromDateTime(DateTime.Now));
    }

    /// <summary>Day-group 「＋ 再记」 capsule: straight into the editor for that date （补记）.</summary>
    [RelayCommand]
    private async Task AddEntryForDateAsync(MobileTimelineDayViewModel? day)
    {
        if (day is not null)
        {
            await CreateDirectEntryForDateAsync(day.Date);
        }
    }

    /// <summary>
    /// Direct create: seed the marked default template when one
    /// exists, blank otherwise — never a picker page, and never
    /// a wait. The tap opens the editor immediately
    /// (2026-12-24 device: ~2 s to the editor — the old flow
    /// awaited the default-template lookup, a SQLite read that
    /// queues behind sync write locks, up to its 2 s timeout).
    /// The default now comes from the library cache (preloaded,
    /// refreshed after mutations); on a cache miss the page
    /// opens blank and the lookup applies the default in place
    /// when it lands, only while the entry is still untouched.
    /// Also the unlock-intent replay entry for create intents.
    /// </summary>
    public async Task CreateDirectEntryForDateAsync(DateOnly date)
    {
        var stopwatch = Stopwatch.StartNew();
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            BookUnlockRequested?.Invoke(new BookUnlockIntent(
                BookUnlockIntentKind.CreateEntry, BookUnlockSource.DiaryTab,
                Date: date));
            return;
        }

        if (_templateLibrary is { } library
            && library.CachedDefault is { Loaded: true } cached)
        {
            // Warm cache: seed synchronously, refresh behind the
            // editor for the next tap (another device may have
            // moved the default meanwhile).
            await CreateEntryForDateAsync(date, cached.Default?.Content);
            CrashLog.Step(
                $"write-diary click->editor-visible={stopwatch.ElapsedMilliseconds}ms default-query=cache");
            _ = library.RefreshDefaultCacheAsync();
            return;
        }

        // Cold cache: start the lookup, open blank NOW, apply
        // when it lands if the user has not typed yet.
        var lookup = _templateLibrary?.GetDefaultAsync();
        await CreateEntryForDateAsync(date, templateContent: null);
        CrashLog.Step(
            $"write-diary click->editor-visible={stopwatch.ElapsedMilliseconds}ms default-query=async");
        if (lookup is not null && _createdEntryId is { } createdId)
        {
            _ = ApplyDefaultWhenReadyAsync(lookup, createdId, stopwatch);
        }
    }

    /// <summary>
    /// Cold-cache default lookup landing after the editor is
    /// already open: applies the default seed in place only
    /// while this exact entry is still pristine (no title, body
    /// still the blank seed, no meta touches, template sheet
    /// closed). Typing first wins — the default never overwrites
    /// user content. Time-boxed at 5 s: a lookup still queued
    /// behind a write lock after that is abandoned (the capsule
    /// can still apply a template by hand).
    /// </summary>
    private async Task ApplyDefaultWhenReadyAsync(
        Task<DiaryTemplate?> lookup, Guid createdId, Stopwatch stopwatch)
    {
        try
        {
            var template = await lookup.WaitAsync(TimeSpan.FromSeconds(5));
            var applied = template is not null
                && IsEditorOpen
                && !IsTemplateSheetOpen
                && _createdEntryId == createdId
                && DiaryEditor.CurrentEntryId == createdId
                && IsPristineCreatedEntry();
            if (applied)
            {
                _seededBody = DiaryEditor.ApplyTemplateContent(template!.Content);
                OnPropertyChanged(nameof(ShowTemplateEntry));
            }

            CrashLog.Step(
                $"write-diary default-query={stopwatch.ElapsedMilliseconds}ms applied={applied}");
        }
        catch (Exception ex)
        {
            CrashLog.Step(
                $"write-diary default-query={stopwatch.ElapsedMilliseconds}ms applied=false ({ex.GetType().Name})");
            if (ex is not TimeoutException)
            {
                CrashLog.WriteCrash(
                    "MobileEditorSessionViewModel.ApplyDefaultWhenReadyAsync", ex);
            }
        }
    }

    // ---- In-editor template sheet: opened from the 「选择模板」
    // capsule on a just-created, still-untouched entry. Picking
    // replaces the seed body in place; blank clears it. ----

    [RelayCommand]
    private async Task OpenTemplateSheetAsync()
    {
        if (!ShowTemplateEntry)
        {
            return;
        }

        // Show the sheet FIRST, load after (same lesson as the
        // old flow): the template load touches SQLite and can
        // wait on a write lock held by sync; the blank row needs
        // no templates, so the sheet is usable immediately and
        // the list fills in when the load lands.
        IsTemplateSheetOpen = true;
        if (_templateLibrary is null)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _templateLibrary.LoadAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.OpenTemplateSheetAsync", ex);
            StatusMessageRequested?.Invoke(
                Localizer.GetFormatString("Mobile.Editor.CreateFailed", ex.Message));
        }
    }

    [RelayCommand]
    private void PickTemplate(TemplateItemViewModel? item)
    {
        IsTemplateSheetOpen = false;
        if (item is not null && ShowTemplateEntry)
        {
            _seededBody = DiaryEditor.ApplyTemplateContent(item.Template.Content);
            OnPropertyChanged(nameof(ShowTemplateEntry));
        }
    }

    [RelayCommand]
    private void PickBlankTemplate()
    {
        IsTemplateSheetOpen = false;
        if (ShowTemplateEntry)
        {
            _seededBody = DiaryEditor.ApplyTemplateContent(null);
            OnPropertyChanged(nameof(ShowTemplateEntry));
        }
    }

    [RelayCommand]
    private void CloseTemplateSheet()
    {
        IsTemplateSheetOpen = false;
    }

    [RelayCommand]
    private async Task SetTemplateDefaultAsync(TemplateItemViewModel? item)
    {
        if (_templateLibrary is not null && item is not null)
        {
            if (item.IsDefault)
            {
                await _templateLibrary.ClearDefaultAsync();
            }
            else
            {
                await _templateLibrary.SetDefaultAsync(item);
            }
        }
    }

    [RelayCommand]
    private async Task DeleteTemplateAsync(TemplateItemViewModel? item)
    {
        if (_templateLibrary is not null && item is not null)
        {
            await _templateLibrary.DeleteAsync(item);
        }
    }

    /// <summary>
    /// "Save as template" from the editor page: capture the open
    /// entry's content under a generated name (the date), renameable
    /// later from the template sheet / desktop manager.
    /// </summary>
    [RelayCommand]
    private async Task SaveAsTemplateAsync()
    {
        if (_templateLibrary is null || !DiaryEditor.HasEntry)
        {
            return;
        }

        if (DiaryEditor.IsDecryptionFailed)
        {
            // Phase 3 B5: the open entry failed to decrypt, so the
            // editor holds the empty placeholder — saving it as a
            // template would persist an empty template. Refuse with
            // the same wording the editor status bar already uses.
            StatusMessageRequested?.Invoke(Localizer.GetString("Diary.Editor.DecryptionFailed"));
            return;
        }

        await _templateLibrary.SaveEntryAsTemplateAsync(
            Localizer.GetString("Templates.SaveAsHint") + " " + Localizer.GetFormatString("Format.DateTime", DateTime.Now),
            DiaryEditor.GetTemplateContent());
        StatusMessageRequested?.Invoke(Localizer.GetString("Templates.SavedStatus"));
    }

    /// <summary>
    /// Creates a fresh entry for an arbitrary date and opens it in the
    /// editor, optionally seeded with template content.
    /// CreateNewEntryAsync always creates for the list's CurrentDate,
    /// so pin CurrentDate to the target date first — the same pattern
    /// the FAB path uses for today.
    /// </summary>
    public async Task CreateEntryForDateAsync(
        DateOnly date, string? templateContent = null,
        EntryEditorMode editorMode = EntryEditorMode.Markdown,
        Guid? directoryId = null)
    {
        // C2 R1.2/R2.4: the create gate captures the full parameters
        // BEFORE any state changes — CurrentDate is not touched and
        // no template choice is discarded when login is cancelled.
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            BookUnlockRequested?.Invoke(new BookUnlockIntent(
                BookUnlockIntentKind.CreateEntry, BookUnlockSource.DiaryTab,
                Date: date, TemplateContent: templateContent, EditorMode: editorMode));
            return;
        }

        try
        {
            _diaryList.CurrentDate = date;
            var entry = await _diaryList.CreateNewEntryAsync(
                templateContent, editorMode, reloadList: false,
                directoryId: directoryId);
            if (entry is null)
            {
                return;
            }

            _createdAsBackfill =
                date != DateOnly.FromDateTime(DateTime.Now);
            _createdEntryId = entry.Id;
            _createdDate = date;
            _seededBody = entry.Content;
            DiaryEditor.LoadEntry(entry);
            RefreshBackfillBadge();
            IsEditorOpen = true;
            OnPropertyChanged(nameof(ShowTemplateEntry));
            // A just-created entry is for writing: focus the body
            // so the caret shows and the keyboard rises without
            // an extra tap (2026-12-24 device recording: blank
            // page, no caret, no keyboard). Opening an existing
            // entry does not focus — that is a reading landing.
            DiaryEditor.RequestEditorCommand(EditorCommands.Focus);
            _encryptionSession?.Touch();
            EntryCreated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.CreateEntryForDateAsync", ex);
            StatusMessageRequested?.Invoke(Localizer.GetFormatString("Mobile.Editor.CreateFailed", ex.Message));
        }
    }

    /// <summary>
    /// Lock cleanup (C2 R4): the editor page and its sheets close;
    /// the editor view-model empties its own plaintext on the same
    /// lock transition. A deferred lock never calls this — content
    /// stays visible with the deferral notice (R6.1).
    /// </summary>
    public void ClearForLock()
    {
        // An untouched draft open at lock time is discarded too —
        // locking must not strand an empty entry in the list the
        // user returns to after unlock. Fire-and-forget: the lock
        // path is synchronous and the discard only touches the
        // local store.
        if (IsPristineCreatedEntry() && _createdEntryId is { } draftId)
        {
            _ = DiscardDraftAsync(draftId);
        }

        ClearBackfillBadge();
        ClearCreatedTracking();
        IsEditorOpen = false;
        IsTemplateSheetOpen = false;
        IsMetaSheetOpen = false;
        MetaSheetOptions.Clear();
    }

    // ---- Editor meta sheets ----

    [RelayCommand]
    private void OpenCategorySheet()
    {
        _activeMetaSheet = "category";
        MetaSheetTitle = Localizer.GetString("Mobile.Editor.ChooseCategory");
        MetaSheetOptions.Clear();
        foreach (var choice in DiaryEditor.CategoryChoices)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                choice.IsUncategorized ? Localizer.GetString("Search.Uncategorized") : choice.Name,
                Equals(choice, DiaryEditor.SelectedCategoryChoice),
                choice));
        }

        IsMetaSheetOpen = true;
    }

    [RelayCommand]
    private void OpenMoodSheet()
    {
        _activeMetaSheet = "mood";
        MetaSheetTitle = Localizer.GetString("Mobile.Editor.ChooseMood");
        MetaSheetOptions.Clear();
        foreach (var option in DiaryEditor.MoodOptions)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                option.Value is null ? Localizer.GetString("Mobile.Editor.Unset") : option.Display,
                Equals(option, DiaryEditor.SelectedMoodOption),
                option));
        }

        IsMetaSheetOpen = true;
    }

    [RelayCommand]
    private void OpenWeatherSheet()
    {
        _activeMetaSheet = "weather";
        MetaSheetTitle = Localizer.GetString("Mobile.Editor.ChooseWeather");
        MetaSheetOptions.Clear();
        foreach (var option in DiaryEditor.WeatherOptions)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                option.Value is null ? Localizer.GetString("Mobile.Editor.Unset") : option.Display,
                Equals(option, DiaryEditor.SelectedWeatherOption),
                option));
        }

        IsMetaSheetOpen = true;
    }

    /// <summary>
    /// Applies the tapped sheet row to the editor view-model. Setting the
    /// Selected*/Is* properties writes onto the open entry and marks it
    /// dirty, so persistence flows through the existing save / auto-save
    /// path exactly like the desktop meta bar.
    /// </summary>
    [RelayCommand]
    private void SelectMetaOption(MetaSheetOptionViewModel? option)
    {
        if (option is null)
        {
            return;
        }

        switch (_activeMetaSheet)
        {
            case "category":
                DiaryEditor.SelectedCategoryChoice = option.Value as CategoryChoice;
                break;
            case "mood":
                DiaryEditor.SelectedMoodOption = option.Value as EntryMetaOption;
                break;
            case "weather":
                DiaryEditor.SelectedWeatherOption = option.Value as EntryMetaOption;
                break;
        }

        IsMetaSheetOpen = false;
    }

    [RelayCommand]
    private void CloseMetaSheet()
    {
        IsMetaSheetOpen = false;
    }

    [RelayCommand]
    private void TogglePin()
    {
        DiaryEditor.IsPinned = !DiaryEditor.IsPinned;
    }

    [RelayCommand]
    private void ToggleFavorite()
    {
        DiaryEditor.IsFavorite = !DiaryEditor.IsFavorite;
    }

    // ---- Editor insert bar (mobile, sits above the keyboard) ----
    // Mirrors eDiary's Android editor: quick inserts while typing:
    // image (picker + attachment pipeline), attachment and photo
    // (Phase 2 package C: generic-file cards and the native
    // TakePicture channel), divider and code block (JS exec
    // commands), and date / time (plain text at the caret). Tables
    // (phase 1) join them: insert table always, row/column/delete
    // only while the caret is inside a table (DiaryEditor
    // .IsCaretInTable drives the buttons' visibility).

    /// <summary>
    /// Whether the photo entry shows in the insert bar. Live query of
    /// the platform capture service: no camera channel (desktop /
    /// unsupported head) keeps the entry hidden.
    /// </summary>
    public bool CanCapturePhoto => _cameraCaptureService?.CanCapture ?? false;

    [RelayCommand]
    private async Task InsertImageAsync()
    {
        if (!DiaryEditor.HasEntry)
        {
            return;
        }

        try
        {
            // Byte-based pick: on Android the system picker returns a
            // content:// URI, so the old path-based flow (PickFilesAsync +
            // File.ReadAllBytes) threw on a path that does not exist and the
            // failure only surfaced as a StatusMessage the editor page never
            // shows — a silent no-op. Reading through IStorageFile instead
            // works on every platform.
            var picked = await _filePickerService.PickFileContentAsync(
                new FilePickerRequest(Localizer.GetString("Dialog.InsertImage"), ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp"]));
            if (picked is null)
            {
                // Picker cancelled: stay silent.
                return;
            }

            var result = await DiaryEditor.InsertImageFromFileAsync(picked.Bytes, picked.FileName);
            if (result is null)
            {
                CrashLog.Step($"Mobile insert image: no result for '{picked.FileName}' ({picked.Bytes.Length} bytes)");
                StatusMessageRequested?.Invoke(Localizer.GetString("Shell.Status.InsertFailed"));
            }
            else
            {
                StatusMessageRequested?.Invoke(Localizer.GetString("Shell.Status.ImageInserted"));
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.InsertImageAsync", ex);
            StatusMessageRequested?.Invoke(Localizer.GetFormatString("Shell.Status.InsertFailedDetail", ex.Message));
        }
    }

    [RelayCommand]
    private async Task InsertAttachmentAsync()
    {
        if (!DiaryEditor.HasEntry)
        {
            return;
        }

        try
        {
            // Same byte-based pick as images (Android content:// URIs
            // have no readable path); any file type is allowed.
            var picked = await _filePickerService.PickFileContentAsync(
                new FilePickerRequest(Localizer.GetString("Dialog.InsertAttachment"), ["*.*"], Localizer.GetString("Dialog.FileTypeAllFiles")));
            if (picked is null)
            {
                // Picker cancelled: stay silent.
                return;
            }

            var result = await DiaryEditor.InsertAttachmentFromFileAsync(picked.Bytes, picked.FileName);
            StatusMessageRequested?.Invoke(result is null
                ? Localizer.GetString("Shell.Status.InsertFailed")
                : Localizer.GetString("Shell.Status.AttachmentInserted"));
        }
        catch (Shiguang.Core.Attachments.AttachmentTooLargeException)
        {
            StatusMessageRequested?.Invoke(Localizer.GetString("Shell.Status.AttachmentTooLarge"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.InsertAttachmentAsync", ex);
            StatusMessageRequested?.Invoke(Localizer.GetFormatString("Shell.Status.InsertFailedDetail", ex.Message));
        }
    }

    [RelayCommand]
    private async Task InsertPhotoAsync()
    {
        if (!DiaryEditor.HasEntry || _cameraCaptureService is null)
        {
            return;
        }

        try
        {
            var photo = await _cameraCaptureService.CapturePhotoAsync();
            if (photo is null)
            {
                // Cancelled in the camera app: stay silent, exactly
                // like a cancelled picker.
                return;
            }

            // The captured bytes join the exact image pipeline the
            // picker feeds (attachment store, body insert, save
            // normalization) — only the source of the bytes differs.
            var result = await DiaryEditor.InsertImageFromFileAsync(photo.Bytes, photo.FileName);
            StatusMessageRequested?.Invoke(result is null
                ? Localizer.GetString("Shell.Status.InsertFailed")
                : Localizer.GetString("Shell.Status.ImageInserted"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileEditorSessionViewModel.InsertPhotoAsync", ex);
            StatusMessageRequested?.Invoke(Localizer.GetFormatString("Shell.Status.InsertFailedDetail", ex.Message));
        }
    }

    [RelayCommand]
    private void Format(string? command)
    {
        if (!string.IsNullOrEmpty(command)) DiaryEditor.RequestEditorCommand(command);
    }

    [RelayCommand]
    private void InsertDivider()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.Divider);
    }

    [RelayCommand]
    private void InsertCodeBlock()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.Code);
    }

    // ---- Tables (phase 1): one command per operation, routed to
    // the active surface through the editor-command channel. The
    // row/column/delete commands no-op outside a table; the insert
    // bar hides their buttons there (DiaryEditor.IsCaretInTable).
    [RelayCommand]
    private void InsertTable()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.TableInsert);
    }

    [RelayCommand]
    private void InsertTableRowAbove()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.TableRowAbove);
    }

    [RelayCommand]
    private void InsertTableRowBelow()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.TableRowBelow);
    }

    [RelayCommand]
    private void InsertTableColumnLeft()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.TableColumnLeft);
    }

    [RelayCommand]
    private void InsertTableColumnRight()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.TableColumnRight);
    }

    [RelayCommand]
    private void DeleteTableRow()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.TableRowDelete);
    }

    [RelayCommand]
    private void DeleteTableColumn()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.TableColumnDelete);
    }

    [RelayCommand]
    private void DeleteTable()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.TableDelete);
    }

    [RelayCommand]
    private void InsertDate()
    {
        DiaryEditor.RequestTextInsert(Localizer.GetFormatString("Format.Date", DateTime.Now));
    }

    [RelayCommand]
    private void InsertTime()
    {
        DiaryEditor.RequestTextInsert(DateTime.Now.ToString("t", Localizer.CurrentLanguage.GetCultureInfo()));
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(CategoryChipText));
        OnPropertyChanged(nameof(MoodChipText));
        OnPropertyChanged(nameof(WeatherChipText));
        if (IsMetaSheetOpen)
        {
            switch (_activeMetaSheet)
            {
                case "category":
                    OpenCategorySheet();
                    break;
                case "mood":
                    OpenMoodSheet();
                    break;
                case "weather":
                    OpenWeatherSheet();
                    break;
            }
        }

        base.OnLanguageChanged();
    }
}
