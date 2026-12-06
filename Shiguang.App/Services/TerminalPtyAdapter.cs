using Shiguang.Core.Ssh;
using Terminal.Pty;

namespace Shiguang.App.Services;

/// <summary>
/// The ONE place Terminal.Avalonia's <see cref="IPtyConnection"/>
/// contract meets the SSH session layer: a thin translation over
/// <see cref="ISshShellConnection"/>, nothing more. The session layer
/// (Shiguang.Core/Ssh) never references the terminal control's API.
///
/// SUPPLY-CHAIN NOTE (plan risk R1): Terminal.Avalonia is locked at
/// 0.4.7. Its GitHub repository returned 404 during the spike audit
/// (the package itself still publishes, signed, on NuGet), so the
/// 0.4.7 nupkgs (Terminal.Avalonia / Terminal.Pty / Terminal.Emulation)
/// are preserved in a local offline cache OUTSIDE this repo —
/// ~/workspace/nuget-offline-cache/ — in case the package ever becomes
/// unpullable. If the control ever has to be replaced, the assessed
/// fallback is VirtualTerminal (Apache-2.0, source-audited during the
/// spike, estimated switch cost 1–2 days): the swap surface is this
/// adapter plus the terminal view's control creation — the connector,
/// the connection service and every view-model stay untouched, which
/// is exactly why this adapter must stay thin.
/// </summary>
public sealed class TerminalPtyAdapter : IPtyConnection
{
    private readonly ISshShellConnection _connection;

    public TerminalPtyAdapter(ISshShellConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    public int ProcessId => -1; // No local child process; diagnostics only.

    public string HostDescription => "SSH session (SSH.NET ShellStream)";

    public Stream Output => _connection.Output;

    public event Action<int>? Exited
    {
        add => _connection.Exited += value;
        remove => _connection.Exited -= value;
    }

    public void Write(ReadOnlySpan<byte> data) => _connection.Write(data);

    public void Resize(int columns, int rows) => _connection.Resize(columns, rows);

    public Task<int> WaitForExitAsync(CancellationToken cancellationToken) =>
        _connection.WaitForExitAsync(cancellationToken);

    /// <summary>
    /// Deliberately a no-op: the shell's lifetime belongs to the
    /// <see cref="SshSession"/> (the view-model disposes it), not to
    /// this view-side wrapper. The control may dispose the connection
    /// it was handed when it tears down; that must not kill a session
    /// the view-model still owns.
    /// </summary>
    public void Dispose()
    {
    }
}
