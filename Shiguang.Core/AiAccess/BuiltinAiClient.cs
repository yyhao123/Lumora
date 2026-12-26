namespace Shiguang.Core.AiAccess;

/// <summary>
/// The built-in 时光AI accessor: a first-class directory client,
/// peer to externally paired clients such as Codex, but with a
/// stable well-known identity and NO usable token. It only ever
/// acts in-process through <see cref="AiActionService"/> (the same
/// permission gate and audit as the MCP bridge); the sentinel
/// token hash can never match a presented token, so the bridge
/// cannot impersonate it. Grants are per top-level directory,
/// default off, local-only — exactly like every other client.
/// </summary>
public static class BuiltinAiClient
{
    public static readonly Guid Id =
        Guid.Parse("a17ec70a-0000-4000-8000-000000000001");

    public const string DisplayName = "时光AI";

    /// <summary>Never a SHA-256 hex digest, so AiToken.Matches always fails.</summary>
    private const string NoTokenHash = "builtin-no-token";

    public static bool IsBuiltin(Guid clientId) => clientId == Id;

    public static bool IsBuiltin(AiClientRecord client) => client.Id == Id;

    /// <summary>
    /// Returns the built-in client row, creating it on first use
    /// and refreshing its provider label. A revoked/expired built-in
    /// row is healed: revocation is a token concept and this client
    /// has no token; turning it off is done per-directory or via
    /// the master switch.
    /// </summary>
    public static async Task<AiClientRecord> EnsureAsync(
        IAiAccessStore store,
        string? providerName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var existing = await store.GetClientAsync(Id, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
        {
            var created = new AiClientRecord
            {
                Id = Id,
                DisplayName = DisplayName,
                ProviderName = providerName,
                TokenHash = NoTokenHash,
                TokenPrefix = string.Empty,
                ExpiresAt = null,
            };
            await store.SaveClientAsync(created, cancellationToken)
                .ConfigureAwait(false);
            return created;
        }

        var changed = false;
        if (existing.DisplayName != DisplayName)
        {
            existing.DisplayName = DisplayName;
            changed = true;
        }

        if (providerName is not null && existing.ProviderName != providerName)
        {
            existing.ProviderName = providerName;
            changed = true;
        }

        if (existing.TokenHash != NoTokenHash)
        {
            existing.TokenHash = NoTokenHash;
            changed = true;
        }

        if (existing.RevokedAt is not null || existing.ExpiresAt is not null)
        {
            existing.RevokedAt = null;
            existing.ExpiresAt = null;
            changed = true;
        }

        if (changed)
        {
            await store.SaveClientAsync(existing, cancellationToken)
                .ConfigureAwait(false);
        }

        return existing;
    }

    /// <summary>True when the built-in client holds any non-off grant.</summary>
    public static async Task<bool> HasAnyGrantAsync(
        IAiAccessStore store, CancellationToken cancellationToken = default)
    {
        var permissions = await store.ListPermissionsAsync(Id, cancellationToken)
            .ConfigureAwait(false);
        return permissions.Any(p => p.Level != AiPermissionLevel.Off);
    }
}
