using Shiguang.Core.Entities;

namespace Shiguang.Core.Entries;

/// <summary>Why an <see cref="EntrySnapshot"/> was taken.</summary>
public enum EntrySnapshotReason
{
    /// <summary>Before a legacy rich-text entry was lazily converted to Markdown on save.</summary>
    BeforeMarkdownConversion = 0,

    /// <summary>Before a snapshot restore overwrote the then-current state.</summary>
    BeforeRestore = 1,
}

/// <summary>
/// One local history snapshot of a diary entry (Markdown-unique
/// format batch, schema v17). Snapshots are LOCAL-ONLY: they never
/// enter the sync payload (S1 freeze untouched), and restoring one
/// goes through the normal entry save path, which syncs like any
/// other edit.
///
/// The stored form is a Diary Key envelope (same construction as
/// entry content, AAD = the snapshot id) whenever diary encryption
/// exists; <see cref="Title"/>/<see cref="Content"/> here are the
/// decrypted in-memory form. A snapshot whose envelope fails to
/// decrypt surfaces with <see cref="DecryptionFailed"/> set and
/// empty content — it can be listed but never restored, and its
/// stored ciphertext is never overwritten.
/// </summary>
public sealed record EntrySnapshot(
    Guid Id,
    Guid EntryId,
    DateTimeOffset CreatedAt,
    EntrySnapshotReason Reason,
    EntryEditorMode EditorMode,
    string Title,
    string Content,
    bool DecryptionFailed = false);
