using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.Core.AiAccess;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Regression for the device-found PR #124 blocker: Codex loaded the
/// shiguang MCP tools but every call returned APP_NOT_RUNNING while
/// the desktop app was running. Cause: AppBootstrapper only started
/// AiIpcServer when packageStorage was null, but App.axaml.cs always
/// passes an explicit StorageOptions — the production listener never
/// started, and the hand-started test host could not see it.
///
/// These tests therefore build the provider in the exact production
/// shape (explicit storage + explicit desktop opt-in) and talk to it
/// over the real IPC endpoint, the way the bridge does.
/// </summary>
public sealed class AiIpcBootstrapperTests
{
    public AiIpcBootstrapperTests()
    {
        // BuildServiceProvider reconfigures the shared localizer;
        // same hazard ProductionShellSuppressionTests documents.
        LocalizationTestHost.ReleaseUiObservers();
    }

    [Fact]
    public async Task ExplicitStorageWithDesktopOptIn_BridgeCanListDirectories()
    {
        var storage = TempStorage();
        using var provider = AppBootstrapper.BuildServiceProvider(
            storage, startAiIpcServer: true);

        // Seed exactly what pairing does: master on, one client, one
        // granted knowledge directory; life diary stays Off.
        var store = provider.GetRequiredService<IAiAccessStore>();
        var directories = provider.GetRequiredService<IDirectoryRepository>();
        var directory = await directories.CreateAsync(
            "技术方案", DirectoryKind.Knowledge, "Codex 写入的技术文档");
        var token = AiToken.Mint();
        var client = new AiClientRecord
        {
            DisplayName = "Codex",
            ProviderName = "OpenAI",
            TokenHash = AiToken.Hash(token),
            TokenPrefix = AiToken.DisplayPrefix(token),
        };
        await store.SaveClientAsync(client);
        await store.SetMasterEnabledAsync(true);
        await store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.ReadWrite);

        // The production gate also requires an unlocked diary.
        await provider.GetRequiredService<IDiaryEncryptionSession>()
            .SetupAsync("ipc-regression-password");

        var response = await CallIpcAsync(
            storage.DataDirectory,
            new AiIpcRequest(token, "list_directories", null));

        Assert.True(response.Ok, response.Message);
        var listed = response.Data!.Value.EnumerateArray()
            .Select(e => e.GetProperty("name").GetString())
            .ToList();
        Assert.Equal(["技术方案"], listed);
    }

    [Fact]
    public async Task ExplicitStorageWithoutOptIn_NothingListens()
    {
        var storage = TempStorage();
        using var provider = AppBootstrapper.BuildServiceProvider(storage);

        // Mobile/test shape: no listener, the bridge-side connect
        // must fail (that failure is what becomes APP_NOT_RUNNING).
        await Assert.ThrowsAnyAsync<Exception>(() => CallIpcAsync(
            storage.DataDirectory,
            new AiIpcRequest("sgmcp_invalid", "list_directories", null),
            connectTimeout: TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task SecondProviderDisplacesFirst_DisposingItRestoresFirst()
    {
        // Package-switch shape: same data directory, next provider
        // built while the current shell is still active. Only the
        // newest listener may answer; disposing it (failed switch)
        // must restore the previous one instead of leaving the
        // still-running shell with no IPC.
        var storage = TempStorage();
        using var first = AppBootstrapper.BuildServiceProvider(
            storage, startAiIpcServer: true);
        var token = await SeedClientAsync(first);

        var second = AppBootstrapper.BuildServiceProvider(
            storage, startAiIpcServer: true);
        try
        {
            // The new shell unlocks its own session after activation
            // (sessions are per-provider); only then may its listener
            // serve tools.
            await second.GetRequiredService<IDiaryEncryptionSession>()
                .UnlockAsync("ipc-regression-password");
            var whileSecond = await CallIpcAsync(
                storage.DataDirectory,
                new AiIpcRequest(token, "list_directories", null));
            Assert.True(whileSecond.Ok, whileSecond.Message);
        }
        finally
        {
            second.Dispose();
        }

        var afterRollback = await CallIpcAsync(
            storage.DataDirectory,
            new AiIpcRequest(token, "list_directories", null));
        Assert.True(afterRollback.Ok, afterRollback.Message);
    }

    private static async Task<string> SeedClientAsync(ServiceProvider provider)
    {
        var store = provider.GetRequiredService<IAiAccessStore>();
        var directories = provider.GetRequiredService<IDirectoryRepository>();
        var directory = await directories.CreateAsync(
            "技术方案", DirectoryKind.Knowledge, null);
        var token = AiToken.Mint();
        var client = new AiClientRecord
        {
            DisplayName = "Codex",
            TokenHash = AiToken.Hash(token),
            TokenPrefix = AiToken.DisplayPrefix(token),
        };
        await store.SaveClientAsync(client);
        await store.SetMasterEnabledAsync(true);
        await store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.ReadWrite);
        await provider.GetRequiredService<IDiaryEncryptionSession>()
            .SetupAsync("ipc-regression-password");
        return token;
    }

    private static StorageOptions TempStorage()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new StorageOptions(Path.Combine(directory, "shiguang.db"));
    }

    /// <summary>One bridge-style IPC round trip: JSON line in, JSON line out.</summary>
    private static async Task<AiIpcResponse> CallIpcAsync(
        string dataDirectory, AiIpcRequest request,
        TimeSpan? connectTimeout = null)
    {
        var (transport, endpoint) = AiIpcEndpoint.ForDataDirectory(dataDirectory);
        using var timeout = new CancellationTokenSource(
            connectTimeout ?? TimeSpan.FromSeconds(15));

        Stream stream;
        if (transport == AiIpcEndpoint.PipeTransport)
        {
            var pipe = new NamedPipeClientStream(
                ".", endpoint, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            stream = pipe;
        }
        else
        {
            // The listener loop starts on a background task; retry
            // briefly like a real bridge launch would race it.
            Socket? socket = null;
            var deadline = DateTimeOffset.UtcNow + (connectTimeout ?? TimeSpan.FromSeconds(15));
            while (true)
            {
                socket = new Socket(
                    AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(
                        new UnixDomainSocketEndPoint(endpoint), timeout.Token);
                    break;
                }
                catch (Exception) when (DateTimeOffset.UtcNow < deadline
                    && !timeout.IsCancellationRequested)
                {
                    socket.Dispose();
                    socket = null;
                    await Task.Delay(100, timeout.Token);
                }
            }

            stream = new NetworkStream(socket!, ownsSocket: true);
        }

        await using (stream)
        {
            var payload = JsonSerializer.Serialize(
                request, AiIpcJsonContext.Default.AiIpcRequest) + "\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(payload), timeout.Token);
            await stream.FlushAsync(timeout.Token);

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var line = await reader.ReadLineAsync(timeout.Token);
            Assert.False(string.IsNullOrWhiteSpace(line), "IPC returned no response line");
            return JsonSerializer.Deserialize(
                line!, AiIpcJsonContext.Default.AiIpcResponse)!;
        }
    }
}
