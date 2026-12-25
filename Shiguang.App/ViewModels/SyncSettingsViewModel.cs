using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.App.Services;
using Shiguang.Core;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;

namespace Shiguang.App.ViewModels;

/// <summary>One disclosure line rendered from <see cref="SyncDisclosure"/>.</summary>
public sealed record SyncDisclosureLine(string Text);

/// <summary>One suspected-deleted row on the expired-device page (visual spec 12).</summary>
public sealed partial class SyncExpiredItemViewModel : ObservableObject
{
    public required string ObjectType { get; init; }
    public required string ObjectId { get; init; }
    public required string Title { get; init; }
    public string? Detail { get; init; }

    /// <summary>Checked = 移入回收站 (safe default); unchecked = 重新上传.</summary>
    [ObservableProperty]
    private bool _toRecycleBin = true;
}

/// <summary>
/// One server-side device identity row. Read-only diagnostics:
/// old identities are tidied by background housekeeping, never
/// by a button here (user ruling 2026-12-22).
/// </summary>
public sealed partial class SyncDeviceItemViewModel : ObservableObject
{
    public required SyncDeviceInfo Info { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
}

/// <summary>
/// Backing view-model for the WebDAV sync settings page and
/// join wizard (plan §五 B3, visual spec by 沈清和）: configure
/// + probe → disclosure gate → join four-way → status, plus
/// expired-device confirmation and password alignment.
/// Simultaneous edits resolve by publish order (the device
/// that syncs later wins, the other version is overwritten),
/// disclosed on the status page — there is no adjudication
/// UI. All copy is localized; the disclosure
/// lines render from <see cref="SyncDisclosure"/> so the page
/// and the DTO field对账 share one catalogue.
/// </summary>
public sealed partial class SyncSettingsViewModel : LocalizedViewModelBase
{
    private readonly SyncCoordinator _coordinator;
    private readonly IDiaryEncryptionSession _session;
    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiaryTagRepository _tagRepository;
    private readonly IExportFileService _exportFileService;
    private readonly UnifiedSyncCoordinator? _unified;
    private bool _disclosureConfirmedInWizard;
    private SyncJoinAssessment? _assessment;
    private SyncStatus? _status;
    private bool _exportedForClearJoin;

    // True while StatusMessage is a previous round's
    // completion line; it must yield to any newer pending /
    // backoff / syncing state instead of contradicting it.
    private bool _statusMessageIsCompletion;

    // Disclosure lines are cached: the getters used to rebuild
    // ~35 long-text rows on every binding re-evaluation, and a
    // full-property refresh re-evaluated them all — with sync
    // state events arriving in a burst during first-run join
    // that rebuilt the whole disclosure page per event and
    // ANR'd the phone before the user even tapped continue
    // (2026-12-24 device repro, resume-join disclosure page).
    // Rebuilt only on language change.
    private IReadOnlyList<SyncDisclosureLine>? _ciphertextLines;
    private IReadOnlyList<SyncDisclosureLine>? _plaintextLines;
    private IReadOnlyList<SyncDisclosureLine>? _riskLines;
    private IReadOnlyList<SyncDisclosureLine>? _accountingLines;
    private IReadOnlyList<SyncDisclosureLine>? _thirdLineLines;

    // Status-refresh coalescing (same incident): coordinator
    // StateChanged can fire in bursts (engine gate/session
    // forwards); each used to launch its own RefreshStatusAsync
    // ending in OnPropertyChanged(string.Empty). Now explicit
    // refreshes single-flight with at most one queued rerun,
    // and event-driven refreshes are deferred while the
    // disclosure page is up or an operation is busy (status
    // is not visible then anyway), running once on exit.
    private Task? _refreshInFlight;
    private bool _refreshAgain;
    private bool _statusRefreshDeferred;
    private System.Threading.Timer? _eventRefreshTimer;

    /// <summary>Actual status fetches executed (diagnostics/tests).</summary>
    public int StatusRefreshExecutionCount { get; private set; }

    // UI heartbeat diagnostics for the join flow: a background
    // timer posts a tick to the UI thread every 250 ms while
    // the disclosure page is up or an operation is busy; if a
    // tick stays pending over 1 s the stall is logged from the
    // background thread, so the log shows it even if the UI
    // never recovers.
    private System.Threading.Timer? _heartbeatTimer;
    private long _heartbeatPendingSinceTicks;
    private int _heartbeatStallLogged;

    [ObservableProperty]
    private SyncPage _page = SyncPage.Status;

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>Stage line shown with the progress bar while busy.</summary>
    [ObservableProperty]
    private string _busyStageText = string.Empty;

    /// <summary>Detail line under the stage (e.g. remote entry count).</summary>
    [ObservableProperty]
    private string _busyDetailText = string.Empty;

    public bool HasBusyDetail => BusyDetailText.Length > 0;

    partial void OnBusyDetailTextChanged(string value) =>
        OnPropertyChanged(nameof(HasBusyDetail));

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    // Configure form
    [ObservableProperty]
    private string _serverUrl = string.Empty;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _appPassword = string.Empty;

    [ObservableProperty]
    private bool _showAppPassword;

    [ObservableProperty]
    private bool _httpAcknowledged;

    [ObservableProperty]
    private string _selectedProvider = "custom";

    // Disclosure
    [ObservableProperty]
    private bool _disclosureAcknowledged;

    // Join / align passwords
    [ObservableProperty]
    private string _libraryPassword = string.Empty;

    [ObservableProperty]
    private bool _showLibraryPassword;

    [ObservableProperty]
    private int _differentKeyChoice;

    [ObservableProperty]
    private string _wipePhrase = string.Empty;

    // Status confirmations
    [ObservableProperty]
    private bool _confirmingDisable;

    [ObservableProperty]
    private bool _confirmingForget;

    public event Action<string>? ToastRequested;

    /// <summary>
    /// Raised once a join has bound this device to the library
    /// (diary key adopted, first round attempted). The first-run
    /// wizard hosts this view-model and closes into the main
    /// shell on this signal; the settings page ignores it.
    /// A first round that merely deferred (backoff/rate limit)
    /// still counts: the book exists locally and sync retries
    /// on its own — stranding the user on the join page would
    /// re-route them into a same-key merge instead.
    /// </summary>
    public event EventHandler? JoinCompleted;

    public ObservableCollection<SyncExpiredItemViewModel> ExpiredItems { get; } = [];

    public ObservableCollection<SyncDeviceItemViewModel> SyncDevices { get; } = [];

    [ObservableProperty]
    private bool _syncDevicesLoaded;

    public bool HasSyncDevices => SyncDevices.Count > 0;

    /// <summary>Book exists but is locked. No-book first run is NOT locked — see HasNoBook.</summary>
    public bool IsLocked => _session.HasEncryption && !_session.IsUnlocked;

    /// <summary>First run: no diary book / no password set yet — join needs a book first.</summary>
    public bool HasNoBook => !_session.HasEncryption;

    /// <summary>Configured and bound to a sync library (join completed).</summary>
    public bool IsJoined => _status?.LibraryId is not null;

    /// <summary>Configured but join never completed (e.g. wizard interrupted by no-book).</summary>
    public bool ShowResumeJoin => IsConfigured && !IsJoined && !IsLocked;

    public bool IsUnsupported => !_coordinator.IsCustodySupported;

    public bool IsStatusPage => Page == SyncPage.Status;
    public bool IsConfigurePage => Page == SyncPage.Configure;
    public bool IsDisclosurePage => Page == SyncPage.Disclosure;
    public bool IsJoinInitializePage => Page == SyncPage.JoinInitialize;
    public bool IsJoinEmptyPage => Page == SyncPage.JoinEmpty;
    public bool IsJoinMergePage => Page == SyncPage.JoinMerge;
    public bool IsJoinDifferentPage => Page == SyncPage.JoinDifferent;
    public bool IsWipeConfirmPage => Page == SyncPage.WipeConfirm;
    public bool IsExpiredPage => Page == SyncPage.Expired;
    public bool IsAlignPasswordPage => Page == SyncPage.AlignPassword;
    public bool HasError => ErrorMessage.Length > 0;

    /// <summary>
    /// The outcome line under the status card. A completion
    /// line from an earlier round is suppressed while items
    /// are pending, a backoff is running, or a round is in
    /// flight — headline, detail and outcome all follow the
    /// one <see cref="SyncStatusProjection"/> priority
    /// (syncing &gt; pending &gt; backoff &gt; synced), so
    /// 「等待继续 / 待同步 2 项 / 同步完成」can no longer
    /// appear together (2026-12-19 user screenshot). Error
    /// outcomes still show.
    /// </summary>
    public bool HasStatusMessage => StatusMessage.Length > 0
        && (!_statusMessageIsCompletion
            || StatusProjection.AllowsCompletionMessage);

    // ---- status projection ----

    public bool IsConfigured => _coordinator.IsConfigured;

    /// <summary>The single master switch (all three lines) when unified sync is wired.</summary>
    public bool IsEnabled => _unified?.MasterEnabled ?? _coordinator.IsEnabled;

    public bool DisclosurePending => _unified?.DisclosurePending == true;

    public bool UnifiedDisclosureAcknowledged =>
        _unified?.DisclosureAcknowledged == true || _disclosureConfirmedInWizard;

    /// <summary>
    /// 「启用」only while joined-but-disabled: enabling an
    /// unjoined configuration stranded first-run users on a
    /// dead 「已同步/已上锁」 status page.
    /// </summary>
    public bool ShowEnableButton => IsConfigured && IsJoined && !IsEnabled;

    /// <summary>Three-line summary shown on the status page (one switch, three lines).</summary>
    public string UnifiedSummaryText => Localizer.GetString(
        IsEnabled ? "Sync.Unified.SummaryOn" : "Sync.Unified.SummaryOff");
    public bool IsSyncing => _coordinator.IsSyncing;
    public string? ServerUrlText => _coordinator.ServerUrl;
    public string? UsernameText => _coordinator.Username;

    public string HeadlineText
    {
        get
        {
            if (!IsConfigured)
            {
                return Localizer.GetString("Sync.Status.NotConfigured");
            }

            if (!IsJoined)
            {
                return Localizer.GetString("Sync.Status.NotJoined");
            }

            if (!IsEnabled)
            {
                return Localizer.GetString("Sync.Status.Disabled");
            }

            return StatusProjection.Kind switch
            {
                SyncStatusKind.Syncing =>
                    Localizer.GetString("Sync.Status.Syncing"),
                SyncStatusKind.Pending =>
                    Localizer.GetString("Sync.Status.PendingHeadline"),
                SyncStatusKind.Backoff =>
                    Localizer.GetString("Sync.Status.BackoffHeadline"),
                _ when IsPartial => PartialHeadlineText,
                _ => Localizer.GetString("Sync.Status.Synced"),
            };
        }
    }

    /// <summary>
    /// The single status conclusion (see
    /// <see cref="SyncStatusProjection"/>): the deferred
    /// result's eligible time estimates the auto-sync wait;
    /// a persisted backoff outranks that estimate.
    /// </summary>
    public SyncStatusProjection StatusProjection =>
        SyncStatusProjection.Resolve(
            IsSyncing,
            _status?.PendingCount ?? 0,
            _status?.BackoffUntil,
            _coordinator.LastResult?.NextEligibleAt,
            DateTimeOffset.UtcNow);

    /// <summary>
    /// Detail line under the headline, same priority: pending
    /// items always say when they will auto-sync (or that a
    /// backoff binds manual sync too) and never sit next to a
    /// stale 「同步完成」.
    /// </summary>
    public string PendingText
    {
        get
        {
            var projection = StatusProjection;
            return projection.Kind switch
            {
                SyncStatusKind.Syncing when projection.PendingCount > 0 =>
                    Localizer.GetFormatString(
                        "Sync.Status.SyncingPending", projection.PendingCount),
                SyncStatusKind.Syncing =>
                    Localizer.GetString("Sync.Status.Syncing"),
                SyncStatusKind.Pending when projection.BackoffMinutes is { } minutes =>
                    Localizer.GetFormatString(
                        "Sync.Status.PendingBackoff",
                        projection.PendingCount, minutes),
                SyncStatusKind.Pending when projection.SecondsUntilAutoSync is { } seconds =>
                    Localizer.GetFormatString(
                        "Sync.Status.PendingAutoInSeconds",
                        projection.PendingCount, seconds),
                SyncStatusKind.Pending =>
                    Localizer.GetFormatString(
                        "Sync.Status.PendingAutoSoon", projection.PendingCount),
                SyncStatusKind.Backoff =>
                    Localizer.GetFormatString(
                        "Sync.Backoff.Banner", projection.BackoffMinutes ?? 1),
                _ => Localizer.GetFormatString(
                    "Sync.Status.Pending", projection.PendingCount),
            };
        }
    }

    public string LastSyncText => _status?.LastSyncAt is { } last
        ? Localizer.GetFormatString(
            "Sync.Status.LastSync", last.LocalDateTime.ToString("yyyy-MM-dd HH:mm"))
        : Localizer.GetString("Sync.Status.NeverSynced");

    public string UploadedText => Localizer.GetFormatString(
        "Sync.Status.UploadedThisMonth", FormatBytes(_status?.UploadedBytesThisMonth ?? 0));

    public bool InBackoff => _status?.BackoffUntil is { } until
        && until > DateTimeOffset.UtcNow;

    public string BackoffText => _status?.BackoffUntil is { } until
        ? Localizer.GetFormatString("Sync.Backoff.Banner",
            Math.Max(1, (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalMinutes)))
        : string.Empty;

    public bool WaitingForBudget => _status?.WaitingForBudget == true;

    /// <summary>「本机已用 X/500」plus recovery time while exhausted.</summary>
    public string BudgetText
    {
        get
        {
            var used = _status?.RequestsInWindow ?? 0;
            var budget = _status?.RequestBudget ?? 500;
            return _status?.BudgetRecoveryAt is { } recovery
                ? Localizer.GetFormatString(
                    "Sync.Budget.UsedRecovering", used, budget,
                    recovery.ToLocalTime().ToString("HH:mm"))
                : Localizer.GetFormatString(
                    "Sync.Budget.Used", used, budget);
        }
    }

    /// <summary>Per-round metrics for the last completed sync round, distinct from the 30-min rolling window.</summary>
    public bool HasLastRoundMetrics => _coordinator.LastRoundMetrics is not null;

    public int LastRoundRequests => _coordinator.LastRoundMetrics?.TotalRequests ?? 0;

    public long LastRoundDurationMs => _coordinator.LastRoundMetrics?.DurationMs ?? 0;

    public int LastRoundPushed => _coordinator.LastRoundMetrics?.Pushed ?? 0;

    public int LastRoundPulled => _coordinator.LastRoundMetrics?.Pulled ?? 0;

    public string LastRoundSummaryText => _coordinator.LastRoundMetrics is { } m
        ? Localizer.GetFormatString(
            "Sync.LastRound.Summary",
            m.TotalRequests,
            (m.DurationMs / 1000.0).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture))
        : string.Empty;

    public string LastRoundTransfersText => _coordinator.LastRoundMetrics is { } m
        ? Localizer.GetFormatString("Sync.LastRound.Transfers", m.Pushed, m.Pulled)
        : string.Empty;

    /// <summary>
    /// Accounting records that could not be read block the V2
    /// confirmation; say so instead of rescanning silently.
    /// </summary>
    /// <summary>Request-budget fill for the desktop settings progress bar (0..1).</summary>
    public double BudgetFraction =>
        Math.Clamp((double)(_status?.RequestsInWindow ?? 0) / Math.Max(1, _status?.RequestBudget ?? 500), 0, 1);

    public bool ShowAccountingSkipped =>
        (_unified?.LastAccountingResult?.SkippedRemoteRecords ?? 0) > 0;

    public string AccountingSkippedText =>
        _unified?.LastAccountingResult is { } result
            ? Localizer.GetFormatString(
                "Sync.Accounting.Skipped",
                result.SkippedRemoteRecords,
                result.ScanBackoffUntil?.ToLocalTime().ToString("HH:mm") ?? "-")
            : string.Empty;

    public bool CanSyncNow =>
        IsConfigured && IsJoined && IsEnabled && !IsSyncing && !InBackoff && !IsLocked;

    /// <summary>
    /// Candidate build: diary sync runs the V4 engine
    /// exclusively, in isolated app data. The settings page
    /// says so plainly and hides choices V4 must never offer
    /// (wiping the server, the isolated V4 test card).
    /// </summary>
    public bool IsV4Candidate => _coordinator.UsesV4Candidate;

    public bool ShowWipeServerChoice => !IsV4Candidate;

    public string ModeText => _status?.Mode switch
    {
        SyncMode.Central => Localizer.GetString("Sync.Guarantee.Central"),
        SyncMode.Sharded => Localizer.GetString("Sync.Guarantee.Sharded"),
        V4DiarySyncService.ModeName => Localizer.GetString("Sync.Guarantee.V4"),
        _ => Localizer.GetString("Sync.Capability.Unknown"),
    };

    public bool IsShardedMode => _status?.Mode == SyncMode.Sharded;

    public string GuaranteeLineText => _status?.Mode == V4DiarySyncService.ModeName
        ? Localizer.GetString("Sync.Guarantee.V4Line")
        : IsShardedMode
            ? Localizer.GetString("Sync.Guarantee.ShardedLine")
            : Localizer.GetString("Sync.Guarantee.CentralLine");

    /// <summary>Capability rows expand only in degraded/abnormal states (visual spec 02).</summary>
    public bool ShowCapabilities => IsShardedMode
        || _status?.Capabilities is { } caps
           && (caps.IfMatchEnforced == false || caps.StrongETags == false
               || caps.IfNoneMatchEnforced == false)
        || ShowClockSkew || ShowDpapiRow;

    public string IfMatchText => CapabilityText(_status?.Capabilities.IfMatchEnforced);
    public string StrongETagsText => _status?.Capabilities.StrongETags == false
        ? Localizer.GetString("Sync.Capability.NotProvided")
        : CapabilityText(_status?.Capabilities.StrongETags);
    public string IfNoneMatchText => CapabilityText(_status?.Capabilities.IfNoneMatchEnforced);

    public bool ShowClockSkew => _status?.ClockSkew is { } skew
        && Math.Abs(skew.TotalMinutes) >= 5;

    public string ClockSkewText => _status?.ClockSkew is { } skew
        ? Localizer.GetFormatString(
            skew > TimeSpan.Zero
                ? "Sync.Capability.ClockSkewFast"
                : "Sync.Capability.ClockSkewSlow",
            Math.Abs((int)Math.Round(skew.TotalMinutes)))
        : string.Empty;

    public bool ShowDpapiRow => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public string CredentialCustodyText => Localizer.GetString(
        OperatingSystem.IsMacOS()
            ? "Sync.Capability.Keychain"
            : "Sync.Capability.Dpapi");

    public bool PasswordChangedElsewhere =>
        _status?.PasswordChangedElsewhere == true && _status?.KeyMaterialConflict != true;

    public bool KeyMaterialConflict => _status?.KeyMaterialConflict == true;

    public bool ShowAlignBanner => PasswordChangedElsewhere || KeyMaterialConflict;

    public bool ShowUnauthorizedBanner =>
        _coordinator.LastResult?.Outcome == SyncOutcome.Unauthorized;

    public bool ShowCertificateBanner =>
        _coordinator.LastResult?.Outcome == SyncOutcome.CertificateUnsupported;

    public bool ShowExpiredBanner =>
        _coordinator.LastResult?.Outcome == SyncOutcome.ExpiredDevice;

    public string ExpiredBannerText => Localizer.GetFormatString(
        "Sync.Expired.Banner",
        _coordinator.LastResult?.SuspectedDeleted?.Count ?? 0);

    public bool HasMissingAttachments => (_status?.MissingAttachments.Count ?? 0) > 0;

    public string MissingAttachmentsText => Localizer.GetFormatString(
        "Sync.MissingAttachments", _status?.MissingAttachments.Count ?? 0);

    public string NoRevokeFullText => Localizer.GetString("Sync.NoRevoke.Full");

    // ---- disclosure lines (one catalogue with the DTO对账) ----

    public IReadOnlyList<SyncDisclosureLine> CiphertextLines =>
        _ciphertextLines ??= LinesFor(SyncDisclosureSection.Ciphertext);

    public IReadOnlyList<SyncDisclosureLine> PlaintextLines =>
        _plaintextLines ??= LinesFor(SyncDisclosureSection.Plaintext);

    public IReadOnlyList<SyncDisclosureLine> RiskLines =>
        _riskLines ??= LinesFor(SyncDisclosureSection.Risks);

    /// <summary>Accounting line boundary, same one-time disclosure page.</summary>
    public IReadOnlyList<SyncDisclosureLine> AccountingLines =>
        _accountingLines ??=
        [
            new(Localizer.GetString("Sync.Unified.Disclosure.AccountingCiphertext")),
            new(Localizer.GetString("Sync.Unified.Disclosure.AccountingVisible")),
        ];

    /// <summary>Third line boundary, same one-time disclosure page.</summary>
    public IReadOnlyList<SyncDisclosureLine> ThirdLineLines =>
        _thirdLineLines ??=
        [
            new(Localizer.GetString("Sync.Unified.Disclosure.ThirdMeta")),
            new(Localizer.GetString("Sync.Unified.Disclosure.ThirdWeak")),
            new(Localizer.GetString("Sync.Unified.Disclosure.ThirdForgotten")),
            new(Localizer.GetString("Sync.Unified.Disclosure.ThirdUnlockOnly")),
        ];

    protected override void OnLanguageChanged()
    {
        _ciphertextLines = null;
        _plaintextLines = null;
        _riskLines = null;
        _accountingLines = null;
        _thirdLineLines = null;
        base.OnLanguageChanged();
    }

    private IReadOnlyList<SyncDisclosureLine> LinesFor(SyncDisclosureSection section) =>
        SyncDisclosure.Items
            .Where(item => item.Section == section)
            .Select(item => new SyncDisclosureLine(
                Localizer.GetString(item.ResourceKey)))
            .ToList();

    // ---- join page projection ----

    public string JoinLocalCountText => Localizer.GetFormatString(
        "Sync.Join.Initialize.LocalCount",
        (_assessment?.Inventory.EntryCount ?? 0)
        + (_assessment?.Inventory.RecycleBinCount ?? 0));

    public string JoinMergeCountsText => Localizer.GetFormatString(
        "Sync.Join.Merge.Counts",
        (_assessment?.Inventory.EntryCount ?? 0)
        + (_assessment?.Inventory.RecycleBinCount ?? 0),
        _assessment?.RemoteEntryCount ?? 0);

    public bool JoinDeviceIdConflict => _assessment?.DeviceIdConflict == true;

    public bool JoinRetainedObjects =>
        _assessment?.Inventory.HasRetainedObjects == true;

    public string JoinDifferentExportBody => Localizer.GetFormatString(
        "Sync.Join.Different.ExportClearBody",
        (_assessment?.Inventory.EntryCount ?? 0)
        + (_assessment?.Inventory.RecycleBinCount ?? 0));

    public string WipeBodyText => Localizer.GetFormatString(
        "Sync.Wipe.Body", _assessment?.RemoteEntryCount ?? 0);

    public bool CanConfirmWipe => string.Equals(
        WipePhrase.Trim(), Localizer.GetString("Sync.Wipe.Phrase"),
        StringComparison.Ordinal);

    public bool IsHttpUrl => ServerUrl.Trim().StartsWith(
        "http://", StringComparison.OrdinalIgnoreCase);

    public string ExpiredHeroText => Localizer.GetFormatString(
        "Sync.Expired.Hero", ExpiredItems.Count);

    partial void OnErrorMessageChanged(string value) =>
        OnPropertyChanged(nameof(HasError));

    partial void OnStatusMessageChanged(string value) =>
        OnPropertyChanged(nameof(HasStatusMessage));

    partial void OnServerUrlChanged(string value) =>
        OnPropertyChanged(nameof(IsHttpUrl));

    partial void OnWipePhraseChanged(string value) =>
        OnPropertyChanged(nameof(CanConfirmWipe));

    /// <summary>
    /// Explicit status refresh. Single-flight: concurrent
    /// callers share the in-flight fetch and at most one
    /// queued rerun runs after it, so a burst of coordinator
    /// StateChanged events cannot stack up unbounded fetches
    /// + full-page rebinds on the UI thread (2026-12-24
    /// disclosure-page ANR). Awaiters still observe a status
    /// at least as fresh as their call.
    /// </summary>
    public async Task RefreshStatusAsync()
    {
        if (_refreshInFlight is not null)
        {
            _refreshAgain = true;
            await _refreshInFlight.ConfigureAwait(true);
            return;
        }

        _refreshInFlight = RefreshStatusLoopAsync();
        try
        {
            await _refreshInFlight.ConfigureAwait(true);
        }
        finally
        {
            _refreshInFlight = null;
        }
    }

    private async Task RefreshStatusLoopAsync()
    {
        do
        {
            _refreshAgain = false;
            StatusRefreshExecutionCount++;
            try
            {
                _status = await _coordinator.GetStatusAsync()
                    .ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                CrashLog.WriteCrash(
                    "SyncSettingsViewModel.RefreshStatusAsync", ex);
            }

            NotifyStatusProperties();
        }
        while (_refreshAgain);
    }

    /// <summary>
    /// Event-driven refresh (coordinator/session StateChanged).
    /// While the disclosure page is showing or an operation
    /// is busy the status surface is not visible, so the
    /// refresh is deferred and runs once when the page is
    /// left / the operation finishes — this also breaks any
    /// StateChanged → refresh → notify → StateChanged cycle
    /// at the disclosure gate, where the user froze before
    /// tapping continue. GetStatusAsync itself never raises
    /// StateChanged (checked 2026-12-24), so no literal
    /// self-loop exists today; the deferral + coalescing
    /// bound the burst regardless of its source.
    /// </summary>
    internal void RefreshStatusFromEvent()
    {
        if (Page == SyncPage.Disclosure || IsBusy)
        {
            _statusRefreshDeferred = true;
            return;
        }

        // Debounce: single-flight alone does not coalesce a
        // burst when each fetch completes before the next
        // event lands (fast local DB) — 50 events still meant
        // 50 fetches + rebinds (caught by the regression
        // test). Event-driven refreshes wait for 150 ms of
        // quiet; explicit RefreshStatusAsync stays immediate.
        _eventRefreshTimer?.Dispose();
        _eventRefreshTimer = new System.Threading.Timer(
            _ => PostToUiThread(() =>
            {
                if (Page == SyncPage.Disclosure || IsBusy)
                {
                    _statusRefreshDeferred = true;
                    return;
                }

                _ = RefreshStatusAsync();
            }),
            null, TimeSpan.FromMilliseconds(150),
            Timeout.InfiniteTimeSpan);
    }

    private void RunDeferredStatusRefresh()
    {
        if (!_statusRefreshDeferred
            || Page == SyncPage.Disclosure || IsBusy)
        {
            return;
        }

        _statusRefreshDeferred = false;
        _ = RefreshStatusAsync();
    }

    /// <summary>
    /// Notify only status-derived properties. The old
    /// OnPropertyChanged(string.Empty) re-evaluated every
    /// binding in the 831-line view (all hidden pages, the
    /// disclosure lists included) on every sync state event.
    /// </summary>
    private void NotifyStatusProperties()
    {
        foreach (var name in StatusPropertyNames)
        {
            OnPropertyChanged(name);
        }
    }

    private static readonly string[] StatusPropertyNames =
    [
        nameof(IsLocked), nameof(HasNoBook), nameof(IsJoined),
        nameof(ShowResumeJoin), nameof(HasStatusMessage),
        nameof(IsConfigured), nameof(IsEnabled),
        nameof(DisclosurePending), nameof(UnifiedDisclosureAcknowledged),
        nameof(ShowEnableButton), nameof(UnifiedSummaryText),
        nameof(IsSyncing), nameof(ServerUrlText), nameof(UsernameText),
        nameof(HeadlineText), nameof(StatusProjection),
        nameof(PendingText), nameof(LastSyncText), nameof(UploadedText),
        nameof(InBackoff), nameof(BackoffText), nameof(WaitingForBudget),
        nameof(BudgetText), nameof(HasLastRoundMetrics),
        nameof(LastRoundRequests), nameof(LastRoundDurationMs),
        nameof(LastRoundPushed), nameof(LastRoundPulled),
        nameof(LastRoundSummaryText), nameof(LastRoundTransfersText),
        nameof(BudgetFraction), nameof(ShowAccountingSkipped),
        nameof(AccountingSkippedText), nameof(CanSyncNow),
        nameof(ModeText), nameof(IsShardedMode), nameof(IsV4Candidate),
        nameof(ShowWipeServerChoice),
        nameof(GuaranteeLineText), nameof(ShowCapabilities),
        nameof(IfMatchText), nameof(StrongETagsText),
        nameof(IfNoneMatchText), nameof(ShowClockSkew),
        nameof(ClockSkewText), nameof(PasswordChangedElsewhere),
        nameof(KeyMaterialConflict), nameof(ShowAlignBanner),
        nameof(ShowUnauthorizedBanner), nameof(ShowCertificateBanner),
        nameof(ShowExpiredBanner), nameof(ExpiredBannerText),
        nameof(HasMissingAttachments), nameof(MissingAttachmentsText),
        nameof(JoinLocalCountText), nameof(JoinMergeCountsText),
        nameof(JoinDeviceIdConflict), nameof(JoinRetainedObjects),
        nameof(JoinDifferentExportBody), nameof(WipeBodyText),
        nameof(PartialHeadlineText), nameof(PartialDetailText),
        nameof(VaultDeferredLocked), nameof(ShowVaultJoinPending),
        nameof(HasSyncDevices),
    ];

    private void StartUiHeartbeat()
    {
        if (_heartbeatTimer is not null)
        {
            return;
        }

        _heartbeatTimer = new System.Threading.Timer(
            _ => HeartbeatTick(), null,
            TimeSpan.FromMilliseconds(250),
            TimeSpan.FromMilliseconds(250));
    }

    private void StopUiHeartbeatIfIdle()
    {
        if (Page == SyncPage.Disclosure || IsBusy)
        {
            return;
        }

        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        Interlocked.Exchange(ref _heartbeatPendingSinceTicks, 0);
        Interlocked.Exchange(ref _heartbeatStallLogged, 0);
    }

    private void HeartbeatTick()
    {
        var pendingSince = Interlocked.Read(ref _heartbeatPendingSinceTicks);
        if (pendingSince == 0)
        {
            Interlocked.Exchange(
                ref _heartbeatPendingSinceTicks, DateTimeOffset.UtcNow.Ticks);
            PostToUiThread(() =>
            {
                Interlocked.Exchange(ref _heartbeatPendingSinceTicks, 0);
                Interlocked.Exchange(ref _heartbeatStallLogged, 0);
            });
            return;
        }

        var pendingMs = (DateTimeOffset.UtcNow.Ticks - pendingSince)
            / TimeSpan.TicksPerMillisecond;
        if (pendingMs > 1000
            && Interlocked.Exchange(ref _heartbeatStallLogged, 1) == 0)
        {
            CrashLog.Step(
                $"join-diag ui-heartbeat stall pendingMs={pendingMs} "
                + $"page={Page} busy={IsBusy}");
        }
    }

    /// <summary>
    /// First-run wizard entry ("加入已有同步库"): land directly
    /// on the WebDAV configure form, or resume an interrupted
    /// join when a server is already configured (credentials in
    /// custody, disclosure gate still applies). No local book
    /// is created first — assessment routes a server library
    /// straight to the diary-password join page, and an empty
    /// server reports honestly on the status page.
    /// </summary>
    public async Task PrepareFirstRunJoinAsync()
    {
        await OnShownAsync().ConfigureAwait(true);
        IsFirstRunJoinHosted = true;
        if (IsJoined)
        {
            if (await TryContinueJoinAsync().ConfigureAwait(true))
            {
                return;
            }

            JoinCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (IsConfigured)
        {
            await ResumeJoinAsync().ConfigureAwait(true);
            return;
        }

        OpenConfigure();
    }

    /// <summary>Entry point when the page is shown.</summary>
    public async Task OnShownAsync()
    {
        IsFirstRunJoinHosted = false;
        if (_unified is not null)
        {
            await _unified.InitializeAsync().ConfigureAwait(true);
        }

        await _coordinator.InitializeAsync().ConfigureAwait(true);
        await RefreshStatusAsync().ConfigureAwait(true);
        if (Page == SyncPage.Status && ShowExpiredBanner)
        {
            await LoadExpiredAsync().ConfigureAwait(true);
        }
    }

    // ---- commands: status ----

    [RelayCommand]
    private void OpenConfigure()
    {
        ServerUrl = _coordinator.ServerUrl ?? ServerUrl;
        Username = _coordinator.Username ?? Username;
        Page = SyncPage.Configure;
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Syncing");
            if (_unified is not null)
            {
                // One tap, one round per line that can run now.
                await _unified.SyncAllAsync().ConfigureAwait(true);
                await HandleResultAsync(_coordinator.LastResult)
                    .ConfigureAwait(true);
                return;
            }

            var result = await _coordinator.SyncNowAsync(SyncTrigger.Manual)
                .ConfigureAwait(true);
            await HandleResultAsync(result).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task EnableAsync()
    {
        if (_unified is not null && !_unified.DisclosureAcknowledged)
        {
            // The one-time three-line disclosure cannot be skipped.
            DisclosureAcknowledged = false;
            Page = SyncPage.Disclosure;
            return;
        }

        if (_unified is not null)
        {
            await _unified.EnableAllAsync(disclosureConfirmed: false)
                .ConfigureAwait(true);
            await RefreshStatusAsync().ConfigureAwait(true);
            await TryContinueJoinAsync().ConfigureAwait(true);
            return;
        }

        await _coordinator.SetEnabledAsync(true).ConfigureAwait(true);
        await RefreshStatusAsync().ConfigureAwait(true);
        await SyncNowAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenDisclosure()
    {
        DisclosureAcknowledged = false;
        Page = SyncPage.Disclosure;
    }

    [RelayCommand]
    private void AskDisable() => ConfirmingDisable = true;

    [RelayCommand]
    private void CancelDisable() => ConfirmingDisable = false;

    [RelayCommand]
    private async Task ConfirmDisableAsync()
    {
        ConfirmingDisable = false;
        if (_unified is not null)
        {
            // Master switch off stops all three lines.
            await _unified.DisableAllAsync().ConfigureAwait(true);
        }
        else
        {
            await _coordinator.SetEnabledAsync(false).ConfigureAwait(true);
        }

        await RefreshStatusAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void AskForget() => ConfirmingForget = true;

    [RelayCommand]
    private void CancelForget() => ConfirmingForget = false;

    [RelayCommand]
    private async Task ConfirmForgetAsync()
    {
        ConfirmingForget = false;
        if (_unified is not null)
        {
            await _unified.DisableAllAsync().ConfigureAwait(true);
        }

        await _coordinator.ForgetServerAsync().ConfigureAwait(true);
        _assessment = null;
        await RefreshStatusAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task LoadSyncDevicesAsync()
    {
        if (_unified is null)
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Devices.Loading");
            var devices = await _unified.ListSyncDevicesAsync()
                .ConfigureAwait(true);
            SyncDevices.Clear();
            foreach (var device in devices)
            {
                SyncDevices.Add(new SyncDeviceItemViewModel
                {
                    Info = device,
                    Title = DeviceTitle(device),
                    Detail = DeviceDetail(device),
                });
            }

            SyncDevicesLoaded = true;
            OnPropertyChanged(nameof(HasSyncDevices));
        }).ConfigureAwait(true);
    }

    private string DeviceTitle(SyncDeviceInfo device)
    {
        var line = Localizer.GetString(device.Line switch
        {
            SyncDeviceLine.Diary => "Sync.Devices.Diary",
            SyncDeviceLine.Accounting => "Sync.Devices.Accounting",
            _ => "Sync.Devices.Passwords",
        });
        var shortId = device.DeviceId.Length > 8
            ? device.DeviceId[..8]
            : device.DeviceId;
        return device.IsCurrent
            ? Localizer.GetFormatString(
                "Sync.Devices.CurrentTitle", line, shortId)
            : $"{line} · {shortId}";
    }

    private string DeviceDetail(SyncDeviceInfo device)
    {
        var activity = device.LastActiveUtc is { } at
            ? Localizer.GetFormatString(
                "Sync.Devices.LastActive",
                at.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
            : Localizer.GetString("Sync.Devices.UnknownActivity");
        var size = device.TotalBytes >= 1024 * 1024
            ? $"{device.TotalBytes / 1024.0 / 1024.0:0.0} MB"
            : $"{Math.Max(1, device.TotalBytes / 1024)} KB";
        var files = Localizer.GetFormatString(
            "Sync.Devices.Files", device.FileCount, size);
        return device is { Line: SyncDeviceLine.Diary, IsCurrent: true }
            ? $"{activity} · {files} · "
              + Localizer.GetString("Sync.Devices.DiaryKept")
            : $"{activity} · {files}";
    }

    [RelayCommand]
    private void BackToStatus()
    {
        Page = SyncPage.Status;
        _ = RefreshStatusAsync();
    }

    // ---- commands: configure ----

    /// <summary>坚果云 preset guidance visibility (read-only /dav/ root).</summary>
    public bool IsJianguoyunProvider => SelectedProvider == "jianguoyun";

    /// <summary>
    /// The expandable Jianguoyun walkthrough (personal sync folder
    /// first, app password from the client only): collapsed until
    /// asked, so the configure form stays one screen for everyone
    /// else. Self-drawn instead of an Expander control so it
    /// follows the dark + amber theme tokens.
    /// </summary>
    [ObservableProperty]
    private bool _isJianguoyunGuideExpanded;

    [RelayCommand]
    private void ToggleJianguoyunGuide() =>
        IsJianguoyunGuideExpanded = !IsJianguoyunGuideExpanded;

    /// <summary>
    /// True while the first-run wizard hosts this view-model: the
    /// wizard header already carries the four-step join progress,
    /// so the sync center's own step labels (1/3, 披露) hide to
    /// avoid two different step counts on one screen. Settings
    /// hosting (OnShownAsync) resets it.
    /// </summary>
    [ObservableProperty]
    private bool _isFirstRunJoinHosted;

    public bool ShowOwnStepLabels => !IsFirstRunJoinHosted;

    partial void OnIsFirstRunJoinHostedChanged(bool value) =>
        OnPropertyChanged(nameof(ShowOwnStepLabels));

    partial void OnSelectedProviderChanged(string value) =>
        OnPropertyChanged(nameof(IsJianguoyunProvider));

    [RelayCommand]
    private void SelectProvider(string provider)
    {
        SelectedProvider = provider;
        ServerUrl = provider switch
        {
            // 坚果云 /dav/ root is read-only: the endpoint must
            // point INTO a folder created in the drive first
            // (see Sync.Configure.JianguoyunHint).
            "jianguoyun" => "https://dav.jianguoyun.com/dav/shiguang/",
            "nextcloud" => "https://example.com/remote.php/dav/files/",
            "synology" => "https://example.com:5006/",
            _ => ServerUrl,
        };
    }

    [RelayCommand]
    private void ToggleShowAppPassword() => ShowAppPassword = !ShowAppPassword;

    [RelayCommand]
    private void ToggleShowLibraryPassword() =>
        ShowLibraryPassword = !ShowLibraryPassword;

    [RelayCommand]
    private async Task ConfigureAsync()
    {
        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Configure.Probing");
            var credentials = new WebDavCredentials(
                ServerUrl.Trim(), Username.Trim(), AppPassword);
            var result = await _coordinator.ConfigureAsync(
                credentials, HttpAcknowledged, deferAssessment: true).ConfigureAwait(true);
            if (!result.Success)
            {
                ErrorMessage = result.ErrorKind switch
                {
                    WebDavErrorKind.Unauthorized =>
                        Localizer.GetString("Sync.Configure.Error.Unauthorized"),
                    WebDavErrorKind.CertificateError =>
                        Localizer.GetString("Sync.Configure.Error.Certificate"),
                    WebDavErrorKind.InsecureTransportRefused =>
                        Localizer.GetString("Sync.Configure.Error.Insecure"),
                    // Setup failures outrank the generic
                    // ClientError bucket: a 409 MKCOL classifies
                    // as ClientError but is a path problem with
                    // its own guidance, not an invalid URL.
                    _ when IsReadOnlyRootSetupFailure(result.ErrorDetail) =>
                        Localizer.GetFormatString(
                            "Sync.Configure.Error.ReadOnlyRoot",
                            SetupFailureDetail(result.ErrorDetail!)),
                    _ when result.ErrorDetail?.StartsWith(
                            "probe-setup:", StringComparison.Ordinal) == true =>
                        Localizer.GetFormatString(
                            "Sync.Configure.Error.SetupFailed",
                            SetupFailureDetail(result.ErrorDetail)),
                    WebDavErrorKind.ClientError =>
                        Localizer.GetString("Sync.Configure.Error.InvalidUrl"),
                    _ when result.ErrorDetail == "neither-tier" =>
                        Localizer.GetString("Sync.Configure.Error.NeitherTier"),
                    _ when result.ErrorDetail?.StartsWith("custody:", StringComparison.Ordinal) == true =>
                        Localizer.GetString("Sync.Configure.Error.Custody"),
                    _ => Localizer.GetFormatString(
                        "Sync.Configure.Error.Generic",
                        result.ErrorKind?.ToString() ?? result.ErrorDetail ?? ""),
                };
                return;
            }

            _assessment = result.Assessment;
            AppPassword = string.Empty;
            CrashLog.Step("join-diag configure-success -> disclosure");
            DisclosureAcknowledged = false;
            Page = SyncPage.Disclosure;
        }).ConfigureAwait(true);
    }

    // ---- commands: disclosure → join ----

    [RelayCommand]
    private async Task ConfirmDisclosureAsync()
    {
        if (!DisclosureAcknowledged)
        {
            return;
        }

        CrashLog.Step("join-diag disclosure-confirmed");
        _disclosureConfirmedInWizard = true;
        if (_unified is not null && _unified.MasterEnabled)
        {
            // Migrated device: confirming un-holds the remaining
            // lines immediately; diary join routing follows if the
            // diary line itself never joined.
            await _unified.ConfirmDisclosureAsync().ConfigureAwait(true);
            await RefreshStatusAsync().ConfigureAwait(true);
            if (IsJoined)
            {
                Page = SyncPage.Status;
                StatusMessage = Localizer.GetString("Sync.Unified.EnabledAll");
                await TryContinueJoinAsync().ConfigureAwait(true);
                return;
            }
        }
        else if (_unified is not null && IsConfigured && IsJoined)
        {
            await _unified.EnableAllAsync(disclosureConfirmed: true)
                .ConfigureAwait(true);
            await RefreshStatusAsync().ConfigureAwait(true);
            Page = SyncPage.Status;
            StatusMessage = Localizer.GetString("Sync.Unified.EnabledAll");
            await TryContinueJoinAsync().ConfigureAwait(true);
            return;
        }

        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Assessing");
            CrashLog.Step("join-diag assess-start (confirm-disclosure)");
            _assessment = await _coordinator.AssessJoinAsync()
                .ConfigureAwait(true);
            CrashLog.Step(
                $"join-diag assess-end case={_assessment?.Case}");
            RouteJoinAssessment();
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// Resume an interrupted join from the status page (server
    /// already configured, credentials in custody): re-assess
    /// and route into the four-way pages without re-entering
    /// the app password. Disclosure was already acknowledged
    /// in the original wizard run; if it was not, the join
    /// pages still show the guarantee line before any write.
    /// </summary>
    [RelayCommand]
    private async Task ResumeJoinAsync()
    {
        if (_unified is not null && !_unified.DisclosureAcknowledged
            && !_disclosureConfirmedInWizard)
        {
            CrashLog.Step("join-diag resume-join -> disclosure (not yet acknowledged)");
            DisclosureAcknowledged = false;
            Page = SyncPage.Disclosure;
            return;
        }

        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Assessing");
            CrashLog.Step("join-diag assess-start (resume)");
            _assessment = await _coordinator.AssessJoinAsync().ConfigureAwait(true);
            CrashLog.Step(
                $"join-diag assess-end case={_assessment?.Case}");
            RouteJoinAssessment();
        }).ConfigureAwait(true);
    }

    private void RouteJoinAssessment()
    {
        Page = _assessment?.Case switch
        {
            SyncJoinCase.Initialize => SyncPage.JoinInitialize,
            SyncJoinCase.EmptyBookJoin => SyncPage.JoinEmpty,
            SyncJoinCase.SameKeyMerge => SyncPage.JoinMerge,
            SyncJoinCase.DifferentKeyRefused => SyncPage.JoinDifferent,
            _ => SyncPage.Status,
        };
        ErrorMessage = _assessment?.Case switch
        {
            SyncJoinCase.NoLocalBook =>
                Localizer.GetString("Sync.NoBook.EmptyServer"),
            SyncJoinCase.Locked =>
                Localizer.GetString("Sync.Locked.Body"),
            SyncJoinCase.EncryptionGateBlocked =>
                _assessment.Detail ?? Localizer.GetString("Sync.Outcome.EncryptionGate"),
            // Foreign/legacy/non-empty directory or a newer
            // library: refuse on the status page with the plain
            // reason. Never route to the different-key page,
            // whose options include clearing local data.
            SyncJoinCase.ForeignLibraryRefused or SyncJoinCase.UpgradeRequired =>
                _assessment.Detail ?? Localizer.GetString("Sync.Outcome.Integrity"),
            _ => string.Empty,
        };
        NotifyStatusProperties();
    }

    [RelayCommand]
    private async Task JoinInitializeAsync()
    {
        CrashLog.Step("join-diag join-start (JoinInitializeAsync)");
        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Joining");
            var result = await _coordinator.InitializeLibraryAsync()
                .ConfigureAwait(true);
            await HandleJoinResultAsync(result).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task JoinEmptyAsync()
    {
        CrashLog.Step("join-diag join-start (JoinEmptyAsync)");
        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Joining");
            var result = _exportedForClearJoin
                ? await _coordinator.ClearLocalAndJoinAsync(LibraryPassword)
                    .ConfigureAwait(true)
                : await _coordinator.JoinEmptyBookAsync(LibraryPassword)
                    .ConfigureAwait(true);
            if (result?.Outcome == SyncOutcome.WrongLibraryPassword)
            {
                ErrorMessage = Localizer.GetString("Sync.Join.Empty.WrongPassword");
                return;
            }

            if (result?.Outcome == SyncOutcome.LockedPaused)
            {
                // Join context: the generic "sync paused, N
                // pending" line gives no way forward. Name the
                // actual next step.
                ErrorMessage = Localizer.GetString("Sync.Join.LockedLocalBook");
                return;
            }

            _exportedForClearJoin = false;
            LibraryPassword = string.Empty;
            await HandleJoinResultAsync(result).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task JoinMergeAsync()
    {
        CrashLog.Step("join-diag join-start (JoinMergeAsync)");
        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Joining");
            var result = await _coordinator.MergeSameKeyAsync().ConfigureAwait(true);
            await HandleJoinResultAsync(result).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DifferentKeyContinueAsync()
    {
        switch (DifferentKeyChoice)
        {
            case 0: // 换目录 (safest, default)
                Page = SyncPage.Configure;
                break;
            case 1: // 导出 → 清空 → 输口令
                await RunBusyAsync(async () =>
                {
                    BusyStageText = Localizer.GetString("Sync.Progress.Exporting");
            var exported = await ExportLocalBackupAsync().ConfigureAwait(true);
                    if (exported is null)
                    {
                        ErrorMessage = Localizer.GetString("Sync.Join.Export.Failed");
                        return;
                    }

                    StatusMessage = Localizer.GetFormatString(
                        "Sync.Join.Export.Done", exported);
                    _exportedForClearJoin = true;
                    Page = SyncPage.JoinEmpty;
                }).ConfigureAwait(true);
                break;
            case 2: // 清空服务端 → 整页二次确认
                WipePhrase = string.Empty;
                Page = SyncPage.WipeConfirm;
                break;
        }
    }

    [RelayCommand]
    private async Task ConfirmWipeAsync()
    {
        if (!CanConfirmWipe)
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Joining");
            var result = await _coordinator.WipeServerAndInitializeAsync()
                .ConfigureAwait(true);
            WipePhrase = string.Empty;
            await HandleJoinResultAsync(result).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    // ---- commands: expired ----

    [RelayCommand]
    private async Task OpenExpiredAsync()
    {
        await LoadExpiredAsync().ConfigureAwait(true);
        Page = SyncPage.Expired;
    }

    private async Task LoadExpiredAsync()
    {
        var suspected = _coordinator.LastResult?.SuspectedDeleted ?? [];
        var summaries = await _coordinator.DescribeObjectsAsync(suspected)
            .ConfigureAwait(true);
        ExpiredItems.Clear();
        foreach (var summary in summaries)
        {
            ExpiredItems.Add(new SyncExpiredItemViewModel
            {
                ObjectType = summary.ObjectType,
                ObjectId = summary.ObjectId,
                Title = summary.Title
                    ?? Localizer.GetString("Sync.Conflict.Untitled"),
                Detail = summary.Detail,
            });
        }

        OnPropertyChanged(nameof(ExpiredHeroText));
    }

    [RelayCommand]
    private async Task ConfirmExpiredAsync()
    {
        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Syncing");
            var keep = ExpiredItems.Where(i => !i.ToRecycleBin)
                .Select(i => (i.ObjectType, i.ObjectId)).ToList();
            var discard = ExpiredItems.Where(i => i.ToRecycleBin)
                .Select(i => (i.ObjectType, i.ObjectId)).ToList();
            await _coordinator.ResolveExpiredAsync(keep, discard)
                .ConfigureAwait(true);
            Page = SyncPage.Status;
            await RefreshStatusAsync().ConfigureAwait(true);
            await HandleResultAsync(_coordinator.LastResult).ConfigureAwait(true);
            if (IsJoined
                && !await TryContinueJoinAsync().ConfigureAwait(true))
            {
                JoinCompleted?.Invoke(this, EventArgs.Empty);
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BatchRecycleExpiredAsync()
    {
        foreach (var item in ExpiredItems)
        {
            item.ToRecycleBin = true;
        }

        await ConfirmExpiredAsync().ConfigureAwait(true);
    }

    // ---- commands: align password ----

    [RelayCommand]
    private void OpenAlignPassword()
    {
        LibraryPassword = string.Empty;
        Page = SyncPage.AlignPassword;
    }

    [RelayCommand]
    private async Task AlignPasswordAsync()
    {
        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Working");
            var result = await _coordinator.AlignPasswordAsync(LibraryPassword)
                .ConfigureAwait(true);
            if (result?.Outcome == SyncOutcome.WrongLibraryPassword)
            {
                ErrorMessage = Localizer.GetString("Sync.Align.Wrong");
                return;
            }

            if (result?.Outcome == SyncOutcome.Completed)
            {
                LibraryPassword = string.Empty;
                StatusMessage = Localizer.GetString("Sync.Align.Done");
                ToastRequested?.Invoke(StatusMessage);
                Page = SyncPage.Status;
            }
            else
            {
                ErrorMessage = result?.Detail ?? string.Empty;
            }

            await RefreshStatusAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    // ---- helpers ----

    /// <summary>
    /// Probe died creating the sync directory with 403/405/409:
    /// the endpoint root is read-only (坚果云 /dav/) or the
    /// folder does not exist yet — point the user at creating
    /// the folder first, not at a capability verdict.
    /// </summary>
    private static bool IsReadOnlyRootSetupFailure(string? errorDetail)
    {
        var parts = errorDetail?.Split(':');
        return parts is ["probe-setup", WebDavProbeStage.CreateProbeDirectory, var status]
            && status is "403" or "405" or "409";
    }

    /// <summary>"stage · HTTP status" for the generic setup-failure line.</summary>
    private static string SetupFailureDetail(string errorDetail)
    {
        var parts = errorDetail.Split(':');
        return parts.Length == 3
            ? parts[2] == "none" ? parts[1] : $"{parts[1]} · HTTP {parts[2]}"
            : errorDetail;
    }

    private async Task HandleJoinResultAsync(SyncResult? result)
    {
        UnifiedSyncCoordinator.JoinDiscovery? discovery = null;
        await RefreshStatusAsync().ConfigureAwait(true);
        if (result?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange)
        {
            if (_unified is not null)
            {
                // Joining is the enable act: all three lines turn
                // on and run one round (third line only if already
                // identity-verified + unlocked).
                CrashLog.Step("join-diag on-diary-joined-start");
                discovery = await _unified.OnDiaryJoinedAsync(
                    _disclosureConfirmedInWizard
                    || _unified.DisclosureAcknowledged, diaryDone: true).ConfigureAwait(true);
                CrashLog.Step("join-diag on-diary-joined-end");
                await RefreshStatusAsync().ConfigureAwait(true);
            }

            Page = SyncPage.Status;
            if (await TryContinueJoinAsync(discovery).ConfigureAwait(true))
            {
                return;
            }
            StatusMessage = OutcomeText(result);
            ToastRequested?.Invoke(StatusMessage);

            JoinCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (result?.Outcome == SyncOutcome.ExpiredDevice)
        {
            await LoadExpiredAsync().ConfigureAwait(true);
            Page = SyncPage.Expired;
            return;
        }

        ErrorMessage = result is null ? string.Empty : OutcomeText(result);
        if (IsJoined)
        {
            // Bound to the library but the first round deferred
            // (backoff / rate limit / transient failure): the
            // join itself is done, sync retries by itself. The
            // master switch still turns on so accounting follows
            // the single entry without another tap.
            if (_unified is not null)
            {
                CrashLog.Step("join-diag on-diary-joined-start");
                discovery = await _unified.OnDiaryJoinedAsync(
                    _disclosureConfirmedInWizard
                    || _unified.DisclosureAcknowledged).ConfigureAwait(true);
                CrashLog.Step("join-diag on-diary-joined-end");
                await RefreshStatusAsync().ConfigureAwait(true);
            }

            if (await TryContinueJoinAsync(discovery).ConfigureAwait(true))
            {
                return;
            }

            JoinCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task HandleResultAsync(SyncResult? result)
    {
        await RefreshStatusAsync().ConfigureAwait(true);
        if (result is null)
        {
            return;
        }

        if (result.Outcome == SyncOutcome.ExpiredDevice)
        {
            await LoadExpiredAsync().ConfigureAwait(true);
            Page = SyncPage.Expired;
            return;
        }

        _statusMessageIsCompletion = result.Outcome
            is SyncOutcome.Completed or SyncOutcome.NoChange;
        StatusMessage = OutcomeText(result);
    }

    private bool IsPartial => _unified is { LastRoundIncomplete: true } or { VaultJoinPending: true };

    /// <summary>Headline naming the unfinished line(s), never a bare
    /// "partially synced" the user cannot act on.</summary>
    public string PartialHeadlineText =>
        UnifiedSyncIssueText.Headline(Localizer, _unified);

    /// <summary>Detail naming the line(s) and what happens next.</summary>
    public string PartialDetailText =>
        UnifiedSyncIssueText.Detail(Localizer, _unified);

    /// <summary>Only the vault deferred (locked): say so plainly
    /// instead of reporting the whole round as incomplete.</summary>
    public bool VaultDeferredLocked => !IsPartial
        && _unified?.LastRoundIssues.Contains(UnifiedSyncIssue.VaultLocked) == true;

    private string OutcomeText(SyncResult result) => result.Outcome switch
    {
        SyncOutcome.Completed or SyncOutcome.NoChange when IsPartial =>
            PartialDetailText,
        SyncOutcome.Completed or SyncOutcome.NoChange when VaultDeferredLocked =>
            Localizer.GetString("Sync.Unified.VaultLockedNote"),
        SyncOutcome.Completed => Localizer.GetString("Sync.Outcome.Completed"),
        SyncOutcome.NoChange => Localizer.GetString("Sync.Outcome.NoChange"),
        SyncOutcome.LockedPaused => Localizer.GetFormatString(
            "Sync.Outcome.Locked", result.PendingCount),
        // V4 partial completion arrives as Deferred with a
        // plain-language detail (remaining count / missing
        // attachments); the debounce wording would be wrong.
        SyncOutcome.Deferred when !string.IsNullOrEmpty(result.Detail) =>
            result.Detail,
        SyncOutcome.Deferred => Localizer.GetString("Sync.Outcome.Deferred"),
        SyncOutcome.WrongLibraryPassword or SyncOutcome.KeyMismatch
            or SyncOutcome.LibraryInconsistent
            when !string.IsNullOrEmpty(result.Detail) => result.Detail,
        SyncOutcome.Backoff => Localizer.GetFormatString(
            "Sync.Outcome.Backoff", MinutesUntil(result.NextEligibleAt)),
        SyncOutcome.RateLimited => Localizer.GetFormatString(
            "Sync.Outcome.RateLimited", MinutesUntil(result.NextEligibleAt)),
        SyncOutcome.Unauthorized => Localizer.GetString("Sync.Outcome.Unauthorized"),
        SyncOutcome.CertificateUnsupported =>
            Localizer.GetString("Sync.Outcome.Certificate"),
        SyncOutcome.EncryptionGateBlocked =>
            Localizer.GetString("Sync.Outcome.EncryptionGate"),
        SyncOutcome.IntegrityStopped => Localizer.GetString("Sync.Outcome.Integrity"),
        SyncOutcome.UpgradeRequired => Localizer.GetString("Sync.Outcome.Upgrade"),
        // Detail is an engine diagnostic (not localized); the
        // user-facing line stays localized with the outcome code.
        _ => Localizer.GetFormatString(
            "Sync.Outcome.Failed", result.Outcome.ToString()),
    };

    private static int MinutesUntil(DateTimeOffset? when) => when is { } value
        ? Math.Max(1, (int)Math.Ceiling((value - DateTimeOffset.UtcNow).TotalMinutes))
        : 1;

    private string CapabilityText(bool? value) => value switch
    {
        true => Localizer.GetString("Sync.Capability.Supported"),
        false => Localizer.GetString("Sync.Capability.Unsupported"),
        null => Localizer.GetString("Sync.Capability.Unknown"),
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024):F1} MB",
    };

    private async Task<string?> ExportLocalBackupAsync()
    {
        try
        {
            var entries = await _diaryRepository.ListAsync().ConfigureAwait(true);
            var tagNames = await _tagRepository.GetTagNamesByEntryAsync()
                .ConfigureAwait(true);
            var builder = new StringBuilder();
            builder.Append("# ");
            builder.Append(Localizer.GetString("Mobile.Backup.FileTitle"));
            builder.Append("\n\n");
            foreach (var entry in entries
                         .OrderBy(e => e.DiaryDate).ThenBy(e => e.CreatedAt))
            {
                if (entry.DecryptionFailed)
                {
                    continue;
                }

                builder.Append(EntryMarkdownExporter.Build(
                    entry, tagNames.GetValueOrDefault(entry.Id, [])));
                builder.Append("\n---\n\n");
            }

            var fileName = $"Shiguang-Backup-{DateTime.Now:yyyyMMdd-HHmm}.md";
            return await _exportFileService.SaveTextFileAsync(
                fileName, builder.ToString()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncSettingsViewModel.ExportLocalBackupAsync", ex);
            return null;
        }
    }

    private async Task RunBusyAsync(
        Func<Task> action, string stageKey = "Sync.Progress.Working")
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StartUiHeartbeat();
        BusyStageText = Localizer.GetString(stageKey);
        BusyDetailText = (_assessment?.RemoteEntryCount ?? 0) > 0
            ? Localizer.GetFormatString(
                "Sync.Progress.PullingEntries",
                _assessment!.RemoteEntryCount)
            : string.Empty;
        ErrorMessage = string.Empty;
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncSettingsViewModel", ex);
            ErrorMessage = Localizer.GetFormatString(
                "Sync.Outcome.Failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
            BusyStageText = string.Empty;
            BusyDetailText = string.Empty;
            StopUiHeartbeatIfIdle();
            RunDeferredStatusRefresh();
        }
    }
}
