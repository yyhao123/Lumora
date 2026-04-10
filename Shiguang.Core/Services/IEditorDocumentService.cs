using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IEditorDocumentService
{
    EditorDocumentStatus GetStatus(string content, bool isDirty);

    string ToEditableHtml(string storedContent);

    string NormalizeStoredHtml(string editorHtml);
}
