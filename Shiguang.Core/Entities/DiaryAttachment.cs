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

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
