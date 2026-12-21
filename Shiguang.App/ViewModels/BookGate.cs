using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>What a locked book surface wanted to do (C2 review R1/R2).</summary>
public enum BookUnlockIntentKind
{
    /// <summary>Enter / stay on a book tab (diary / favorites / search); the desired tab rides along.</summary>
    ShowBookTab,

    /// <summary>Open one entry in the editor.</summary>
    OpenEntry,

    /// <summary>Open one entry in reading mode (from the entry info page).</summary>
    ReadEntry,

    /// <summary>Open one entry's info page.</summary>
    OpenEntryInfo,

    /// <summary>Create an entry; date / template content / editor mode are captured before the gate.</summary>
    CreateEntry,

    /// <summary>Notification deep link to the diary tab's review segment.</summary>
    DeepLinkReview,

    /// <summary>Open the recycle bin (a book surface inside the profile tab).</summary>
    OpenRecycleBin,

    /// <summary>Open accounting (快记先解锁: locked state shows zero amounts).</summary>
    OpenAccounting,

    /// <summary>Open the accounting quick-entry sheet after unlock.</summary>
    OpenAccountingQuick,

    /// <summary>Open the P0 local year/month report after unlock (locked = zero amounts, no diary facts).</summary>
    OpenReport,

    /// <summary>Open AI Q&A + organize after unlock (locked = unavailable, memory cleared).</summary>
    OpenAiChat,

    /// <summary>Return to diary-book management after unlock (never auto-runs a management action).</summary>
    ReturnToBookManagement,

    /// <summary>Change-password was requested while locked: return to management only, never auto-execute.</summary>
    ChangePassword,

    /// <summary>Close-encryption was requested while locked: return to management only, never auto-execute.</summary>
    CloseEncryption,

    /// <summary>Copy one entry's content: external side effect, re-confirm after unlock.</summary>
    CopyEntry,

    /// <summary>Share one entry: external side effect, re-confirm after unlock.</summary>
    ShareEntry,

    /// <summary>Export one entry: external side effect, re-confirm after unlock.</summary>
    ExportEntry,

    /// <summary>Whole-book backup export: external side effect, re-confirm after unlock.</summary>
    WholeBookBackup,
}

/// <summary>Where an unlock intent came from / returns to (C2 review R1).</summary>
public enum BookUnlockSource
{
    DiaryTab,
    FavoritesTab,
    SearchTab,
    ProfileTab,
    EntryInfo,
    DesktopShell,
    Notification,
}

/// <summary>
/// One typed unlock intent (C2 review R1/R2): immutable, value-only
/// parameters (ids, dates, template content, editor mode, target
/// tab) — never a view-model, a card object, a mutable collection or
/// a closure. Feature view-models only submit intents; the shell is
/// the single owner of presentation and of the pending slot.
/// <see cref="Generation"/> is stamped by the gate when the intent is
/// accepted into a login round (submitters pass 0).
/// </summary>
public sealed record BookUnlockIntent(
    BookUnlockIntentKind Kind,
    BookUnlockSource Source,
    Guid? EntryId = null,
    DateOnly? Date = null,
    string? TemplateContent = null,
    EntryEditorMode EditorMode = EntryEditorMode.Markdown,
    bool NeedsTemplateChoice = false,
    int? TargetTab = null,
    long Generation = 0)
{
    /// <summary>
    /// Replay classification (R2.2): navigation / creation intents
    /// replay automatically after unlock; external side effects
    /// (copy / share / export) only return to their source context
    /// for a fresh user confirmation; change-password and
    /// close-encryption only ever return to the management page.
    /// </summary>
    public bool IsReplayable => Kind is
        BookUnlockIntentKind.ShowBookTab
        or BookUnlockIntentKind.OpenEntry
        or BookUnlockIntentKind.ReadEntry
        or BookUnlockIntentKind.OpenEntryInfo
        or BookUnlockIntentKind.CreateEntry
        or BookUnlockIntentKind.DeepLinkReview
        or BookUnlockIntentKind.OpenRecycleBin
        or BookUnlockIntentKind.OpenAccounting
        or BookUnlockIntentKind.OpenAccountingQuick
        or BookUnlockIntentKind.OpenReport
        or BookUnlockIntentKind.OpenAiChat
        or BookUnlockIntentKind.ReturnToBookManagement;

    public bool IsExternalSideEffect => Kind is
        BookUnlockIntentKind.CopyEntry
        or BookUnlockIntentKind.ShareEntry
        or BookUnlockIntentKind.ExportEntry
        or BookUnlockIntentKind.WholeBookBackup;

    public bool IsManagementOnly => Kind is
        BookUnlockIntentKind.ChangePassword
        or BookUnlockIntentKind.CloseEncryption;
}

/// <summary>The shell book-gate state machine (C2 review R3.2).</summary>
public enum BookGateState
{
    /// <summary>PIN / session initialization has not finished: book content stays blank/loading (fail-closed).</summary>
    Unknown,

    /// <summary>No diary password set: book surfaces are open.</summary>
    NoEncryption,

    /// <summary>Encryption set and locked: book surfaces show the whole-book login page.</summary>
    Locked,

    /// <summary>Lock drain in flight (session still unlocked, saves refused): no submittable login page yet.</summary>
    Locking,

    /// <summary>Lock deferred for unsaved content (still unlocked): content stays, no login page.</summary>
    Deferred,

    /// <summary>Unlocked for this foreground session.</summary>
    Unlocked,
}

/// <summary>
/// The shell-owned book gate (C2 review R1–R3, R6): one pending
/// slot, one presentation round at a time, latest-wins replacement
/// before password submission, frozen while a submission is in
/// flight, consume-before-execute. It also owns the single
/// subscription to
/// <see cref="IDiaryLockCoordinator.PendingLockRetryRequested"/> so
/// a deferred lock retries the moment the save lands or the editor
/// closes instead of waiting for a polling timer. Exactly one shell
/// (mobile or desktop) exists per process, so exactly one gate —
/// and one retry subscription — exists too.
/// </summary>
public sealed class BookGateCoordinator
{
    private readonly IDiaryEncryptionSession? _session;
    private readonly IDiaryLockCoordinator? _lockCoordinator;
    private bool _initialized;
    private bool _presenting;
    private bool _submitting;
    private long _generation;

    // Remembered unlock (plan §2.3, review M4): while the single
    // cold-start attempt is pending or in flight the gate reads
    // Unknown — blank/loading, never the login page, never content.
    // Pending starts true exactly when custody is supported; the
    // shell runs the attempt after PIN initialization (and after
    // the PIN actually passes, when one is set).
    private bool _coldRememberedAttemptPending;
    private bool _coldRememberedAttemptInFlight;

    public BookGateCoordinator(
        IDiaryEncryptionSession? session,
        IDiaryLockCoordinator? lockCoordinator)
    {
        _session = session;
        _lockCoordinator = lockCoordinator;
        _coldRememberedAttemptPending = session?.IsRememberedUnlockSupported == true;
        if (_lockCoordinator is not null && _session is not null)
        {
            // R6.2: the ONE retry subscription. The coordinator's
            // RequestLockAsync is single-flight, so this joins (never
            // races) manual lock / idle timer / foreground return.
            _lockCoordinator.PendingLockRetryRequested += (_, _) =>
            {
                if (_session.IsUnlocked)
                {
                    // M3: the deferred retry carries the original
                    // lock reason (Manual wins any merge).
                    _ = _lockCoordinator.RequestLockAsync(
                        _session, _lockCoordinator.DeferredLockReason);
                }
            };
        }
    }

    /// <summary>Raised when a login round starts; the shell presents the login page (once per round).</summary>
    public event Action? PresentationRequested;

    /// <summary>Raised when the pending intent or presentation changes; shells re-project visibility.</summary>
    public event Action? Changed;

    /// <summary>True until the one cold-start remembered attempt has run (custody platforms only).</summary>
    public bool IsColdRememberedAttemptPending => _coldRememberedAttemptPending;

    public BookGateState State
    {
        get
        {
            if (!_initialized || _coldRememberedAttemptPending || _coldRememberedAttemptInFlight)
            {
                return BookGateState.Unknown;
            }

            if (_session is null || !_session.HasEncryption)
            {
                return BookGateState.NoEncryption;
            }

            if (!_session.IsUnlocked)
            {
                return BookGateState.Locked;
            }

            if (_lockCoordinator?.IsLocking == true)
            {
                return BookGateState.Locking;
            }

            if (_lockCoordinator?.IsLockDeferred == true)
            {
                return BookGateState.Deferred;
            }

            return BookGateState.Unlocked;
        }
    }

    /// <summary>True while a login round is being presented (the shell shows the login page).</summary>
    public bool IsPresenting => _presenting;

    /// <summary>The single pending intent, or null. Read-only projection; shells consume it via <see cref="ConsumePending"/>.</summary>
    public BookUnlockIntent? Pending { get; private set; }

    /// <summary>True while a password submission is in flight (the pending intent is frozen).</summary>
    public bool IsSubmitting => _submitting;

    /// <summary>
    /// Marks PIN + session initialization complete (R3.3 fail-closed:
    /// before this the state is <see cref="BookGateState.Unknown"/>
    /// and no book content may render).
    /// </summary>
    public void MarkInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        Changed?.Invoke();
    }

    /// <summary>
    /// Runs the single cold-start remembered-unlock attempt (plan
    /// §2.3 fixed order: initialization blank → PIN → this attempt →
    /// success straight in / failure to the login page → pending).
    /// The gate stays <see cref="BookGateState.Unknown"/> for the
    /// whole attempt, so neither content nor the login page flashes.
    /// The session enforces at-most-once per process; this wrapper
    /// additionally consumes the pending flag so repeat shell calls
    /// are inert.
    /// </summary>
    public async Task<DiaryRememberedUnlockResult> TryColdStartRememberedUnlockAsync()
    {
        if (_session is null || !_coldRememberedAttemptPending)
        {
            return DiaryRememberedUnlockResult.AlreadyAttempted;
        }

        _coldRememberedAttemptInFlight = true;
        Changed?.Invoke();
        try
        {
            return await _session.TryColdStartRememberedUnlockAsync();
        }
        finally
        {
            _coldRememberedAttemptPending = false;
            _coldRememberedAttemptInFlight = false;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Accepts an intent into the current login round (starting one
    /// when none is presenting). Repeat requests merge: the login
    /// page is presented once and a later intent only replaces the
    /// pending slot (latest-wins) — it never re-presents, never
    /// resets the typed password or the throttle countdown. While a
    /// password submission is in flight the intent is frozen and
    /// replacements are refused. Returns false when refused.
    /// </summary>
    public bool Submit(BookUnlockIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (_submitting)
        {
            return false;
        }

        if (!_presenting)
        {
            _presenting = true;
            _generation++;
            Pending = intent with { Generation = _generation };
            PresentationRequested?.Invoke();
        }
        else
        {
            Pending = intent with { Generation = _generation };
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Updates only the desired book tab of a presenting round
    /// (R5.2: switching between book tabs while the login page is up
    /// retargets the destination; it does not replace a more
    /// specific pending intent).
    /// </summary>
    public void UpdateDesiredTab(int tab)
    {
        if (_presenting && Pending is { Kind: BookUnlockIntentKind.ShowBookTab } pending)
        {
            Pending = pending with { TargetTab = tab };
            Changed?.Invoke();
        }
    }

    /// <summary>Freezes the pending intent for a password submission. False when already submitting.</summary>
    public bool BeginSubmit()
    {
        if (_submitting)
        {
            return false;
        }

        _submitting = true;
        return true;
    }

    public void EndSubmit()
    {
        _submitting = false;
    }

    /// <summary>
    /// Consume-before-execute (R2.1): takes the pending intent out
    /// and ends the round before the shell executes it, so it runs
    /// exactly once and re-entrant gate requests during execution
    /// start a fresh round instead of re-firing this one.
    /// </summary>
    public BookUnlockIntent? ConsumePending()
    {
        var pending = Pending;
        Pending = null;
        _presenting = false;
        Changed?.Invoke();
        return pending;
    }

    /// <summary>
    /// Cancels the round: user back, switching to the profile tab,
    /// manual navigation away, backgrounding, the session locking,
    /// or encryption being closed (R2.3). A deep-link intent is
    /// cancelled by the same explicit acts — it never crosses one.
    /// </summary>
    public void Cancel()
    {
        if (!_presenting && Pending is null)
        {
            return;
        }

        Pending = null;
        _presenting = false;
        Changed?.Invoke();
    }
}
