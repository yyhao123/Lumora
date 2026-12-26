namespace Shiguang.Core.Entries;

public sealed record DiaryArchiveNode(
    string Id,
    string Title,
    DiaryArchiveNodeKind Kind,
    int Count,
    Guid? EntryId,
    DateOnly? Date,
    IReadOnlyList<DiaryArchiveNode> Children,
    Guid DirectoryId = default);
