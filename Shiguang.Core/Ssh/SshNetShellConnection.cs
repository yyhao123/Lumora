using Renci.SshNet;

namespace Shiguang.Core.Ssh;

/// <summary>
/// The SSH.NET backing for <see cref="ISshShellConnection"/>: owns the
/// <see cref="SshClient"/> and its <see cref="ShellStream"/> for the
/// life of one session. Ported from the spike's adapter; the only
/// change is that the terminal-control contract is no longer
/// implemented here (that translation is the App layer's thin adapter).
/// </summary>
public sealed class SshNetShellConnection : ISshShellConnection
{
    private readonly SshClient _client;
    private readonly ShellStream _shell;
    private int _disposed;

    public SshNetShellConnection(SshClient client, ShellStream shell)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
    }

    public Stream Output => _shell;

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _client.IsConnected;

    public event Action<int>? Exited;

    /// <summary>Raised whenever a resize has been forwarded to the
    /// server (diagnostics / the terminal page's size readout).</summary>
    public event Action<int, int>? Resized;

    public void Write(ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _shell.Write(data);
            _shell.Flush();
        }
        catch (Exception)
        {
            // Pipe died underneath us; the exit watcher reports the end.
        }
    }

    public void Resize(int columns, int rows)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (columns <= 0 || rows <= 0)
        {
            return;
        }

        try
        {
            _shell.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);
            Resized?.Invoke(columns, rows);
        }
        catch (Exception)
        {
            // Best-effort: a dead shell must not crash the layout pass.
        }
    }

    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
    {
        // ShellStream has no exit event; poll the connection state. The
        // terminal engine's own read pump also sees EOF when the stream
        // closes — both paths converge on the session ending once.
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            if (!_client.IsConnected || !_shell.CanRead)
            {
                break;
            }

            try
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }

        Exited?.Invoke(0);
        return 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _shell.Dispose();
        }
        catch
        {
            // Already closed.
        }

        try
        {
            _client.Disconnect();
        }
        catch
        {
            // Already closed.
        }

        _client.Dispose();
    }
}
