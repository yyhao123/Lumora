using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Services;
using Shiguang.Core;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.VaultSync;

namespace Shiguang.App.ViewModels;

/// <summary>Pages of the sync settings/wizard surface (visual spec 01–13).</summary>
public enum SyncPage
{
    Status,
    Configure,
    Disclosure,
    JoinInitialize,
    JoinEmpty,
    JoinMerge,
    JoinDifferent,
    WipeConfirm,
    Expired,
    AlignPassword,

    /// <summary>
    /// Diary join/enable done, server also holds a vault this
    /// device has not joined: master-password verification step
    /// inside the same flow (2026-12-21), skippable with a
    /// persistent reminder on the status page.
    /// </summary>
    JoinVault,
}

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

/// <summary>One server-side device identity row (orphan cleanup).</summary>
public sealed partial class SyncDeviceItemViewModel : ObservableObject
{
    public required SyncDeviceInfo Info { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public bool CanDelete => Info.CanDelete;

    [ObservableProperty]
    private bool _confirmingDelete;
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
    private readonly VaultSyncCoordinator? _vaultSync;
    private readonly IVaultSession? _vaultSession;
    private bool _disclosureConfirmedInWizard;
    private SyncJoinAssessment? _assessment;
    private SyncStatus? _status;
    private bool _exportedForClearJoin;

    // True while StatusMessage is a previous round's
    // completion line; it must yield to any newer pending /
    // backoff / syncing state instead of contradicting it.
    private bool _statusMessageIsCompletion;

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

    // Join-vault step (master-password verification in-flow)
    [ObservableProperty]
    private string _vaultMasterPassword = string.Empty;

    [ObservableProperty]
    private bool _showVaultMasterPassword;

    /// <summary>
    /// A local vault already exists: joining from the server is
    /// not a password entry here — the vault page owns unlock +
    /// verify / foreign-vault adjudication. The step explains
    /// and offers skip; the reminder stays on the status page.
    /// </summary>
    [ObservableProperty]
    private bool _vaultJoinLocalExists;

    // Status confirmations
    [ObservableProperty]
    private bool _confirmingDisable;

    [ObservableProperty]
    private bool _confirmingForget;

    public SyncSettingsViewModel(
        SyncCoordinator coordinator,
        IDiaryEncryptionSession session,
        IDiaryRepository diaryRepository,
        IDiaryTagRepository tagRepository,
        IExportFileService exportFileService,
        IFuXLocalizer? localizer = null,
        UnifiedSyncCoordinator? unifiedSync = null,
        VaultSyncCoordinator? vaultSync = null,
        IVaultSession? vaultSession = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _coordinator = coordinator;
        _session = session;
        _diaryRepository = diaryRepository;
        _tagRepository = tagRepository;
        _exportFileService = exportFileService;
        _unified = unifiedSync;
        _vaultSync = vaultSync;
        _vaultSession = vaultSession;
        // Coordinator/session events fire off the UI thread
        // (probe/sync chains ConfigureAwait(false)); marshal
        // before touching bound properties.
        if (_unified is not null)
        {
            _unified.StateChanged += (_, _) =>
                PostToUiThread(() => OnPropertyChanged(string.Empty));
        }
        _coordinator.StateChanged += (_, _) =>
            PostToUiThread(() => _ = RefreshStatusAsync());
        _session.StateChanged += (_, _) =>
            PostToUiThread(() => OnPropertyChanged(string.Empty));
    }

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
    public bool IsJoinVaultPage => Page == SyncPage.JoinVault;

    /// <summary>
    /// Status-page reminder: server vault not yet joined on this
    /// device. Shown only while the master switch is on — with
    /// sync off there is nothing to remind about.
    /// </summary>
    public bool ShowVaultJoinPending =>
        _unified?.VaultJoinPending == true && IsEnabled;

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

    public bool CanSyncNow =>
        IsConfigured && IsJoined && IsEnabled && !IsSyncing && !InBackoff && !IsLocked;

    public string ModeText => _status?.Mode switch
    {
        SyncMode.Central => Localizer.GetString("Sync.Guarantee.Central"),
        SyncMode.Sharded => Localizer.GetString("Sync.Guarantee.Sharded"),
        _ => Localizer.GetString("Sync.Capability.Unknown"),
    };

    public bool IsShardedMode => _status?.Mode == SyncMode.Sharded;

    public string GuaranteeLineText => IsShardedMode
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

    public IReadOnlyList<SyncDisclosureLine> CiphertextLines => LinesFor(
        SyncDisclosureSection.Ciphertext);

    public IReadOnlyList<SyncDisclosureLine> PlaintextLines => LinesFor(
        SyncDisclosureSection.Plaintext);

    public IReadOnlyList<SyncDisclosureLine> RiskLines => LinesFor(
        SyncDisclosureSection.Risks);

    /// <summary>Accounting line boundary, same one-time disclosure page.</summary>
    public IReadOnlyList<SyncDisclosureLine> AccountingLines =>
    [
        new(Localizer.GetString("Sync.Unified.Disclosure.AccountingCiphertext")),
        new(Localizer.GetString("Sync.Unified.Disclosure.AccountingVisible")),
    ];

    /// <summary>Third line boundary, same one-time disclosure page.</summary>
    public IReadOnlyList<SyncDisclosureLine> ThirdLineLines =>
    [
        new(Localizer.GetString("Sync.Unified.Disclosure.ThirdMeta")),
        new(Localizer.GetString("Sync.Unified.Disclosure.ThirdWeak")),
        new(Localizer.GetString("Sync.Unified.Disclosure.ThirdForgotten")),
        new(Localizer.GetString("Sync.Unified.Disclosure.ThirdUnlockOnly")),
    ];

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

    partial void OnPageChanged(SyncPage value)
    {
        ErrorMessage = string.Empty;
        foreach (var name in new[]
                 {
                     nameof(IsStatusPage), nameof(IsConfigurePage),
                     nameof(IsDisclosurePage), nameof(IsJoinInitializePage),
                     nameof(IsJoinEmptyPage), nameof(IsJoinMergePage),
                     nameof(IsJoinDifferentPage), nameof(IsWipeConfirmPage),
                     nameof(IsExpiredPage), nameof(IsAlignPasswordPage),
                     nameof(IsJoinVaultPage),
                 })
        {
            OnPropertyChanged(name);
        }
    }

    partial void OnErrorMessageChanged(string value) =>
        OnPropertyChanged(nameof(HasError));

    partial void OnStatusMessageChanged(string value) =>
        OnPropertyChanged(nameof(HasStatusMessage));

    partial void OnServerUrlChanged(string value) =>
        OnPropertyChanged(nameof(IsHttpUrl));

    partial void OnWipePhraseChanged(string value) =>
        OnPropertyChanged(nameof(CanConfirmWipe));

    public async Task RefreshStatusAsync()
    {
        try
        {
            _status = await _coordinator.GetStatusAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncSettingsViewModel.RefreshStatusAsync", ex);
        }

        OnPropertyChanged(string.Empty);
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
        if (IsJoined)
        {
            if (await TryRouteToVaultJoinAsync().ConfigureAwait(true))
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
            await TryRouteToVaultJoinAsync().ConfigureAwait(true);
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

    [RelayCommand]
    private void AskDeleteSyncDevice(SyncDeviceItemViewModel item) =>
        item.ConfirmingDelete = true;

    [RelayCommand]
    private void CancelDeleteSyncDevice(SyncDeviceItemViewModel item) =>
        item.ConfirmingDelete = false;

    [RelayCommand]
    private async Task ConfirmDeleteSyncDeviceAsync(SyncDeviceItemViewModel item)
    {
        if (_unified is null || !item.CanDelete)
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Devices.Deleting");
            await _unified.DeleteSyncDeviceAsync(item.Info).ConfigureAwait(true);
            SyncDevices.Remove(item);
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
        return device.Line == SyncDeviceLine.Diary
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
                credentials, HttpAcknowledged).ConfigureAwait(true);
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
                await TryRouteToVaultJoinAsync().ConfigureAwait(true);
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
            await TryRouteToVaultJoinAsync().ConfigureAwait(true);
            return;
        }

        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Assessing");
            _assessment = await _coordinator.AssessJoinAsync()
                .ConfigureAwait(true);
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
            DisclosureAcknowledged = false;
            Page = SyncPage.Disclosure;
            return;
        }

        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Assessing");
            _assessment = await _coordinator.AssessJoinAsync().ConfigureAwait(true);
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
            _ => string.Empty,
        };
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private async Task JoinInitializeAsync()
    {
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
                && !await TryRouteToVaultJoinAsync().ConfigureAwait(true))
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

    // ---- join vault step (in-flow master-password verification) ----

    /// <summary>
    /// After a diary join / master enable: if the server also
    /// holds a vault this device has not joined, route into the
    /// master-password step instead of finishing — one switch
    /// means everything syncs, and the vault must not be left
    /// behind silently (2026-12-21 factory-reset join). Returns
    /// true when routed (caller must not fire JoinCompleted yet;
    /// confirm/skip fire it). No server vault, vault already
    /// joined, or unified sync unwired: false, flow unchanged.
    /// An assessment failure never blocks the diary join: the
    /// pending reminder is recorded and the status page offers
    /// the retry entry.
    /// </summary>
    private async Task<bool> TryRouteToVaultJoinAsync()
    {
        if (_unified is null || _vaultSync is null || !_unified.MasterEnabled)
        {
            return false;
        }

        try
        {
            if (await _vaultSync.IsEnabledAsync().ConfigureAwait(true))
            {
                await _unified.SetVaultJoinPendingAsync(false)
                    .ConfigureAwait(true);
                return false;
            }

            var assessment = await _vaultSync.AssessServerAsync()
                .ConfigureAwait(true);
            if (!assessment.HasServerVault)
            {
                await _unified.SetVaultJoinPendingAsync(false)
                    .ConfigureAwait(true);
                return false;
            }

            if (_vaultSession is not null)
            {
                await _vaultSession.InitializeAsync().ConfigureAwait(true);
                VaultJoinLocalExists = _vaultSession.HasVault;
            }
            else
            {
                VaultJoinLocalExists = false;
            }

            await _unified.SetVaultJoinPendingAsync(true).ConfigureAwait(true);
            VaultMasterPassword = string.Empty;
            ShowVaultMasterPassword = false;
            Page = SyncPage.JoinVault;
            OnPropertyChanged(nameof(ShowVaultJoinPending));
            return true;
        }
        catch (Exception ex)
        {
            CrashLog.Step(
                $"vault-join: assess skipped ({ex.GetType().Name})");
            try
            {
                await _unified.SetVaultJoinPendingAsync(true)
                    .ConfigureAwait(true);
                OnPropertyChanged(nameof(ShowVaultJoinPending));
            }
            catch (Exception)
            {
                // Reminder persistence is best-effort here; the
                // diary join outcome stands either way.
            }

            return false;
        }
    }

    [RelayCommand]
    private void ToggleShowVaultMasterPassword() =>
        ShowVaultMasterPassword = !ShowVaultMasterPassword;

    /// <summary>Status-page reminder entry: re-assess and route into the step.</summary>
    [RelayCommand]
    private async Task OpenVaultJoinAsync()
    {
        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Assessing");
            if (!await TryRouteToVaultJoinAsync().ConfigureAwait(true))
            {
                await RefreshStatusAsync().ConfigureAwait(true);
                OnPropertyChanged(nameof(ShowVaultJoinPending));
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ConfirmVaultJoinAsync()
    {
        if (_vaultSync is null || VaultJoinLocalExists
            || VaultMasterPassword.Length == 0)
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            BusyStageText = Localizer.GetString("Sync.Progress.Joining");
            var password = VaultMasterPassword;
            try
            {
                await _vaultSync.JoinAsync(password).ConfigureAwait(true);
            }
            catch (VaultSyncException ex)
            {
                // Wrong password (or meta conflict / tamper): stay
                // on the step, nothing joined, skip still offered.
                ErrorMessage = ex.Kind == VaultSyncErrorKind.WrongPassword
                    ? Localizer.GetString("Sync.JoinVault.WrongPassword")
                    : Localizer.GetFormatString(
                        "Sync.JoinVault.Failed", ex.Kind.ToString());
                return;
            }
            finally
            {
                VaultMasterPassword = string.Empty;
            }

            if (_unified is not null)
            {
                await _unified.SetVaultJoinPendingAsync(false)
                    .ConfigureAwait(true);
            }

            Page = SyncPage.Status;
            StatusMessage = Localizer.GetString("Sync.JoinVault.Done");
            _statusMessageIsCompletion = true;
            ToastRequested?.Invoke(StatusMessage);
            OnPropertyChanged(nameof(ShowVaultJoinPending));
            JoinCompleted?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// Skip for now: diary+accounting keep syncing, the pending
    /// reminder stays on the status page until the vault joins.
    /// </summary>
    [RelayCommand]
    private void SkipVaultJoin()
    {
        VaultMasterPassword = string.Empty;
        Page = SyncPage.Status;
        OnPropertyChanged(nameof(ShowVaultJoinPending));
        JoinCompleted?.Invoke(this, EventArgs.Empty);
        _ = RefreshStatusAsync();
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
        await RefreshStatusAsync().ConfigureAwait(true);
        if (result?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange)
        {
            if (_unified is not null)
            {
                // Joining is the enable act: all three lines turn
                // on and run one round (third line only if already
                // identity-verified + unlocked).
                await _unified.OnDiaryJoinedAsync(
                    _disclosureConfirmedInWizard
                    || _unified.DisclosureAcknowledged).ConfigureAwait(true);
                await RefreshStatusAsync().ConfigureAwait(true);
            }

            Page = SyncPage.Status;
            StatusMessage = OutcomeText(result);
            ToastRequested?.Invoke(StatusMessage);
            if (await TryRouteToVaultJoinAsync().ConfigureAwait(true))
            {
                return;
            }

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
                await _unified.OnDiaryJoinedAsync(
                    _disclosureConfirmedInWizard
                    || _unified.DisclosureAcknowledged).ConfigureAwait(true);
                await RefreshStatusAsync().ConfigureAwait(true);
            }

            if (await TryRouteToVaultJoinAsync().ConfigureAwait(true))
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

    private string OutcomeText(SyncResult result) => result.Outcome switch
    {
        SyncOutcome.Completed => Localizer.GetString("Sync.Outcome.Completed"),
        SyncOutcome.NoChange => Localizer.GetString("Sync.Outcome.NoChange"),
        SyncOutcome.LockedPaused => Localizer.GetFormatString(
            "Sync.Outcome.Locked", result.PendingCount),
        SyncOutcome.Deferred => Localizer.GetString("Sync.Outcome.Deferred"),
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
        }
    }
}
