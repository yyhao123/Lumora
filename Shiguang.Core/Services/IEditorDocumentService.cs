using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IEditorDocumentService
{
    EditorDocumentStatus GetStatus(string markdown, bool isDirty);
}
