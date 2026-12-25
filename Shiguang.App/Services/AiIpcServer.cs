using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Shiguang.Core.AiAccess;

namespace Shiguang.App.Services;

/// <summary>
/// Desktop local-IPC listener for the shiguang-mcp bridge. One JSON
/// line in (AiIpcRequest), one JSON line out (AiIpcResponse) per
/// connection. The server itself makes no permission decisions — it
/// hands the request to <see cref="AiToolDispatcher"/> — and it only
/// ever binds a per-user local endpoint (Windows named pipe restricted
/// to the current user / Unix socket inside the data directory with
/// 0600 permissions), never a TCP port.
///
/// Lifecycle: started at boot on desktop when the shell explicitly
/// opts in (even while the master switch is off, so the bridge can
/// relay a clear AI_ACCESS_DISABLED instead of a misleading "app not
/// running"); when the app is not running the bridge reports
/// APP_NOT_RUNNING itself. Locked diary / revoked token / no grant
/// are all answered by the action layer.
///
/// One endpoint, one listener per process: a data-package switch
/// builds the next provider (and its server) while the current one
/// is still active, and both derive the same endpoint from the same
/// data directory. Servers therefore stack per endpoint — Start()
/// displaces the previous listener, and disposing the newcomer
/// restores the previous one, so a failed switch never leaves the
/// still-running shell without IPC and two providers never answer
/// the bridge at once.
/// </summary>
public sealed class AiIpcServer : IDisposable
{
    private const int MaxRequestBytes = 1024 * 1024;

    // Process-wide endpoint stacks, keyed by transport + endpoint.
    // Only the top of each stack listens.
    private static readonly object StackLock = new();
    private static readonly Dictionary<string, List<AiIpcServer>> Stacks = new();

    private readonly AiToolDispatcher _dispatcher;
    private readonly string _transport;
    private readonly string _endpoint;
    private CancellationTokenSource _stopping = new();
    private Socket? _unixListener;
    private Task? _loop;
    private bool _started;
    private bool _disposed;

    public AiIpcServer(AiToolDispatcher dispatcher, string dataDirectory)
    {
        _dispatcher = dispatcher;
        (_transport, _endpoint) = AiIpcEndpoint.ForDataDirectory(dataDirectory);
    }

    /// <summary>Test/harness constructor with an explicit endpoint.</summary>
    public AiIpcServer(AiToolDispatcher dispatcher, string transport, string endpoint)
    {
        _dispatcher = dispatcher;
        _transport = transport;
        _endpoint = endpoint;
    }

    public string Transport => _transport;

    public string Endpoint => _endpoint;

    public void Start()
    {
        lock (StackLock)
        {
            if (_disposed || _started)
            {
                return;
            }

            _started = true;
            var stack = GetStack();
            var previous = stack.Count > 0 ? stack[^1] : null;
            stack.Add(this);
            // Displace the previous listener for this endpoint
            // (package switch): it stays on the stack so disposing
            // this server restores it.
            previous?.StopListeningLocked();
            StartListeningLocked();
        }
    }

    private string StackKey => _transport + "\n" + _endpoint;

    private List<AiIpcServer> GetStack()
    {
        if (!Stacks.TryGetValue(StackKey, out var stack))
        {
            stack = [];
            Stacks[StackKey] = stack;
        }

        return stack;
    }

    private void StartListeningLocked()
    {
        if (_loop is not null)
        {
            return;
        }

        _stopping = new CancellationTokenSource();
        var token = _stopping.Token;
        _loop = _transport == AiIpcEndpoint.PipeTransport
            ? Task.Run(() => PipeLoopAsync(token))
            : Task.Run(() => UnixLoopAsync(token));
    }

    /// <summary>
    /// Stops the accept loop (displaced by a newer server, or
    /// disposing). Caller holds <see cref="StackLock"/>. The Unix
    /// socket file is left in place: a successor deletes and
    /// rebinds it, and a restored predecessor does the same.
    /// </summary>
    private void StopListeningLocked()
    {
        if (_loop is null)
        {
            return;
        }

        _stopping.Cancel();
        try
        {
            _unixListener?.Dispose();
        }
        catch (Exception)
        {
            // Best effort; the loop exit below is what matters.
        }

        _unixListener = null;
        // Wait (bounded) for the accept loop to actually release
        // the endpoint so the successor does not race a dying
        // pipe/socket. Loops run on the thread pool with
        // ConfigureAwait(false) throughout, so blocking here
        // cannot deadlock; startup has no predecessor to wait for.
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // Faulted/cancelled loop: endpoint release is still
            // best-effort, never block the shell on it.
        }

        _loop = null;
    }

    private async Task PipeLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    _endpoint,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => HandleStreamAsync(connected, cancellationToken), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // A failed accept (e.g. another instance already owns
                // the pipe name) must never take the app down; back
                // off briefly and keep trying while we run.
                try
                {
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                pipe?.Dispose();
            }
        }
    }

    private async Task UnixLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            // A stale socket file from a killed process would block
            // the bind; it carries no state, remove it.
            if (File.Exists(_endpoint))
            {
                File.Delete(_endpoint);
            }

            _unixListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _unixListener.Bind(new UnixDomainSocketEndPoint(_endpoint));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_endpoint, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            _unixListener.Listen(8);
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await _unixListener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                var stream = new NetworkStream(client, ownsSocket: true);
                _ = Task.Run(() => HandleStreamAsync(stream, cancellationToken), CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception)
        {
            // IPC is an accessory channel: a bind failure (path too
            // long, permissions) disables AI access for this run but
            // must never break startup. The bridge then reports
            // APP_NOT_RUNNING, which the pairing UI copy covers.
        }
    }

    private async Task HandleStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        await using (stream.ConfigureAwait(false))
        {
            AiIpcResponse response;
            try
            {
                var line = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                var request = JsonSerializer.Deserialize(
                    line, AiIpcJsonContext.Default.AiIpcRequest);
                response = request is null
                    ? AiIpcResponse.Fail(AiErrorCodes.ValidationError, "Malformed request.")
                    : await _dispatcher.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                response = AiIpcResponse.Fail(
                    AiErrorCodes.ValidationError,
                    $"Malformed request ({ex.GetType().Name}).");
            }

            try
            {
                var payload = JsonSerializer.Serialize(
                    response, AiIpcJsonContext.Default.AiIpcResponse) + "\n";
                var bytes = Encoding.UTF8.GetBytes(payload);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Client went away; nothing to salvage.
            }
        }
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var collected = new MemoryStream();
        while (collected.Length <= MaxRequestBytes)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var take = newline >= 0 ? newline : read;
            collected.Write(buffer, 0, take);
            if (newline >= 0)
            {
                break;
            }
        }

        return collected.Length == 0
            ? null
            : Encoding.UTF8.GetString(collected.ToArray());
    }

    public void Dispose()
    {
        lock (StackLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_started)
            {
                return;
            }

            var stack = GetStack();
            var wasTop = stack.Count > 0 && ReferenceEquals(stack[^1], this);
            stack.Remove(this);
            if (!wasTop)
            {
                // Displaced earlier (or never listened): the current
                // top owns the endpoint and its socket file.
                return;
            }

            StopListeningLocked();
            if (stack.Count > 0)
            {
                // Failed package switch rollback: the previous
                // provider is still the live shell, give it its
                // listener back.
                stack[^1].StartListeningLocked();
            }
            else
            {
                Stacks.Remove(StackKey);
                try
                {
                    if (_transport == AiIpcEndpoint.UnixTransport
                        && File.Exists(_endpoint))
                    {
                        File.Delete(_endpoint);
                    }
                }
                catch (Exception)
                {
                    // Shutdown best effort.
                }
            }
        }
    }
}
