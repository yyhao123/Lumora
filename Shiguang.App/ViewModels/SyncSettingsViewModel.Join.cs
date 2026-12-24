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

// The unified wizard owns the verification UI. Only the vault
// coordinator receives its password. Diary sync sees no vault material.
public sealed partial class SyncSettingsViewModel
{
    private readonly VaultSyncCoordinator? _vaultSync;
    private readonly IVaultSession? _vaultSession;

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
                PostToUiThread(RefreshStatusFromEvent);
        }
        _coordinator.StateChanged += (_, _) =>
            PostToUiThread(RefreshStatusFromEvent);
        _session.StateChanged += (_, _) =>
            PostToUiThread(RefreshStatusFromEvent);
    }

    public bool IsJoinVaultPage => Page == SyncPage.JoinVault;

    /// <summary>
    /// Status-page reminder: server vault not yet joined on this
    /// device. Shown only while the master switch is on — with
    /// sync off there is nothing to remind about.
    /// </summary>
    public bool ShowVaultJoinPending =>
        _unified?.VaultJoinPending == true && IsEnabled;

    partial void OnPageChanged(SyncPage value)
    {
        if (value == SyncPage.Disclosure)
        {
            CrashLog.Step("join-diag enter-disclosure");
            StartUiHeartbeat();
        }
        else
        {
            StopUiHeartbeatIfIdle();
            RunDeferredStatusRefresh();
        }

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
    private async Task<bool> TryContinueJoinAsync(
        UnifiedSyncCoordinator.JoinDiscovery? discovery = null)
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

            if (discovery?.Failed == true)
            {
                await _unified.SetVaultJoinPendingAsync(true).ConfigureAwait(true);
                return false;
            }

            var hasServerVault = discovery?.HasServerVault
                ?? (await _vaultSync.AssessServerAsync().ConfigureAwait(true)).HasServerVault;
            if (!hasServerVault)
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
            if (!await TryContinueJoinAsync().ConfigureAwait(true))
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
            StatusMessage = IsPartial ? PartialDetailText : Localizer.GetString("Sync.JoinVault.Done");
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
}
