using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.App.Theming;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The reading view's state (Phase 2 package F): one entry rendered
/// as a standalone read-only document — no editing tools, just the
/// typeset content. Rich-text entries resolve their stored HTML
/// through the document service (attachment images become data URIs);
/// Markdown entries render through the Markdown render service. The
/// document carries the active theme palette and the user's editor
/// font settings.
/// </summary>
public sealed class ReadingViewModel : LocalizedViewModelBase
{
    private ReadingViewModel(string title, string metaText, string documentHtml, IFuXLocalizer localizer)
        : base(localizer)
    {
        Title = title;
        MetaText = metaText;
        DocumentHtml = documentHtml;
    }

    public string Title { get; }

    public string MetaText { get; }

    /// <summary>The full standalone HTML document for the reading WebView.</summary>
    public string DocumentHtml { get; }

    public static ReadingViewModel Create(
        DiaryEntry entry,
        IEditorDocumentService documentService,
        IMarkdownRenderService markdownRenderer,
        EditorPalette palette,
        string fontFamily,
        int fontSize,
        IFuXLocalizer? localizer = null)
    {
        var l = localizer ?? LocalizationService.Instance;
        var fragment = entry.EditorMode == EntryEditorMode.Markdown
            ? markdownRenderer.RenderPreview(entry.Content)
            : documentService.ToEditableHtml(entry.Content);
        var document = HtmlDocumentBuilder.BuildReadingDocument(fragment, palette, fontFamily, fontSize);
        var title = UiFormat.Title(l, entry.Title);
        var meta = UiFormat.DateWithWeekday(l, entry.DiaryDate);
        return new ReadingViewModel(title, meta, document, l);
    }
}
