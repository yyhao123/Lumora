namespace Shiguang.Core.Entities;

public sealed class DiaryTag
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public int EntryCount { get; set; }
}
