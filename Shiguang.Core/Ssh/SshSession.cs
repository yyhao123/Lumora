namespace Shiguang.Core.Ssh;

/// <summary>
/// One established SSH session as the app above the connector sees it:
/// the live shell plus the facts of how it was established. Our own
/// objects hold NO credential material: this class, the terminal view
/// model and the connection service keep no copy — the service
/// decrypts the entry per connect, zeroes the decrypted bytes and
/// scrubs its payload copy when the call returns, and reconnecting
/// means asking <see cref="SshConnectionService"/> to decrypt the
/// vault entry again (plan D5), never reusing a copy kept here.
///
/// One honest caveat, narrowed by the B4 evaluation of B3 review
/// M2: the live SSH.NET client under this session is a third-party
/// object graph, and DURING Connect() it necessarily holds the
/// authentication objects (including the password string) it is
/// connecting with. What changed in B4: the connector now clears
/// the client's ConnectionInfo.AuthenticationMethods the moment
/// Connect() returns (see SshConnector.ClearAuthenticationMethods
/// for the safety evidence), so the live client keeps NO reference
/// to the credential material for the rest of the session — the
/// authentication objects become unreferenced garbage. The password
/// string itself, being immutable, can still sit in collectable
/// memory until the GC reclaims it; no live object points at it.
/// Plan D1's premise (a session's credentials entered session
/// memory at connect time) described the pre-B4 state; the session
/// surviving a vault lock no longer depends on it.
/// </summary>
public sealed class SshSession : IDisposable
{
    private readonly ISshShellConnection _connection;
    private readonly CancellationTokenSource _watchCts = new();
    private int _disposed;

    public SshSession(
        Guid entryId,
        string displayName,
        string addressText,
        string authMethodUsed,
        string serverVersion,
        string hostKeyFingerprintSha256,
        ISshShellConnection connection)
    {
        EntryId = entryId;
        DisplayName = displayName;
        AddressText = addressText;
        AuthMethodUsed = authMethodUsed;
        ServerVersion = serverVersion;
        HostKeyFingerprintSha256 = hostKeyFingerprintSha256;
        _connection = connection;
        _ = WatchAsync();
    }

    /// <summary>The vault entry this session was opened from (reconnect re-reads it).</summary>
    public Guid EntryId { get; }

    /// <summary>The entry's display name at connect time.</summary>
    public string DisplayName { get; }

    /// <summary>user@host:port, as shown in the terminal header.</summary>
    public string AddressText { get; }

    /// <summary>The authentication method that actually got us in ("password" / "keyboard-interactive" / "publickey").</summary>
    public string AuthMethodUsed { get; }

    /// <summary>The server's SSH version banner.</summary>
    public string ServerVersion { get; }

    /// <summary>The trusted host key's fingerprint for this session.</summary>
    public string HostKeyFingerprintSha256 { get; }

    /// <summary>The live shell. Owned by this session; do not dispose it directly.</summary>
    public ISshShellConnection Connection => _connection;

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _connection.IsConnected;

    /// <summary>Raised once when the shell ends on its own (server
    /// closed it, network dropped). A deliberate <see cref="Dispose"/>
    /// does not raise it.</summary>
    public event EventHandler? Disconnected;

    private async Task WatchAsync()
    {
        try
        {
            await _connection.WaitForExitAsync(_watchCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The watcher is best-effort; a faulting shell still ends
            // the session through the IsConnected checks below.
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _watchCts.Cancel();
        _connection.Dispose();
        _watchCts.Dispose();
    }
}
