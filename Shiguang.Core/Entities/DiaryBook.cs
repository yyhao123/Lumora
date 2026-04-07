namespace Shiguang.Core.Entities;

public sealed class DiaryBook
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "My Diary";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
