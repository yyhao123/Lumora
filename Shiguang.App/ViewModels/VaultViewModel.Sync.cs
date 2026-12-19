using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;
using Shiguang.Core.VaultSync;

namespace Shiguang.App.ViewModels;

/// <summary>One conflict-inbox row (titles decrypted in-memory only, while unlocked).</summary>
public sealed record VaultSyncConflictItem(
    string ConflictId, string Title, string Description, bool IsDeleteVsEdit);

/// <summary>One meta candidate for join / destroy-join / conflict adjudication.</summary>
public sealed record VaultSyncMetaCandidateItem(
    string MetaHash, string Label, bool IsMine = false);

/// <summary>
/// Vault WebDAV sync presentation (P1): independent opt-in with
/// disclosure + master-password re-entry + weak-password strong
/// warning, foreign-vault hard refusal with keep-local /
/// destroy-and-join options, conflict inbox, concurrent
/// master-password-change adjudication, new-device join on the
/// create page. All copy is localized; disclosure lines come from
/// <see cref="VaultSyncDisclosure"/> so text and wire format stay
/// in lockstep.
/// </summary>
public sealed partial class VaultViewModel
{
    [ObservableProperty]
    private bool _syncEnabled;

    [ObservableProperty]
    private bool _syncConfigured;

    /// <summary>Master switch on and unified disclosure satisfied for the vault line.</summary>
    [ObservableProperty]
    private bool _vaultLineAllowed;

    [ObservableProperty]
    private bool _masterSyncOn;

    /// <summary>
    /// First vault join under the master switch still needs
    /// master-password identity verification — that button is
    /// verification, not a per-line switch.
    /// </summary>
    public bool ShowVerifyJoinButton => !SyncEnabled && VaultLineAllowed;

    partial void OnSyncEnabledChanged(bool value) =>
        OnPropertyChanged(nameof(ShowVerifyJoinButton));

    partial void OnVaultLineAllowedChanged(bool value) =>
        OnPropertyChanged(nameof(ShowVerifyJoinButton));

    [ObservableProperty]
    private string _syncStatusText = string.Empty;

    [ObservableProperty]
    private string _syncErrorText = string.Empty;

    [ObservableProperty]
    private bool _showEnableSyncPanel;

    [ObservableProperty]
    private string _enableSyncPassword = string.Empty;

    [ObservableProperty]
    private bool _showEnableSyncPassword;

    [ObservableProperty]
    private bool _showForeignVaultPanel;

    [ObservableProperty]
    private bool _confirmDestroyLocal;

    [ObservableProperty]
    private string _destroyJoinPassword = string.Empty;

    [ObservableProperty]
    private bool _showDestroyJoinPassword;

    [ObservableProperty]
    private string _destroyLocalPassword = string.Empty;

    [ObservableProperty]
    private bool _showDestroyLocalPassword;

    [ObservableProperty]
    private bool _metaConflictVisible;

    [ObservableProperty]
    private bool _deviceCollisionVisible;

    [ObservableProperty]
    private bool _joinAvailable;

    [ObservableProperty]
    private string _joinPassword = string.Empty;

    [ObservableProperty]
    private bool _showJoinPassword;

    public ObservableCollection<VaultSyncConflictItem> SyncConflicts { get; } = [];

    public ObservableCollection<VaultSyncMetaCandidateItem> JoinMetaCandidates { get; } = [];

    /// <summary>All adjudicable meta candidates during a conflict (mine first, M5).</summary>
    public ObservableCollection<VaultSyncMetaCandidateItem> MetaConflictCandidates { get; } = [];

    /// <summary>Ambiguous server meta candidates for destroy-and-join (M5).</summary>
    public ObservableCollection<VaultSyncMetaCandidateItem> DestroyMetaCandidates { get; } = [];

    public bool HasSyncConflicts => SyncConflicts.Count > 0;

    public bool HasJoinMetaCandidates => JoinMetaCandidates.Count > 0;

    public bool HasDestroyMetaCandidates => DestroyMetaCandidates.Count > 0;

    public IReadOnlyList<string> SyncDisclosureLines =>
        VaultSyncDisclosure.Items
            .Select(item => Localizer.GetString(item.ResourceKey))
            .ToList();

    /// <summary>Strong warning only — a weak master password never hard-blocks enabling.</summary>
    public bool EnableSyncWeakWarning =>
        EnableSyncPassword.Length > 0
        && VaultSyncCrypto.IsWeakMasterPassword(EnableSyncPassword);

    partial void OnEnableSyncPasswordChanged(string value) =>
        OnPropertyChanged(nameof(EnableSyncWeakWarning));

    private void OnSyncCoordinatorStateChanged(object? sender, EventArgs e) =>
        PostToUi(() => _ = RefreshSyncStateAsync());

    private void OnSyncLocalDataChanged(object? sender, EventArgs e) =>
        PostToUi(() =>
        {
            if (_session.IsUnlocked && Page == VaultPage.List)
            {
                _ = LoadEntriesAsync();
            }
        });

    private void WipeSyncUiState()
    {
        EnableSyncPassword = string.Empty;
        DestroyJoinPassword = string.Empty;
        DestroyLocalPassword = string.Empty;
        JoinPassword = string.Empty;
        ShowEnableSyncPanel = false;
        ShowForeignVaultPanel = false;
        ConfirmDestroyLocal = false;
        MetaConflictVisible = false;
        DeviceCollisionVisible = false;
        SyncConflicts.Clear();
        JoinMetaCandidates.Clear();
        MetaConflictCandidates.Clear();
        DestroyMetaCandidates.Clear();
        OnPropertyChanged(nameof(HasSyncConflicts));
        OnPropertyChanged(nameof(HasJoinMetaCandidates));
        OnPropertyChanged(nameof(HasDestroyMetaCandidates));
    }

    public async Task RefreshSyncStateAsync()
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        try
        {
            SyncConfigured = await _syncCoordinator.IsConfiguredAsync();
            if (_unifiedSync is not null)
            {
                var unified = await _unifiedSync.RefreshAsync();
                MasterSyncOn = unified.MasterEnabled;
                VaultLineAllowed = unified.IsLineAllowed(
                    Shiguang.Core.Sync.SyncLine.Vault);
            }
            else
            {
                MasterSyncOn = true;
                VaultLineAllowed = true;
            }
            var state = await _syncCoordinator.LoadStateAsync();
            SyncEnabled = state.Enabled;
            MetaConflictVisible =
                state.Get(VaultSyncKeys.PendingMetaJson) is not null;
            MetaConflictCandidates.Clear();
            var localMeta = MetaConflictVisible && _session.IsUnlocked
                ? await _repository.GetMetaAsync()
                : null;
            if (localMeta is not null)
            {
                // Mine first, then every persisted remote candidate
                // (M5 — three-way changes list all options).
                MetaConflictCandidates.Add(new VaultSyncMetaCandidateItem(
                    VaultSyncCrypto.ComputeMetaHash(
                        VaultMetaDto.FromRecord(localMeta)),
                    Localizer.GetString("VaultSync.MetaConflict.KeepMine"),
                    IsMine: true));
                foreach (var candidate in VaultSyncPendingMeta.Candidates(state))
                {
                    MetaConflictCandidates.Add(new VaultSyncMetaCandidateItem(
                        VaultSyncCrypto.ComputeMetaHash(candidate),
                        Localizer.GetFormatString(
                            "VaultSync.Join.Candidate",
                            candidate.UpdatedAt.ToLocalTime()
                                .ToString("yyyy-MM-dd HH:mm"))));
                }
            }
            DeviceCollisionVisible =
                _syncCoordinator.LastError?.Kind == VaultSyncErrorKind.DeviceIdCollision;

            SyncConflicts.Clear();
            if (_session.IsUnlocked)
            {
                foreach (var conflict in state.Conflicts
                             .Where(c => c.State == VaultConflictState.Unresolved)
                             .OrderByDescending(c => c.DetectedLogicalClock))
                {
                    SyncConflicts.Add(BuildConflictItem(conflict, state));
                }
            }

            OnPropertyChanged(nameof(HasSyncConflicts));

            if (!_session.HasVault && SyncConfigured && VaultLineAllowed)
            {
                var assessment = await _syncCoordinator.AssessServerAsync();
                JoinAvailable = assessment.HasServerVault;
            }
            else
            {
                JoinAvailable = false;
            }

            SyncStatusText = BuildSyncStatusText(state);
            SyncErrorText = _syncCoordinator.LastError is { } error
                ? Localizer.GetString(ErrorKey(error.Kind))
                : string.Empty;
        }
        catch (VaultSyncException ex)
        {
            SyncErrorText = Localizer.GetString(ErrorKey(ex.Kind));
        }
        catch (Exception)
        {
            // Status refresh must never take the vault page down.
        }
    }

    private string BuildSyncStatusText(VaultSyncLocalState state)
    {
        if (!SyncConfigured)
        {
            return Localizer.GetString("VaultSync.Status.NotConfigured");
        }

        if (!SyncEnabled)
        {
            return Localizer.GetString(
                !MasterSyncOn
                    ? "VaultSync.Status.MasterOff"
                    : !VaultLineAllowed
                        ? "VaultSync.Status.DisclosurePending"
                        : "VaultSync.Status.VerifyNeeded");
        }

        if (_syncCoordinator?.IsSyncing == true)
        {
            return Localizer.GetString("VaultSync.Status.Syncing");
        }

        var lastSync = state.Get(VaultSyncKeys.LastSyncAtUtc);
        return lastSync is not null
               && DateTimeOffset.TryParse(lastSync, out var parsed)
            ? Localizer.GetFormatString(
                "VaultSync.Status.LastSync",
                parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
            : Localizer.GetString("VaultSync.Status.Enabled");
    }

    private VaultSyncConflictItem BuildConflictItem(
        VaultConflictDto conflict, VaultSyncLocalState state)
    {
        var winner = state.EntryStates.FirstOrDefault(v => v.EntryId == conflict.EntryId);
        var title = EntryTitle(winner) ?? EntryTitle(conflict.Loser)
            ?? Localizer.GetString("VaultSync.Conflict.Untitled");
        var description = conflict.Kind == VaultConflictKind.DeleteVsEdit
            ? Localizer.GetString("VaultSync.Conflict.DeleteVsEdit")
            : Localizer.GetString("VaultSync.Conflict.ConcurrentEdit");
        return new VaultSyncConflictItem(
            conflict.ConflictId, title, description,
            conflict.Kind == VaultConflictKind.DeleteVsEdit);
    }

    private string? EntryTitle(VaultEntryVersionDto? version)
    {
        if (version is null || version.Deleted || version.CipherBlob.Length == 0)
        {
            return null;
        }

        try
        {
            var plaintext = _session.DecryptPayload(version.CipherBlob);
            return version.EntryType == VaultEntryTypes.SshHost
                ? SshHostEntryPayload.Deserialize(plaintext).Name
                : PasswordEntryPayload.Deserialize(plaintext).Title;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string ErrorKey(VaultSyncErrorKind kind) => kind switch
    {
        VaultSyncErrorKind.NotConfigured => "VaultSync.Error.NotConfigured",
        VaultSyncErrorKind.Locked => "VaultSync.Error.Locked",
        VaultSyncErrorKind.Disabled => "VaultSync.Error.Disabled",
        VaultSyncErrorKind.ForeignVault => "VaultSync.Error.ForeignVault",
        VaultSyncErrorKind.NoServerVault => "VaultSync.Error.NoServerVault",
        VaultSyncErrorKind.Tampered => "VaultSync.Error.Tampered",
        VaultSyncErrorKind.Rollback => "VaultSync.Error.Rollback",
        VaultSyncErrorKind.KdfOutOfBounds => "VaultSync.Error.KdfOutOfBounds",
        VaultSyncErrorKind.WrongPassword => "VaultSync.Error.WrongPassword",
        VaultSyncErrorKind.MetaConflict => "VaultSync.Error.MetaConflict",
        VaultSyncErrorKind.DeviceIdCollision => "VaultSync.Error.DeviceIdCollision",
        VaultSyncErrorKind.LocalChanged => "VaultSync.Error.LocalChanged",
        _ => "VaultSync.Error.Transport",
    };

    private async Task RunSyncOperationAsync(Func<Task<VaultSyncResult>> operation)
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        IsBusy = true;
        SyncErrorText = string.Empty;
        try
        {
            var result = await operation();
            if (result.MetaConflict)
            {
                MetaConflictVisible = true;
            }

            await LoadEntriesAsync();
            ToastRequested?.Invoke(Localizer.GetString("VaultSync.Done"));
        }
        catch (VaultSyncException ex)
        {
            SyncErrorText = Localizer.GetString(ErrorKey(ex.Kind));
            if (ex.Kind == VaultSyncErrorKind.ForeignVault && _session.HasVault)
            {
                ShowForeignVaultPanel = true;
                ShowEnableSyncPanel = false;
            }

            if (ex.Kind == VaultSyncErrorKind.DeviceIdCollision)
            {
                DeviceCollisionVisible = true;
            }

            if (ex.Kind == VaultSyncErrorKind.MetaConflict && !_session.HasVault)
            {
                await LoadJoinMetaCandidatesAsync();
            }

            if (ex.Kind == VaultSyncErrorKind.MetaConflict && ShowForeignVaultPanel)
            {
                // M5: destroy-and-join gets the same candidate
                // choice entry as join — never a silent pick.
                await LoadDestroyMetaCandidatesAsync();
            }
        }
        finally
        {
            IsBusy = false;
            await RefreshSyncStateAsync();
        }
    }

    private async Task LoadJoinMetaCandidatesAsync()
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        try
        {
            var assessment = await _syncCoordinator.AssessServerAsync();
            JoinMetaCandidates.Clear();
            foreach (var candidate in assessment.MetaCandidates)
            {
                JoinMetaCandidates.Add(new VaultSyncMetaCandidateItem(
                    VaultSyncCrypto.ComputeMetaHash(candidate),
                    Localizer.GetFormatString(
                        "VaultSync.Join.Candidate",
                        candidate.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))));
            }

            OnPropertyChanged(nameof(HasJoinMetaCandidates));
        }
        catch (Exception)
        {
            // The error text already explains the situation.
        }
    }

    private async Task LoadDestroyMetaCandidatesAsync()
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        try
        {
            var assessment = await _syncCoordinator.AssessServerAsync();
            DestroyMetaCandidates.Clear();
            foreach (var candidate in assessment.MetaCandidates)
            {
                DestroyMetaCandidates.Add(new VaultSyncMetaCandidateItem(
                    VaultSyncCrypto.ComputeMetaHash(candidate),
                    Localizer.GetFormatString(
                        "VaultSync.Join.Candidate",
                        candidate.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))));
            }

            OnPropertyChanged(nameof(HasDestroyMetaCandidates));
        }
        catch (Exception)
        {
            // The error text already explains the situation.
        }
    }

    // ---- commands ----

    [RelayCommand]
    private void OpenEnableSync()
    {
        EnableSyncPassword = string.Empty;
        ShowEnableSyncPanel = true;
        OnPropertyChanged(nameof(SyncDisclosureLines));
    }

    [RelayCommand]
    private void CancelEnableSync()
    {
        EnableSyncPassword = string.Empty;
        ShowEnableSyncPanel = false;
    }

    [RelayCommand]
    private async Task ConfirmEnableSyncAsync()
    {
        if (_syncCoordinator is null || EnableSyncPassword.Length == 0)
        {
            return;
        }

        var password = EnableSyncPassword;
        await RunSyncOperationAsync(() => _syncCoordinator.EnableAsync(password));
        EnableSyncPassword = string.Empty;
        if (SyncEnabled)
        {
            ShowEnableSyncPanel = false;
        }
    }

    [RelayCommand]
    private void OpenSyncCenter() =>
        SyncCenterRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task SyncNowManualAsync()
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        await RunSyncOperationAsync(() => _syncCoordinator.SyncNowAsync());
    }

    [RelayCommand]
    private void KeepLocalOnly()
    {
        // 保留本地不开同步：the foreign-vault refusal stands.
        ShowForeignVaultPanel = false;
        ConfirmDestroyLocal = false;
        DestroyJoinPassword = string.Empty;
        DestroyLocalPassword = string.Empty;
        DestroyMetaCandidates.Clear();
        OnPropertyChanged(nameof(HasDestroyMetaCandidates));
    }

    [RelayCommand]
    private async Task DestroyLocalAndJoinAsync() =>
        await DestroyLocalAndJoinCoreAsync(chosenMetaHash: null);

    [RelayCommand]
    private async Task DestroyWithCandidateAsync(VaultSyncMetaCandidateItem? item)
    {
        if (item is null)
        {
            return;
        }

        await DestroyLocalAndJoinCoreAsync(item.MetaHash);
    }

    private async Task DestroyLocalAndJoinCoreAsync(string? chosenMetaHash)
    {
        if (_syncCoordinator is null || !ConfirmDestroyLocal
            || DestroyJoinPassword.Length == 0
            || DestroyLocalPassword.Length == 0)
        {
            return;
        }

        var password = DestroyJoinPassword;
        var localPassword = DestroyLocalPassword;
        await RunSyncOperationAsync(
            () => _syncCoordinator.DestroyLocalAndJoinAsync(
                password, localPassword, chosenMetaHash));
        DestroyJoinPassword = string.Empty;
        DestroyLocalPassword = string.Empty;
        ConfirmDestroyLocal = false;
        if (_session.IsUnlocked && _syncCoordinator.LastError is null)
        {
            ShowForeignVaultPanel = false;
            DestroyMetaCandidates.Clear();
            OnPropertyChanged(nameof(HasDestroyMetaCandidates));
            Page = VaultPage.List;
            StartCountdown();
            RefreshEntryCard();
        }
    }

    [RelayCommand]
    private async Task ResolveConflictKeepWinnerAsync(VaultSyncConflictItem? item)
    {
        if (_syncCoordinator is null || item is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _syncCoordinator.ResolveConflictAsync(item.ConflictId, keepLoser: false);
            await LoadEntriesAsync();
        }
        catch (VaultSyncException ex)
        {
            SyncErrorText = Localizer.GetString(ErrorKey(ex.Kind));
        }
        finally
        {
            IsBusy = false;
            await RefreshSyncStateAsync();
        }
    }

    [RelayCommand]
    private async Task ResolveConflictKeepLoserAsync(VaultSyncConflictItem? item)
    {
        if (_syncCoordinator is null || item is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _syncCoordinator.ResolveConflictAsync(item.ConflictId, keepLoser: true);
            await LoadEntriesAsync();
        }
        catch (VaultSyncException ex)
        {
            SyncErrorText = Localizer.GetString(ErrorKey(ex.Kind));
        }
        finally
        {
            IsBusy = false;
            await RefreshSyncStateAsync();
        }
    }

    [RelayCommand]
    private async Task ResolveMetaCandidateAsync(VaultSyncMetaCandidateItem? item)
    {
        if (_syncCoordinator is null || item is null)
        {
            return;
        }

        await RunSyncOperationAsync(
            () => _syncCoordinator.ResolveMetaConflictAsync(item.MetaHash));
        if (!item.IsMine)
        {
            ToastRequested?.Invoke(Localizer.GetString("VaultSync.MetaAdopted"));
        }
    }

    [RelayCommand]
    private async Task ResetDeviceIdentityAsync()
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        await _syncCoordinator.ResetDeviceIdentityAsync();
        DeviceCollisionVisible = false;
        await RunSyncOperationAsync(() => _syncCoordinator.SyncNowAsync());
    }

    [RelayCommand]
    private async Task JoinFromServerAsync()
    {
        if (_syncCoordinator is null || JoinPassword.Length == 0)
        {
            return;
        }

        var password = JoinPassword;
        await RunSyncOperationAsync(() => _syncCoordinator.JoinAsync(password));
        JoinPassword = string.Empty;
        if (_session.IsUnlocked)
        {
            Page = VaultPage.List;
            StartCountdown();
            RefreshEntryCard();
        }
    }

    [RelayCommand]
    private async Task JoinWithCandidateAsync(VaultSyncMetaCandidateItem? item)
    {
        if (_syncCoordinator is null || item is null || JoinPassword.Length == 0)
        {
            return;
        }

        var password = JoinPassword;
        await RunSyncOperationAsync(
            () => _syncCoordinator.JoinAsync(password, item.MetaHash));
        JoinPassword = string.Empty;
        JoinMetaCandidates.Clear();
        OnPropertyChanged(nameof(HasJoinMetaCandidates));
        if (_session.IsUnlocked)
        {
            Page = VaultPage.List;
            StartCountdown();
            RefreshEntryCard();
        }
    }
}
