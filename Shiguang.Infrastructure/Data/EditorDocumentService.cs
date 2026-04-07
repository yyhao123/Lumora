using System.Text.RegularExpressions;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

public sealed partial class EditorDocumentService : IEditorDocumentService
{
    public EditorDocumentStatus GetStatus(string markdown, bool isDirty)
    {
        var lines = string.IsNullOrEmpty(markdown) ? 1 : markdown.Split('\n').Length;
        var words = WordRegex().Matches(markdown).Count;

        return new EditorDocumentStatus(
            markdown.Length,
            words,
            lines,
            isDirty,
            isDirty ? "Unsaved" : "Saved");
    }

    [GeneratedRegex(@"\S+")]
    private static partial Regex WordRegex();
}
