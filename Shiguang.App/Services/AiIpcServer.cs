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
/// Lifecycle: started once at boot on desktop (even while the master
/// switch is off, so the bridge can relay a clear AI_ACCESS_DISABLED
/// instead of a misleading "app not running"); when the app is not
/// running the bridge reports APP_NOT_RUNNING itself. Locked diary /
/// revoked token / no grant are all answered by the action layer.
/// </summary>
public sealed class AiIpcServer : IDisposable
{
    private const int MaxRequestBytes = 1024 * 1024;

    private readonly AiToolDispatcher _dispatcher;
    private readonly string _transport;
    private readonly string _endpoint;
    private readonly CancellationTokenSource _stopping = new();
    private Socket? _unixListener;
    private Task? _loop;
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
        if (_loop is not null)
        {
            return;
        }

        _loop = _transport == AiIpcEndpoint.PipeTransport
            ? Task.Run(() => PipeLoopAsync(_stopping.Token))
            : Task.Run(() => UnixLoopAsync(_stopping.Token));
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping.Cancel();
        try
        {
            _unixListener?.Dispose();
            if (_transport == AiIpcEndpoint.UnixTransport && File.Exists(_endpoint))
            {
                File.Delete(_endpoint);
            }
        }
        catch (Exception)
        {
            // Shutdown best effort.
        }

        _stopping.Dispose();
    }
}
