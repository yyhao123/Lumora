namespace Shiguang.Core.Entities;

public sealed class DiaryAttachment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid DiaryEntryId { get; set; }

    public string FileName { get; set; } = string.Empty;

    public string LocalPath { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    /// <summary>
    /// Coarse attachment kind (Phase 2 package C, schema v12):
    /// <c>image</c> / <c>file</c> / <c>audio</c>, derived from
    /// <see cref="ContentType"/> but stored explicitly so queries and
    /// card rendering never re-derive it. See
    /// <see cref="Attachments.AttachmentKind"/>.
    /// </summary>
    public string Kind { get; set; } = Attachments.AttachmentKind.File;

    /// <summary>
    /// Size of the stored file in bytes (schema v12). Null for rows
    /// written before v12 whose file could not be stat'ed during the
    /// migration backfill.
    /// </summary>
    public long? SizeBytes { get; set; }

    /// <summary>
    /// SHA-256 lowercase hex of the file bytes (schema v14,
    /// WebDAV sync): the content-addressed blob name. Null
    /// until computed (lazy baseline backfill) or when the
    /// file is missing.
    /// </summary>
    public string? ContentHash { get; set; }

    /// <summary>
    /// Attachment encryption (schema v19, stage 1): 0 = the file at
    /// <see cref="LocalPath"/> is still plaintext (pre-migration, or
    /// landed plaintext by sync and awaiting the background
    /// migration); 1 = the file is SGATT ciphertext
    /// (<c>.sgatt</c>) under a per-attachment DEK whose wrapped form
    /// is <see cref="WrappedDek"/>. <see cref="SizeBytes"/> and
    /// <see cref="ContentHash"/> always describe the PLAINTEXT, so
    /// UI sizes and the sync blob addressing do not change.
    /// </summary>
    public int EncryptionVersion { get; set; }

    /// <summary>
    /// The per-attachment DEK wrapped under the Diary-Key-derived
    /// attachment wrapping key (nonce ‖ ciphertext ‖ tag), or null
    /// while <see cref="EncryptionVersion"/> is 0. Losing this blob
    /// means the attachment cannot be opened — it is stored with the
    /// row and authenticated (AAD binds attachment + entry id).
    /// </summary>
    public byte[]? WrappedDek { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
