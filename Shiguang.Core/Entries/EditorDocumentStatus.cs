namespace Shiguang.Core.Entries;

public sealed record EditorDocumentStatus(
    int CharacterCount,
    int WordCount,
    int LineCount,
    bool IsDirty,
    string SaveState,
    int AttachmentCount = 0,
    int TagCount = 0);
