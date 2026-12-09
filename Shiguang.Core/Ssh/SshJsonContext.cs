using System.Text.Json.Serialization;

namespace Shiguang.Core.Ssh;

/// <summary>
/// Source-generated JSON metadata for the SSH host payload domain
/// (trimming phase 2). Same contract as
/// <see cref="Vault.VaultJsonContext"/>: DEFAULT serializer options,
/// byte-identical to the pre-migration reflection output — the
/// payload lives inside the vault's encrypted blob, so any format
/// drift makes stored hosts unreadable. Pinned byte-for-byte by
/// StjSourceGenEquivalenceTests.
/// </summary>
[JsonSerializable(typeof(SshHostEntryPayload))]
internal sealed partial class SshJsonContext : JsonSerializerContext;
