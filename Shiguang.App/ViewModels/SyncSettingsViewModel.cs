using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Services;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;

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
    Conflicts,
    ConflictDetail,
    Expired,
    AlignPassword,
    FullText,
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

/// <summary>One conflict row (visual spec 10).</summary>
public sealed record SyncConflictItemViewModel(
    SyncConflictDetail Detail,
    string Title,
    string WinnerLine,
    string LoserLine,
    string TimeLine);

/// <summary>
/// Backing view-model for the WebDAV sync settings page and
/// join wizard (plan §五 B3, visual spec by 沈清和）: configure
/// + probe → disclosure gate → join four-way → status, plus
/// conflict adjudication, expired-device confirmation and
/// password alignment. All copy is localized; the disclosure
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
    private SyncJoinAssessment? _assessment;
    private SyncStatus? _status;
    private SyncConflictDetail? _selectedConflict;
    private bool _exportedForClearJoin;

    [ObservableProperty]
    private SyncPage _page = SyncPage.Status;

    [ObservableProperty]
    private bool _isBusy;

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

    // Conflict detail
    [ObservableProperty]
    private int _conflictChoice;

    [ObservableProperty]
    private string _fullText = string.Empty;

    [ObservableProperty]
    private string _fullTextTitle = string.Empty;

    public SyncSettingsViewModel(
        SyncCoordinator coordinator,
        IDiaryEncryptionSession session,
        IDiaryRepository diaryRepository,
        IDiaryTagRepository tagRepository,
        IExportFileService exportFileService,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _coordinator = coordinator;
        _session = session;
        _diaryRepository = diaryRepository;
        _tagRepository = tagRepository;
        _exportFileService = exportFileService;
        _coordinator.StateChanged += (_, _) => _ = RefreshStatusAsync();
        _session.StateChanged += (_, _) => OnPropertyChanged(string.Empty);
    }

    public event Action<string>? ToastRequested;

    public ObservableCollection<SyncConflictItemViewModel> Conflicts { get; } = [];

    public ObservableCollection<SyncExpiredItemViewModel> ExpiredItems { get; } = [];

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
    public bool IsConflictsPage => Page == SyncPage.Conflicts;
    public bool IsConflictDetailPage => Page == SyncPage.ConflictDetail;
    public bool IsExpiredPage => Page == SyncPage.Expired;
    public bool IsAlignPasswordPage => Page == SyncPage.AlignPassword;
    public bool IsFullTextPage => Page == SyncPage.FullText;

    public bool HasError => ErrorMessage.Length > 0;
    public bool HasStatusMessage => StatusMessage.Length > 0;

    // ---- status projection ----

    public bool IsConfigured => _coordinator.IsConfigured;
    public bool IsEnabled => _coordinator.IsEnabled;

    /// <summary>
    /// 「启用」only while joined-but-disabled: enabling an
    /// unjoined configuration stranded first-run users on a
    /// dead 「已同步/已上锁」 status page.
    /// </summary>
    public bool ShowEnableButton => IsConfigured && IsJoined && !IsEnabled;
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

            if (IsSyncing)
            {
                return Localizer.GetString("Sync.Status.Syncing");
            }

            return InBackoff || (_status?.PendingCount ?? 0) > 0
                ? Localizer.GetString("Sync.Status.Waiting")
                : Localizer.GetString("Sync.Status.Synced");
        }
    }

    public string PendingText => Localizer.GetFormatString(
        "Sync.Status.Pending", _status?.PendingCount ?? 0);

    public string ConflictCountText => Localizer.GetFormatString(
        "Sync.Status.Conflicts", _status?.ConflictCount ?? 0);

    public bool HasConflicts => (_status?.ConflictCount ?? 0) > 0;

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

    public bool ShowDpapiRow => OperatingSystem.IsWindows();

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

    public string NoRevokeText => Localizer.GetString("Sync.NoRevoke.Note");
    public string NoRevokeFullText => Localizer.GetString("Sync.NoRevoke.Full");

    // ---- disclosure lines (one catalogue with the DTO对账) ----

    public IReadOnlyList<SyncDisclosureLine> CiphertextLines => LinesFor(
        SyncDisclosureSection.Ciphertext);

    public IReadOnlyList<SyncDisclosureLine> PlaintextLines => LinesFor(
        SyncDisclosureSection.Plaintext);

    public IReadOnlyList<SyncDisclosureLine> RiskLines => LinesFor(
        SyncDisclosureSection.Risks);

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

    // ---- conflict detail projection ----

    public string ConflictTitleText =>
        _selectedConflict?.LoserTitle ?? Localizer.GetString("Sync.Conflict.Untitled");

    public string WinnerSummaryText => _selectedConflict?.WinnerSummary ?? string.Empty;
    public string LoserSummaryText => _selectedConflict?.LoserSummary ?? string.Empty;
    public bool ConflictIsTombstone => _selectedConflict?.IsTombstoneTerminal == true;
    public bool ConflictCanRestore => _selectedConflict?.CanRestoreLoser == true;
    public bool ConflictCanCopy => _selectedConflict?.Conflict.ObjectType
        is SyncObjectType.Entry or SyncObjectType.Template or SyncObjectType.Category;

    /// <summary>本机/对方 labels follow who authored the loser (visual spec 11).</summary>
    public string KeepLocalBodyText => Localizer.GetString("Sync.Conflict.KeepLocalBody");
    public string KeepOtherBodyText => Localizer.GetString("Sync.Conflict.KeepOtherBody");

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
                     nameof(IsConflictsPage), nameof(IsConflictDetailPage),
                     nameof(IsExpiredPage), nameof(IsAlignPasswordPage),
                     nameof(IsFullTextPage),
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

    /// <summary>Entry point when the page is shown.</summary>
    public async Task OnShownAsync()
    {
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
            var result = await _coordinator.SyncNowAsync(SyncTrigger.Manual)
                .ConfigureAwait(true);
            await HandleResultAsync(result).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task EnableAsync()
    {
        await _coordinator.SetEnabledAsync(true).ConfigureAwait(true);
        await RefreshStatusAsync().ConfigureAwait(true);
        await SyncNowAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void AskDisable() => ConfirmingDisable = true;

    [RelayCommand]
    private void CancelDisable() => ConfirmingDisable = false;

    [RelayCommand]
    private async Task ConfirmDisableAsync()
    {
        ConfirmingDisable = false;
        await _coordinator.SetEnabledAsync(false).ConfigureAwait(true);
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
        await _coordinator.ForgetServerAsync().ConfigureAwait(true);
        _assessment = null;
        await RefreshStatusAsync().ConfigureAwait(true);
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

        _assessment = await _coordinator.AssessJoinAsync().ConfigureAwait(true);
        RouteJoinAssessment();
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
        await RunBusyAsync(async () =>
        {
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
            var result = await _coordinator.WipeServerAndInitializeAsync()
                .ConfigureAwait(true);
            WipePhrase = string.Empty;
            await HandleJoinResultAsync(result).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    // ---- commands: conflicts ----

    [RelayCommand]
    private async Task OpenConflictsAsync()
    {
        await RunBusyAsync(async () =>
        {
            await LoadConflictsAsync().ConfigureAwait(true);
            Page = SyncPage.Conflicts;
        }).ConfigureAwait(true);
    }

    private async Task LoadConflictsAsync()
    {
        var details = await _coordinator.GetConflictDetailsAsync()
            .ConfigureAwait(true);
        Conflicts.Clear();
        foreach (var detail in details)
        {
            var loserDevice = detail.LoserIsThisDevice
                ? Localizer.GetString("Sync.Conflicts.ThisDevice")
                : Localizer.GetString("Sync.Conflicts.OtherDevice");
            var winnerDevice = detail.LoserIsThisDevice
                ? Localizer.GetString("Sync.Conflicts.OtherDevice")
                : Localizer.GetString("Sync.Conflicts.ThisDevice");
            Conflicts.Add(new SyncConflictItemViewModel(
                detail,
                detail.LoserTitle ?? Localizer.GetString("Sync.Conflict.Untitled"),
                detail.IsTombstoneTerminal
                    ? Localizer.GetString("Sync.Conflicts.TombstoneLine")
                    : $"{Localizer.GetString("Sync.Conflicts.Winner")} · {winnerDevice}",
                $"{Localizer.GetString("Sync.Conflicts.Loser")} · {loserDevice}",
                // DetectedHlc = max(winner, loser) edit HLC; its
                // high bits are the wall-clock millis of the
                // latest version (S3), display-only.
                Localizer.GetFormatString(
                    "Sync.Conflicts.LatestVersionTime",
                    DateTimeOffset.FromUnixTimeMilliseconds(
                            detail.Conflict.DetectedHlc >> 16)
                        .LocalDateTime.ToString("yyyy-MM-dd HH:mm"))));
        }
    }

    [RelayCommand]
    private void OpenConflict(SyncConflictItemViewModel item)
    {
        _selectedConflict = item.Detail;
        ConflictChoice = 0; // default 保留本机/当前胜出 (zero-action keeps status quo)
        Page = SyncPage.ConflictDetail;
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private async Task ViewWinnerFullTextAsync() =>
        await ViewFullTextAsync(loser: false).ConfigureAwait(true);

    [RelayCommand]
    private async Task ViewLoserFullTextAsync() =>
        await ViewFullTextAsync(loser: true).ConfigureAwait(true);

    private async Task ViewFullTextAsync(bool loser)
    {
        if (_selectedConflict is null)
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            var body = await _coordinator.GetConflictBodyAsync(
                _selectedConflict.Conflict, loser).ConfigureAwait(true);
            FullText = body ?? string.Empty;
            FullTextTitle = ConflictTitleText;
            Page = SyncPage.FullText;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void BackToConflictDetail() => Page = SyncPage.ConflictDetail;

    [RelayCommand]
    private async Task ConfirmConflictResolutionAsync()
    {
        if (_selectedConflict is null)
        {
            return;
        }

        var resolution = ConflictChoice switch
        {
            1 => SyncConflictResolution.KeepLoser,
            2 => SyncConflictResolution.SaveLoserAsCopy,
            _ => SyncConflictResolution.KeepCurrent,
        };
        await ResolveSelectedAsync(resolution).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SaveConflictAsNewAsync() =>
        await ResolveSelectedAsync(SyncConflictResolution.SaveLoserAsCopy)
            .ConfigureAwait(true);

    [RelayCommand]
    private async Task DiscardConflictAsync() =>
        await ResolveSelectedAsync(SyncConflictResolution.KeepCurrent)
            .ConfigureAwait(true);

    private async Task ResolveSelectedAsync(SyncConflictResolution resolution)
    {
        if (_selectedConflict is null)
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            var result = await _coordinator.ResolveConflictAsync(
                _selectedConflict.Conflict, resolution).ConfigureAwait(true);
            if (result?.Outcome == SyncOutcome.Completed)
            {
                StatusMessage = Localizer.GetString("Sync.Conflict.Done");
                ToastRequested?.Invoke(StatusMessage);
                _selectedConflict = null;
                await LoadConflictsAsync().ConfigureAwait(true);
                Page = SyncPage.Conflicts;
            }
            else
            {
                ErrorMessage = result?.Detail ?? string.Empty;
            }

            await RefreshStatusAsync().ConfigureAwait(true);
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
            var keep = ExpiredItems.Where(i => !i.ToRecycleBin)
                .Select(i => (i.ObjectType, i.ObjectId)).ToList();
            var discard = ExpiredItems.Where(i => i.ToRecycleBin)
                .Select(i => (i.ObjectType, i.ObjectId)).ToList();
            await _coordinator.ResolveExpiredAsync(keep, discard)
                .ConfigureAwait(true);
            Page = SyncPage.Status;
            await RefreshStatusAsync().ConfigureAwait(true);
            await HandleResultAsync(_coordinator.LastResult).ConfigureAwait(true);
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
        await RefreshStatusAsync().ConfigureAwait(true);
        if (result?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange)
        {
            Page = SyncPage.Status;
            StatusMessage = OutcomeText(result);
            ToastRequested?.Invoke(StatusMessage);
            return;
        }

        if (result?.Outcome == SyncOutcome.ExpiredDevice)
        {
            await LoadExpiredAsync().ConfigureAwait(true);
            Page = SyncPage.Expired;
            return;
        }

        ErrorMessage = result is null ? string.Empty : OutcomeText(result);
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

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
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
        }
    }
}
