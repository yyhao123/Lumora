using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B3, the terminal page's state machine: connect outcomes
/// land in the right states, the TOFU decision is routed (confirm →
/// accept-and-reconnect, reject → nothing stored, nothing connected),
/// and the two plan rulings that shape this class hold — D1 (a vault
/// lock mid-session leaves the session alone and only gates the
/// reconnect; terminal use never counts as vault activity) and D5
/// (reconnect goes back to the connection service with just the entry
/// id, so the credential is re-taken from the vault).
/// </summary>
public sealed class SshTerminalViewModelTests
{
    private const string FingerprintA = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string FingerprintB = "SHA256:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    // ---------- Fakes ----------

    private sealed class FakeVaultSession : IVaultSession
    {
        public bool HasVault { get; set; } = true;

        public bool IsUnlocked { get; set; } = true;

        public UnlockThrottle Throttle { get; } = new();

        public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

        public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

        public DateTimeOffset? LastActivityAt => null;

        public int TouchCount { get; private set; }

        public event EventHandler? StateChanged;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<VaultUnlockResult> UnlockAsync(string masterPassword, CancellationToken cancellationToken = default)
        {
            IsUnlocked = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(VaultUnlockResult.Success);
        }

        public TimeSpan UnlockWaitRemaining(DateTimeOffset now) => TimeSpan.Zero;

        public Task<bool> ChangeMasterPasswordAsync(
            string currentMasterPassword,
            string newMasterPassword,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public void Lock()
        {
            IsUnlocked = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Unlock()
        {
            IsUnlocked = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Touch(DateTimeOffset? now = null) => TouchCount++;

        public bool CheckAutoLock(DateTimeOffset now) => false;

        public void NotifyBackgrounded(DateTimeOffset now)
        {
        }

        public bool CheckForegrounded(DateTimeOffset now) => false;

        public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();

        public byte[] DecryptPayload(ReadOnlySpan<byte> blob) => blob.ToArray();
    }

    private sealed class FakeKeyboardService : ISoftKeyboardService
    {
        public bool CanShowKeyboard => false;

        public void ShowKeyboard()
        {
        }

        public void HideKeyboard()
        {
        }
    }

    private sealed class FakeConnectionService : ISshConnectionService
    {
        public Queue<SshSessionOutcome> ConnectOutcomes { get; } = new();

        public Queue<SshSessionOutcome> AcceptOutcomes { get; } = new();

        public List<Guid> ConnectCalls { get; } = [];

        public List<SshHostKeyChallenge> AcceptCalls { get; } = [];

        public Task<SshSessionOutcome> ConnectAsync(
            Guid entryId, int columns, int rows, CancellationToken cancellationToken = default)
        {
            ConnectCalls.Add(entryId);
            return Task.FromResult(ConnectOutcomes.Dequeue());
        }

        public Task<SshSessionOutcome> AcceptTrustAndConnectAsync(
            SshHostKeyChallenge challenge, int columns, int rows, CancellationToken cancellationToken = default)
        {
            AcceptCalls.Add(challenge);
            return Task.FromResult(AcceptOutcomes.Dequeue());
        }
    }

    private sealed class Fixture
    {
        public FakeVaultSession VaultSession { get; } = new();

        public FakeConnectionService ConnectionService { get; } = new();

        public SshConnectionServiceTests.FakeShellConnection Shell { get; } = new();

        public SshTerminalViewModel ViewModel => new(ConnectionService, VaultSession, new FakeKeyboardService());

        public SshSession NewSession(Guid entryId) => new(
            entryId,
            "Orange Pi 家里",
            "leon@10.0.0.29:22",
            "password",
            "SSH-2.0-OpenSSH_9.6",
            FingerprintA,
            Shell);

        public SshHostItemViewModel HostItem(Guid entryId) => new(
            entryId,
            new SshHostEntryPayload
            {
                Name = "Orange Pi 家里",
                Host = "10.0.0.29",
                Port = 22,
                Username = "leon",
                AuthMethod = SshAuthMethod.Password,
                Password = "host-secret",
            },
            DateTimeOffset.UtcNow);
    }

    /// <summary>Session/vault events reach the view-model through
    /// its captured synchronization context, so after poking a fake
    /// the test yields until the posted transition lands instead of
    /// asserting against a queue that has not been pumped yet.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    // ---------- Tests ----------

    [Fact]
    public async Task Connect_HappyPath_ConnectedState_AndSessionStartedRaised()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();
        var viewModel = fixture.ViewModel;
        ISshShellConnection? startedWith = null;
        viewModel.SessionStarted += connection => startedWith = connection;
        fixture.ConnectionService.ConnectOutcomes.Enqueue(
            new SshSessionConnected(fixture.NewSession(entryId)));

        await viewModel.ConnectAsync(fixture.HostItem(entryId));

        Assert.Equal(SshTerminalState.Connected, viewModel.State);
        Assert.True(viewModel.IsConnected);
        Assert.Same(fixture.Shell, startedWith);
        Assert.Equal("已连接", viewModel.StatusText);
        Assert.Contains("OpenSSH_9.6", viewModel.SessionMetaText);
        Assert.Equal([entryId], fixture.ConnectionService.ConnectCalls);
    }

    [Fact]
    public async Task Connect_UnknownKey_ShowsChallenge_ConfirmAcceptsAndConnects()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();
        var viewModel = fixture.ViewModel;
        var challenge = new SshHostKeyChallenge(
            entryId, "10.0.0.29", 22, "ssh-ed25519", FingerprintA, SshHostKeyCheck.Unknown, null);
        fixture.ConnectionService.ConnectOutcomes.Enqueue(new SshSessionTrustRequired(challenge));
        fixture.ConnectionService.AcceptOutcomes.Enqueue(
            new SshSessionConnected(fixture.NewSession(entryId)));

        await viewModel.ConnectAsync(fixture.HostItem(entryId));

        Assert.Equal(SshTerminalState.TrustRequired, viewModel.State);
        Assert.False(viewModel.ChallengeIsChanged);
        Assert.Equal(FingerprintA, viewModel.ChallengeFingerprint);
        Assert.Equal("10.0.0.29:22", viewModel.ChallengeHostText);

        await viewModel.ConfirmTrustCommand.ExecuteAsync(null);

        Assert.Equal([challenge], fixture.ConnectionService.AcceptCalls);
        Assert.Equal(SshTerminalState.Connected, viewModel.State);
    }

    [Fact]
    public async Task Connect_ChangedKey_ShowsOldKeyEvidence_RejectStoresNothing()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();
        var viewModel = fixture.ViewModel;
        var oldFirstSeen = new DateTimeOffset(2026, 9, 1, 10, 30, 0, TimeSpan.Zero);
        var existing = new SshKnownHostRecord
        {
            Host = "10.0.0.29",
            Port = 22,
            KeyType = "ssh-ed25519",
            FingerprintSha256 = FingerprintB,
            FirstSeenAt = oldFirstSeen,
            LastSeenAt = oldFirstSeen,
        };
        var challenge = new SshHostKeyChallenge(
            entryId, "10.0.0.29", 22, "ssh-ed25519", FingerprintA, SshHostKeyCheck.Changed, existing);
        fixture.ConnectionService.ConnectOutcomes.Enqueue(new SshSessionTrustRequired(challenge));

        await viewModel.ConnectAsync(fixture.HostItem(entryId));

        Assert.Equal(SshTerminalState.TrustRequired, viewModel.State);
        Assert.True(viewModel.ChallengeIsChanged);
        Assert.Equal(FingerprintB, viewModel.ChallengeOldFingerprint);
        Assert.Equal(UiFormat.DateTime(LocalizationService.Instance, oldFirstSeen), viewModel.ChallengeOldFirstSeenText);
        Assert.Equal(FingerprintA, viewModel.ChallengeFingerprint);

        viewModel.RejectTrustCommand.Execute(null);

        // Rejection is a pure drop: no accept call, no session, and
        // the state says plainly that nothing was connected.
        Assert.Empty(fixture.ConnectionService.AcceptCalls);
        Assert.Equal(SshTerminalState.Failed, viewModel.State);
        Assert.Contains("未信任", viewModel.ErrorHeadline);
    }

    [Fact]
    public async Task Connect_Failure_ShowsChineseHeadline_AndKeepsRawTraceInDiagnosticsOnly()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();
        var viewModel = fixture.ViewModel;
        var failure = new SshConnectException(
            SshFailureKind.Authentication,
            "Permission denied (password,publickey).",
            [new SshAttemptRecord("password", SshFailureKind.Authentication,
                "Renci.SshNet.Common.SshAuthenticationException", "Permission denied (password,publickey).")],
            ["password", "publickey"],
            "SSH-2.0-OpenSSH_9.6");
        fixture.ConnectionService.ConnectOutcomes.Enqueue(new SshSessionFailed(failure));

        await viewModel.ConnectAsync(fixture.HostItem(entryId));

        Assert.Equal(SshTerminalState.Failed, viewModel.State);
        Assert.Contains("服务器拒绝了登录", viewModel.ErrorHeadline);
        Assert.DoesNotContain("SshAuthenticationException", viewModel.ErrorHeadline);
        Assert.Contains("SshAuthenticationException", viewModel.ErrorDetail);
    }

    [Fact]
    public async Task Connect_VaultLockedOutcome_AndPrivateKeyOutcome_LandInTheirStates()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();

        var lockedViewModel = fixture.ViewModel;
        fixture.ConnectionService.ConnectOutcomes.Enqueue(new SshSessionVaultLocked());
        await lockedViewModel.ConnectAsync(fixture.HostItem(entryId));
        Assert.Equal(SshTerminalState.VaultLocked, lockedViewModel.State);
        Assert.True(lockedViewModel.IsVaultLockedState);

        // B4: a private-key parse failure lands in Failed with the
        // classification's own actionable copy (wrong passphrase here)
        // — not a generic failure, and no exception type names.
        var keyViewModel = fixture.ViewModel;
        fixture.ConnectionService.ConnectOutcomes.Enqueue(
            new SshSessionPrivateKeyError(SshPrivateKeyError.WrongPassphrase));
        await keyViewModel.ConnectAsync(fixture.HostItem(entryId));
        Assert.Equal(SshTerminalState.Failed, keyViewModel.State);
        Assert.Contains("私钥口令不正确", keyViewModel.ErrorHeadline);
        Assert.DoesNotContain("Exception", keyViewModel.ErrorHeadline);
    }

    [Fact]
    public async Task Disconnect_ThenReconnect_GoesBackToTheServiceWithJustTheEntryId()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();
        var viewModel = fixture.ViewModel;
        var endedRaised = false;
        viewModel.SessionEnded += () => endedRaised = true;
        fixture.ConnectionService.ConnectOutcomes.Enqueue(
            new SshSessionConnected(fixture.NewSession(entryId)));
        await viewModel.ConnectAsync(fixture.HostItem(entryId));

        // The shell dies on its own (network drop): the session's
        // watcher reports it and the page lands in Disconnected.
        fixture.Shell.End();
        await WaitUntilAsync(() => viewModel.State == SshTerminalState.Disconnected);
        Assert.Equal(SshTerminalState.Disconnected, viewModel.State);
        Assert.True(endedRaised);
        Assert.True(viewModel.CanReconnect);

        // D5: reconnect is a fresh service call with the entry id —
        // the view-model holds no credential to replay.
        fixture.ConnectionService.ConnectOutcomes.Enqueue(
            new SshSessionConnected(fixture.NewSession(entryId)));
        await viewModel.ReconnectCommand.ExecuteAsync(null);

        Assert.Equal(SshTerminalState.Connected, viewModel.State);
        Assert.Equal([entryId, entryId], fixture.ConnectionService.ConnectCalls);
    }

    [Fact]
    public async Task VaultLockMidSession_SessionSurvives_ReconnectIsGatedUntilUnlock()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();
        var viewModel = fixture.ViewModel;
        fixture.ConnectionService.ConnectOutcomes.Enqueue(
            new SshSessionConnected(fixture.NewSession(entryId)));
        await viewModel.ConnectAsync(fixture.HostItem(entryId));
        Assert.Equal(SshTerminalState.Connected, viewModel.State);

        // D1: the vault auto-locks while the user is in the terminal.
        // The established session must NOT be torn down.
        fixture.VaultSession.Lock();
        await WaitUntilAsync(() => viewModel.IsVaultLocked);
        Assert.True(viewModel.IsVaultLocked);
        Assert.Equal(SshTerminalState.Connected, viewModel.State);
        Assert.True(fixture.Shell.IsConnected);

        // The shell then dies. Reconnect while locked is refused
        // locally — the service is never even asked.
        fixture.Shell.End();
        await WaitUntilAsync(() => viewModel.State == SshTerminalState.Disconnected);
        Assert.Equal(SshTerminalState.Disconnected, viewModel.State);
        await viewModel.ReconnectCommand.ExecuteAsync(null);
        Assert.Equal(SshTerminalState.VaultLocked, viewModel.State);
        Assert.Single(fixture.ConnectionService.ConnectCalls);

        // Unlock, and the same reconnect goes through.
        fixture.VaultSession.Unlock();
        await WaitUntilAsync(() => !viewModel.IsVaultLocked);
        Assert.False(viewModel.IsVaultLocked);
        fixture.ConnectionService.ConnectOutcomes.Enqueue(
            new SshSessionConnected(fixture.NewSession(entryId)));
        await viewModel.ReconnectCommand.ExecuteAsync(null);
        Assert.Equal(SshTerminalState.Connected, viewModel.State);
        Assert.Equal(2, fixture.ConnectionService.ConnectCalls.Count);
    }

    [Fact]
    public async Task TerminalUse_NeverCountsAsVaultActivity()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();
        var viewModel = fixture.ViewModel;
        fixture.ConnectionService.ConnectOutcomes.Enqueue(
            new SshSessionConnected(fixture.NewSession(entryId)));
        await viewModel.ConnectAsync(fixture.HostItem(entryId));

        fixture.VaultSession.Lock();
        fixture.Shell.End();
        await WaitUntilAsync(() => viewModel.State == SshTerminalState.Disconnected);
        await viewModel.ReconnectCommand.ExecuteAsync(null);
        viewModel.DisconnectCommand.Execute(null);
        viewModel.CloseCommand.Execute(null);

        // D1's sharp edge: nothing the terminal page does may call
        // Touch() and thereby extend the vault's unlock window.
        Assert.Equal(0, fixture.VaultSession.TouchCount);
    }

    [Fact]
    public async Task DisconnectCommand_EndsTheSession_AndRaisesSessionEnded()
    {
        var fixture = new Fixture();
        var entryId = Guid.NewGuid();
        var viewModel = fixture.ViewModel;
        var endedRaised = false;
        viewModel.SessionEnded += () => endedRaised = true;
        fixture.ConnectionService.ConnectOutcomes.Enqueue(
            new SshSessionConnected(fixture.NewSession(entryId)));
        await viewModel.ConnectAsync(fixture.HostItem(entryId));

        viewModel.DisconnectCommand.Execute(null);

        Assert.Equal(SshTerminalState.Disconnected, viewModel.State);
        Assert.True(endedRaised);
        Assert.False(fixture.Shell.IsConnected); // the session disposed its shell
    }
}
