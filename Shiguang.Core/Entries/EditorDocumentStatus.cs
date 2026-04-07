namespace Shiguang.Core.Entries;

public sealed record EditorDocumentStatus(
    int CharacterCount,
    int WordCount,
    int LineCount,
    bool IsDirty,
    string SaveState);
