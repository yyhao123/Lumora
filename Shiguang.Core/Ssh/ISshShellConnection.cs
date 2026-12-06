namespace Shiguang.Core.Ssh;

/// <summary>
/// One live interactive SSH shell, expressed without any terminal
/// control's API: the session layer deals only in this contract, and
/// the single thin adapter that translates it for Terminal.Avalonia
/// lives in the App layer (plan risk R1 — the control's API must not
/// leak into the session layer, so a control swap touches one file).
/// </summary>
public interface ISshShellConnection : IDisposable
{
    /// <summary>The shell's output stream; the terminal engine reads it.</summary>
    Stream Output { get; }

    /// <summary>True while the underlying SSH connection is up.</summary>
    bool IsConnected { get; }

    /// <summary>Raised once when the shell ends (server closed it, the
    /// connection dropped, or it was disposed). Argument is an exit
    /// code where one exists; SSH shells report none, so expect 0.</summary>
    event Action<int>? Exited;

    /// <summary>Sends raw bytes (already-encoded terminal input) to the shell.</summary>
    void Write(ReadOnlySpan<byte> data);

    /// <summary>Forwards a terminal grid resize to the server's PTY.</summary>
    void Resize(int columns, int rows);

    /// <summary>Completes when the shell ends; the return value mirrors <see cref="Exited"/>.</summary>
    Task<int> WaitForExitAsync(CancellationToken cancellationToken);
}
