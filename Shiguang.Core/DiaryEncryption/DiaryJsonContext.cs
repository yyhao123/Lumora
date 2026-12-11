using System.Text.Json.Serialization;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// Source-generated JSON metadata for the diary encryption domain
/// (Phase 3 B1, PR #33 red line: own-code JSON goes through a
/// <see cref="JsonSerializerContext"/> so own-code IL2026 stays zero).
/// The envelope itself is a byte-level structure and never goes through
/// JSON; this context covers the key-material record for the sync
/// manifest and diagnostics.
/// </summary>
[JsonSerializable(typeof(DiaryEncryptionMetaRecord))]
internal sealed partial class DiaryJsonContext : JsonSerializerContext;
