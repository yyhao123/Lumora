using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiguang.Core.AiAccess;

/// <summary>
/// Wire format between the stdio bridge (shiguang-mcp, no business
/// logic, never touches the database) and the running app over local
/// IPC (Windows named pipe / Unix socket). One JSON object per line
/// in each direction. The token travels only on this local channel
/// and inside the bridge config file the app writes (0600); it never
/// appears in the MCP client's own configuration.
/// </summary>
public sealed record AiIpcRequest(string Token, string Tool, JsonElement? Arguments);

public sealed record AiIpcResponse(bool Ok, JsonElement? Data, string? ErrorCode, string? Message)
{
    public static AiIpcResponse Success(JsonElement data) => new(true, data, null, null);

    public static AiIpcResponse Fail(string code, string message) => new(false, null, code, message);
}

/// <summary>The bridge config file the app writes at pairing time. The only plaintext token copy.</summary>
public sealed record AiBridgeConfig(string Token, string Transport, string Endpoint);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AiIpcRequest))]
[JsonSerializable(typeof(AiIpcResponse))]
[JsonSerializable(typeof(AiBridgeConfig))]
[JsonSerializable(typeof(IReadOnlyList<AiDirectoryInfo>))]
[JsonSerializable(typeof(AiSearchResult))]
[JsonSerializable(typeof(AiEntryContent))]
[JsonSerializable(typeof(AiCreateResult))]
[JsonSerializable(typeof(AiAppendResult))]
[JsonSerializable(typeof(AiUpdateResult))]
[JsonSerializable(typeof(AiDeleteResult))]
public partial class AiIpcJsonContext : JsonSerializerContext;

/// <summary>
/// Where the app listens for the bridge. The endpoint is derived from
/// the data directory so two installations / data directories on one
/// machine never cross-talk; the Unix socket lives inside the data
/// directory itself (same protection as the database), the Windows
/// pipe name carries a hash of the path.
/// </summary>
public static class AiIpcEndpoint
{
    public const string PipeTransport = "pipe";
    public const string UnixTransport = "unix";

    public static (string Transport, string Endpoint) ForDataDirectory(string dataDirectory)
    {
        var full = Path.GetFullPath(dataDirectory);
        if (OperatingSystem.IsWindows())
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))
                .ToLowerInvariant()[..16];
            return (PipeTransport, "shiguang-mcp-" + hash);
        }

        return (UnixTransport, Path.Combine(full, "mcp.sock"));
    }

    /// <summary>Per-client bridge config path inside the data directory.</summary>
    public static string BridgeConfigPath(string dataDirectory, Guid clientId) =>
        Path.Combine(dataDirectory, $"mcp-bridge-{clientId:N}.json");
}

/// <summary>
/// Maps one IPC request onto <see cref="AiActionService"/>. This is
/// the only dispatch table: the bridge forwards tool name + arguments
/// verbatim, every permission decision happens here and in the action
/// service. Unknown tools and malformed arguments are refused with a
/// validation error; authentication failure is UNAUTHORIZED and never
/// reveals whether the token was unknown, revoked or expired.
/// </summary>
public sealed class AiToolDispatcher(AiActionService actions)
{
    public async Task<AiIpcResponse> DispatchAsync(
        AiIpcRequest request, CancellationToken cancellationToken = default)
    {
        var client = await actions.AuthenticateAsync(request.Token, cancellationToken, request.Tool)
            .ConfigureAwait(false);
        if (client is null)
        {
            return AiIpcResponse.Fail(
                AiErrorCodes.Unauthorized,
                "The pairing token is not valid (unknown, revoked or expired). "
                + "Re-pair this client in Shiguang settings, AI access.");
        }

        var args = request.Arguments is { ValueKind: JsonValueKind.Object } element
            ? element
            : default;

        try
        {
            return request.Tool switch
            {
                "list_directories" => Wrap(
                    await actions.ListDirectoriesAsync(client, cancellationToken).ConfigureAwait(false),
                    data => JsonSerializer.SerializeToElement(
                        data, AiIpcJsonContext.Default.IReadOnlyListAiDirectoryInfo)),
                "search_entries" => Wrap(
                    await actions.SearchEntriesAsync(
                        client,
                        GetString(args, "query") ?? string.Empty,
                        GetGuid(args, "directory_id"),
                        GetString(args, "tag"),
                        GetInt(args, "limit") ?? 20,
                        GetInt(args, "offset") ?? 0,
                        cancellationToken).ConfigureAwait(false),
                    data => JsonSerializer.SerializeToElement(
                        data, AiIpcJsonContext.Default.AiSearchResult)),
                "read_entry" => GetGuid(args, "entry_id") is { } readId
                    ? Wrap(
                        await actions.ReadEntryAsync(client, readId, cancellationToken)
                            .ConfigureAwait(false),
                        data => JsonSerializer.SerializeToElement(
                            data, AiIpcJsonContext.Default.AiEntryContent))
                    : await InvalidAsync(client, request.Tool, "missing_entry_id",
                        "entry_id (uuid) is required.", cancellationToken).ConfigureAwait(false),
                "create_entry" => GetGuid(args, "directory_id") is { } directoryId
                    ? Wrap(
                        await actions.CreateEntryAsync(
                            client,
                            directoryId,
                            GetString(args, "title") ?? string.Empty,
                            GetString(args, "content_markdown") ?? string.Empty,
                            GetDate(args, "date"),
                            GetStringList(args, "tags"),
                            GetString(args, "idempotency_key"),
                            cancellationToken).ConfigureAwait(false),
                        data => JsonSerializer.SerializeToElement(
                            data, AiIpcJsonContext.Default.AiCreateResult))
                    : await InvalidAsync(client, request.Tool, "missing_directory_id",
                        "directory_id (uuid) is required. Call list_directories first.",
                        cancellationToken).ConfigureAwait(false),
                "append_entry" => GetGuid(args, "entry_id") is { } appendId
                    ? Wrap(
                        await actions.AppendEntryAsync(
                            client, appendId,
                            GetString(args, "content_markdown") ?? string.Empty,
                            cancellationToken).ConfigureAwait(false),
                        data => JsonSerializer.SerializeToElement(
                            data, AiIpcJsonContext.Default.AiAppendResult))
                    : await InvalidAsync(client, request.Tool, "missing_entry_id",
                        "entry_id (uuid) is required.", cancellationToken).ConfigureAwait(false),
                "update_entry" => GetGuid(args, "entry_id") is { } updateId
                    ? Wrap(
                        await actions.UpdateEntryAsync(
                            client, updateId,
                            GetString(args, "title") ?? string.Empty,
                            GetString(args, "content_markdown") ?? string.Empty,
                            GetString(args, "expected_version"),
                            cancellationToken).ConfigureAwait(false),
                        data => JsonSerializer.SerializeToElement(
                            data, AiIpcJsonContext.Default.AiUpdateResult))
                    : await InvalidAsync(client, request.Tool, "missing_entry_id",
                        "entry_id (uuid) is required.", cancellationToken).ConfigureAwait(false),
                "delete_entry" => GetGuid(args, "entry_id") is { } deleteId
                    ? Wrap(
                        await actions.DeleteEntryAsync(
                            client, deleteId,
                            GetString(args, "expected_version"),
                            cancellationToken).ConfigureAwait(false),
                        data => JsonSerializer.SerializeToElement(
                            data, AiIpcJsonContext.Default.AiDeleteResult))
                    : await InvalidAsync(client, request.Tool, "missing_entry_id",
                        "entry_id (uuid) is required.", cancellationToken).ConfigureAwait(false),
                _ => await InvalidAsync(client, request.Tool, "unknown_tool",
                    $"Unknown tool '{request.Tool}'. Available: list_directories, "
                    + "search_entries, read_entry, create_entry, append_entry, "
                    + "update_entry, delete_entry.",
                    cancellationToken).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never leak internals (paths, SQL) to the client; the type
            // name is enough for the user to report.
            return AiIpcResponse.Fail(
                AiErrorCodes.ValidationError,
                $"The request could not be completed ({ex.GetType().Name}). "
                + "Check that Shiguang is unlocked and try again.");
        }
    }

    private static AiIpcResponse Wrap<T>(
        AiActionResult<T> result, Func<T, JsonElement> serialize) =>
        result.Ok && result.Data is not null
            ? AiIpcResponse.Success(serialize(result.Data))
            : AiIpcResponse.Fail(
                result.ErrorCode ?? AiErrorCodes.ValidationError,
                result.Message ?? "The request was refused.");

    private async Task<AiIpcResponse> InvalidAsync(
        AiClientRecord client, string tool, string reason, string message,
        CancellationToken cancellationToken)
    {
        await actions.AuditValidationDeniedAsync(client, tool, reason, cancellationToken)
            .ConfigureAwait(false);
        return AiIpcResponse.Fail(AiErrorCodes.ValidationError, message);
    }

    private static string? GetString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static Guid? GetGuid(JsonElement args, string name) =>
        Guid.TryParse(GetString(args, name), out var id) ? id : null;

    private static int? GetInt(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    private static DateOnly? GetDate(JsonElement args, string name) =>
        DateOnly.TryParse(GetString(args, name), out var date) ? date : null;

    private static IReadOnlyList<string>? GetStringList(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
            {
                list.Add(text);
            }
        }

        return list;
    }
}
