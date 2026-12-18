using System.Text.Json.Serialization;

namespace Shiguang.Core.Entries;

/// <summary>
/// The plaintext payload sealed inside a snapshot's Diary Key
/// envelope. The entry id travels INSIDE the ciphertext as well
/// as in the row's plaintext column, so a ciphertext copied onto
/// another entry's snapshot row fails the binding check on read
/// (the envelope AAD already binds the snapshot id itself).
/// Serialized only through <see cref="EntrySnapshotJsonContext"/>
/// (source generation; own-code IL2026 stays zero).
/// </summary>
public sealed class EntrySnapshotPayload
{
    public Guid EntryId { get; set; }

    public int EditorMode { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;
}

[JsonSerializable(typeof(EntrySnapshotPayload))]
public sealed partial class EntrySnapshotJsonContext : JsonSerializerContext;
