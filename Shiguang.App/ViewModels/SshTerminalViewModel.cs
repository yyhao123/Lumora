using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;

namespace Shiguang.App.ViewModels;

/// <summary>The terminal page's place in the connection lifecycle.</summary>
public enum SshTerminalState
{
    Idle,
    Connecting,

    /// <summary>A TOFU decision is on screen (first sighting or changed key).</summary>
    TrustRequired,

    Connected,

    /// <summary>The shell ended (server closed it, network dropped, or the user disconnected).</summary>
    Disconnected,

    /// <summary>A classified failure is on screen.</summary>
    Failed,

    /// <summary>Reconnect is blocked because the vault is locked (plan D1/D5).</summary>
    VaultLocked,
}

/// <summary>
/// The SSH terminal page (B3): owns the connection lifecycle for ONE
/// host entry — connect, the TOFU trust decision, the live session,
/// disconnect and reconnect — while the view owns the terminal control
/// itself and is told through <see cref="SessionStarted"/> /
/// <see cref="SessionEnded"/> when to start and stop it.
///
/// Discipline that lives here:
/// - Credentials never enter this class. Connect and reconnect alike
///   hand the ENTRY ID to <see cref="ISshConnectionService"/>, which
///   decrypts the payload inside the call and keeps no copy (plan D5:
///   a reconnect inside the unlock window needs no re-typing precisely
///   because the credential is re-taken from the vault, not cached).
/// - This class NEVER calls <see cref="IVaultSession.Touch"/>: using
///   the terminal must not count as vault activity or extend the
///   unlock window (plan D1). It only READS lock state.
/// - When the vault locks mid-session, the session is left alone —
///   established sessions survive (plan D1) — and only reconnect is
///   gated on unlocking again.
///
/// Threading: session events arrive on socket threads, so their
/// state changes marshal through the synchronization context
/// captured at construction — in the app that IS the Avalonia UI
/// context (the shells build this view-model on the UI thread), and
/// capturing it keeps the state machine drivable from tests, which
/// a Dispatcher-bound pattern is not (its queued jobs can only be
/// pumped by whichever thread first created the dispatcher). The
/// vault and servers view-models adopted the same pattern in B4/M3.
/// </summary>
public sealed partial class SshTerminalViewModel : LocalizedViewModelBase
{
    private readonly ISshConnectionService _connectionService;
    private readonly IVaultSession _vaultSession;
    private readonly ISoftKeyboardService _keyboardService;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;

    private SshSession? _session;
    private SshHostKeyChallenge? _challenge;
    private Guid? _entryId;

    [ObservableProperty]
    private SshTerminalState _state = SshTerminalState.Idle;

    [ObservableProperty]
    private string _hostName = string.Empty;

    [ObservableProperty]
    private string _addressText = string.Empty;

    private string? _statusKey;

    private string? _errorKey;

    private string _errorLiteral = string.Empty;

    private SshConnectException? _connectFailure;

    [ObservableProperty]
    private string _errorDetail = string.Empty;

    [ObservableProperty]
    private bool _showDiagnostics;

    /// <summary>Terminal grid used for the next connect (the live grid
    /// resizes afterwards through the PTY adapter).</summary>
    public int TerminalColumns { get; set; } = 80;

    public int TerminalRows { get; set; } = 24;

    public SshTerminalViewModel(
        ISshConnectionService connectionService,
        IVaultSession vaultSession,
        ISoftKeyboardService keyboardService,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _connectionService = connectionService ?? throw new ArgumentNullException(nameof(connectionService));
        _vaultSession = vaultSession ?? throw new ArgumentNullException(nameof(vaultSession));
        _keyboardService = keyboardService ?? throw new ArgumentNullException(nameof(keyboardService));
        _vaultSession.StateChanged += OnVaultStateChanged;
        IsVaultLocked = !_vaultSession.IsUnlocked;
    }

    public string StatusText => _statusKey is null ? string.Empty : Localizer.GetString(_statusKey);

    public string ErrorHeadline => _errorKey is not null
        ? Localizer.GetString(_errorKey)
        : _connectFailure?.Describe(Localizer) ?? _errorLiteral;

    private void SetStatus(string? key)
    {
        _statusKey = key;
        OnPropertyChanged(nameof(StatusText));
    }

    private void SetErrorKey(string? key)
    {
        _errorKey = key;
        _errorLiteral = string.Empty;
        _connectFailure = null;
        OnPropertyChanged(nameof(ErrorHeadline));
    }

    private void SetErrorLiteral(string text)
    {
        _errorKey = null;
        _errorLiteral = text;
        _connectFailure = null;
        OnPropertyChanged(nameof(ErrorHeadline));
    }

    private void SetConnectFailure(SshConnectException error)
    {
        _errorKey = null;
        _errorLiteral = string.Empty;
        _connectFailure = error;
        OnPropertyChanged(nameof(ErrorHeadline));
    }

    /// <summary>The view starts the terminal control with this shell.</summary>
    public event Action<ISshShellConnection>? SessionStarted;

    /// <summary>The view stops the terminal control and hides the keyboard.</summary>
    public event Action? SessionEnded;

    /// <summary>The user asked to leave the terminal page.</summary>
    public event Action? CloseRequested;

    /// <summary>The user asked to go unlock the vault (from the locked-reconnect state).</summary>
    public event Action? UnlockRequested;

    // ---- Presentation ----

    public bool IsConnecting => State == SshTerminalState.Connecting;

    public bool IsConnected => State == SshTerminalState.Connected;

    public bool IsTrustRequired => State == SshTerminalState.TrustRequired;

    public bool IsDisconnected => State == SshTerminalState.Disconnected;

    public bool IsFailed => State == SshTerminalState.Failed;

    public bool IsVaultLockedState => State == SshTerminalState.VaultLocked;

    /// <summary>An end-state panel (disconnected / failed / locked) is showing.</summary>
    public bool IsEndState => State is SshTerminalState.Disconnected or SshTerminalState.Failed or SshTerminalState.VaultLocked;

    public bool CanReconnect => _entryId is not null
        && State is SshTerminalState.Disconnected or SshTerminalState.Failed or SshTerminalState.VaultLocked;

    /// <summary>True while the vault is locked. An established session
    /// is unaffected (D1); this only drives the reconnect hint.</summary>
    [ObservableProperty]
    private bool _isVaultLocked;

    public string SessionMetaText => _session is null
        ? string.Empty
        : Localizer.GetFormatString("Ssh.SessionMeta", _session.AuthMethodUsed, _session.ServerVersion);

    // ---- Trust challenge presentation (plan D2) ----

    public bool ChallengeIsChanged => _challenge?.Kind == SshHostKeyCheck.Changed;

    public string ChallengeHostText => _challenge is null
        ? string.Empty
        : $"{_challenge.Host}:{_challenge.Port}";

    public string ChallengeKeyAlgorithm => _challenge?.KeyAlgorithm ?? string.Empty;

    public string ChallengeFingerprint => _challenge?.FingerprintSha256 ?? string.Empty;

    public string ChallengeOldFingerprint => _challenge?.ExistingRecord?.FingerprintSha256 ?? string.Empty;

    public string ChallengeOldFirstSeenText => _challenge?.ExistingRecord is { } existing
        ? UiFormat.DateTime(Localizer, existing.FirstSeenAt)
        : string.Empty;

    partial void OnStateChanged(SshTerminalState value)
    {
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsTrustRequired));
        OnPropertyChanged(nameof(IsDisconnected));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsVaultLockedState));
        OnPropertyChanged(nameof(IsEndState));
        OnPropertyChanged(nameof(CanReconnect));
    }

    // ---- Keyboard (delegated for the view; see ISoftKeyboardService) ----

    public bool CanShowKeyboard => _keyboardService.CanShowKeyboard;

    public void ShowKeyboard() => _keyboardService.ShowKeyboard();

    public void HideKeyboard() => _keyboardService.HideKeyboard();

    // ---- Connect flow ----

    /// <summary>Opens the terminal page for a host and starts connecting.</summary>
    public async Task ConnectAsync(SshHostItemViewModel host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _entryId = host.Id;
        HostName = host.Name;
        AddressText = host.AddressText;
        await ConnectCoreAsync().ConfigureAwait(true);
    }

    private async Task ConnectCoreAsync()
    {
        if (_entryId is not { } entryId)
        {
            return;
        }

        DetachSession();
        _challenge = null;
        SetErrorKey(null);
        ErrorDetail = string.Empty;
        ShowDiagnostics = false;
        State = SshTerminalState.Connecting;
        SetStatus("Ssh.Connecting");
        RaiseChallengeChanged();

        var outcome = await _connectionService
            .ConnectAsync(entryId, TerminalColumns, TerminalRows)
            .ConfigureAwait(true);
        ApplyOutcome(outcome);
    }

    private void ApplyOutcome(SshSessionOutcome outcome)
    {
        switch (outcome)
        {
            case SshSessionConnected connected:
                AttachSession(connected.Session);
                State = SshTerminalState.Connected;
                SetStatus("Ssh.Connected");
                OnPropertyChanged(nameof(SessionMetaText));
                SessionStarted?.Invoke(connected.Session.Connection);
                break;

            case SshSessionTrustRequired trustRequired:
                _challenge = trustRequired.Challenge;
                State = SshTerminalState.TrustRequired;
                SetStatus(null);
                RaiseChallengeChanged();
                break;

            case SshSessionFailed failed:
                SetConnectFailure(failed.Error);
                ErrorDetail = failed.Error.DescribeDiagnostic();
                State = SshTerminalState.Failed;
                SetStatus(null);
                break;

            case SshSessionVaultLocked:
                State = SshTerminalState.VaultLocked;
                SetStatus(null);
                break;

            case SshSessionPrivateKeyError keyError:
                // The key never got as far as the server: it failed
                // to parse locally, classified per the B1 contract.
                // Each classification gets its own actionable copy —
                // never one generic "connection failed".
                SetErrorKey(keyError.Error switch
                {
                    SshPrivateKeyError.Empty => "Ssh.KeyError.Empty",
                    SshPrivateKeyError.UnsupportedFormat => "Ssh.KeyError.Unsupported",
                    SshPrivateKeyError.PassphraseRequired => "Ssh.KeyError.PassphraseRequired",
                    SshPrivateKeyError.WrongPassphrase => "Ssh.KeyError.WrongPassphrase",
                    SshPrivateKeyError.UnsupportedKeyType => "Ssh.KeyError.UnsupportedType",
                    SshPrivateKeyError.CorruptKey => "Ssh.KeyError.Corrupt",
                    _ => "Ssh.KeyError.Unusable",
                });
                ErrorDetail = string.Empty;
                State = SshTerminalState.Failed;
                SetStatus(null);
                break;

            case SshSessionEntryUnavailable:
                SetErrorKey("Ssh.Error.EntryUnavailable");
                ErrorDetail = string.Empty;
                State = SshTerminalState.Failed;
                SetStatus(null);
                break;
        }

        OnPropertyChanged(nameof(CanReconnect));
    }

    // ---- Trust decision ----

    [RelayCommand]
    private async Task ConfirmTrustAsync()
    {
        if (_challenge is not { } challenge || State != SshTerminalState.TrustRequired)
        {
            return;
        }

        if (!_vaultSession.IsUnlocked)
        {
            // The retry re-reads the credential from the vault, so the
            // decision can only complete while unlocked (D1).
            State = SshTerminalState.VaultLocked;
            return;
        }

        _challenge = null;
        State = SshTerminalState.Connecting;
        SetStatus("Ssh.Connecting");
        RaiseChallengeChanged();

        var outcome = await _connectionService
            .AcceptTrustAndConnectAsync(challenge, TerminalColumns, TerminalRows)
            .ConfigureAwait(true);
        ApplyOutcome(outcome);
    }

    [RelayCommand]
    private void RejectTrust()
    {
        if (State != SshTerminalState.TrustRequired)
        {
            return;
        }

        // Nothing was stored and nothing was connected — the
        // challenge is simply dropped. A later connect will present
        // the same key and challenge again.
        _challenge = null;
        SetErrorKey("Ssh.Error.TrustRejected");
        ErrorDetail = string.Empty;
        State = SshTerminalState.Failed;
        RaiseChallengeChanged();
        OnPropertyChanged(nameof(CanReconnect));
    }

    // ---- Session lifecycle ----

    [RelayCommand]
    private async Task ReconnectAsync()
    {
        if (!CanReconnect)
        {
            return;
        }

        if (!_vaultSession.IsUnlocked)
        {
            // D1/D5: a reconnect takes the credential from the vault
            // again, so a locked vault gates it — route to unlock.
            State = SshTerminalState.VaultLocked;
            OnPropertyChanged(nameof(CanReconnect));
            return;
        }

        await ConnectCoreAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void Disconnect()
    {
        if (_session is null)
        {
            return;
        }

        DetachSession();
        State = SshTerminalState.Disconnected;
        SetStatus("Ssh.Disconnected");
        SessionEnded?.Invoke();
        OnPropertyChanged(nameof(CanReconnect));
    }

    [RelayCommand]
    private void Close()
    {
        DetachSession();
        State = SshTerminalState.Idle;
        SessionEnded?.Invoke();
        CloseRequested?.Invoke();
    }

    [RelayCommand]
    private void GoUnlock()
    {
        UnlockRequested?.Invoke();
    }

    private void AttachSession(SshSession session)
    {
        _session = session;
        _session.Disconnected += OnSessionDisconnected;
    }

    private void DetachSession()
    {
        if (_session is null)
        {
            return;
        }

        _session.Disconnected -= OnSessionDisconnected;
        _session.Dispose();
        _session = null;
        OnPropertyChanged(nameof(SessionMetaText));
    }

    private void PostToUi(Action action)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }

    private void OnSessionDisconnected(object? sender, EventArgs e)
    {
        // Raised from the session's watcher thread; the state change
        // belongs on the UI thread like every other transition here.
        PostToUi(() =>
        {
            if (State != SshTerminalState.Connected)
            {
                return;
            }

            DetachSession();
            State = SshTerminalState.Disconnected;
            SetStatus("Ssh.ConnectionLost");
            SessionEnded?.Invoke();
            OnPropertyChanged(nameof(CanReconnect));
        });
    }

    private void OnVaultStateChanged(object? sender, EventArgs e)
    {
        // D1: an established session is NOT torn down when the vault
        // locks — the session holds no vault material, and the
        // terminal page has FLAG_SECURE plus the app PIN lock behind
        // it. Only the flag flips, so a later reconnect knows it must
        // route through an unlock first. And crucially: nothing here
        // (or anywhere in this class) calls Touch() — terminal use
        // must not extend the vault's unlock window.
        PostToUi(() => IsVaultLocked = !_vaultSession.IsUnlocked);
    }

    private void RaiseChallengeChanged()
    {
        OnPropertyChanged(nameof(ChallengeIsChanged));
        OnPropertyChanged(nameof(ChallengeHostText));
        OnPropertyChanged(nameof(ChallengeKeyAlgorithm));
        OnPropertyChanged(nameof(ChallengeFingerprint));
        OnPropertyChanged(nameof(ChallengeOldFingerprint));
        OnPropertyChanged(nameof(ChallengeOldFirstSeenText));
    }
}
