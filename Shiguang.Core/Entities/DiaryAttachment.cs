namespace Shiguang.Core.Entities;

public sealed class DiaryAttachment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid DiaryEntryId { get; set; }

    public string FileName { get; set; } = string.Empty;

    public string LocalPath { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
