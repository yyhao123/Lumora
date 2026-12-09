using System.Text.Json.Serialization;

namespace Shiguang.Core.Vault;

/// <summary>
/// Source-generated JSON metadata for the vault payload domain
/// (trimming phase 2). The reflection-based
/// <see cref="System.Text.Json.JsonSerializer"/> entry points emit
/// IL2026 under PublishTrimmed and can lose the payload type
/// entirely; the generated context carries the same contract with
/// the DEFAULT serializer options, so the bytes on disk — the
/// encrypted blob's plaintext — are identical to the pre-migration
/// reflection output (pinned byte-for-byte by
/// StjSourceGenEquivalenceTests). Do not add naming policies or
/// encoder changes here: the vault's stored data was written with
/// the default options, and any format drift makes existing entries
/// unreadable.
/// </summary>
[JsonSerializable(typeof(PasswordEntryPayload))]
internal sealed partial class VaultJsonContext : JsonSerializerContext;
