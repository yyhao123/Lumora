using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// Wiring-level companion to <see cref="EditorWebViewGateTests"/>
/// (the state-machine contract lives there; the crash analysis is
/// in that file's header).
///
/// Under the headless host the NativeWebView never gets a platform
/// adapter, so NO page is ever loaded and any InvokeScript call
/// throws InvalidOperationException ("before any page was
/// loaded") — the device crash's exact exception. Running the
/// view's full request flow here therefore proves the wiring keeps
/// every request behind the gate while no page exists: entry loads
/// (the crash path itself), editor commands and text inserts
/// (previously COMPLETELY unguarded — they called InvokeScript
/// directly), and a view-model switch (which must drop the
/// previous entry's queued inserts).
///
/// What this does not prove: the ready-side flush against a real
/// WebView (no adapter exists headless). That side is covered by
/// the gate contract tests plus the view's thin, reviewed wiring.
/// </summary>
public sealed class DiaryEditorViewGateWiringTests
{
    static DiaryEditorViewGateWiringTests()
    {
        ReaderAvaloniaTestHost.EnsureInitialized();
    }

    [Fact]
    public void EditorRequestsBeforeAnyPageLoad_NeverTouchInvokeScript()
    {
        var editor = CreateEditorViewModel();
        DiaryEditorView? view = new DiaryEditorView { DataContext = editor };
        DiaryEditorViewModel? next = null;
        try
        {
            // The crash path: LoadEntry raises
            // EditorDocumentReloadRequested. Twice, as an entry switch
            // during adapter recreation would.
            editor.LoadEntry(Entry("第一篇", 2026, 12, 6));
            editor.LoadEntry(Entry("第二篇", 2026, 12, 6));

            // Previously unguarded one-shot paths (mobile insert bar /
            // menu commands, tappable before the first navigation
            // completes on device).
            editor.RequestEditorCommand("divider");
            editor.RequestTextInsert("2026-12-06");

            // View-model switch: queued inserts for the old entry are
            // dropped by the wiring, the new entry's load is owed.
            next = CreateEditorViewModel();
            view.DataContext = next;
            next.LoadEntry(Entry("第三篇", 2026, 12, 7));
            next.RequestEditorCommand("bold");

            // Reaching here without an exception IS the assertion: any
            // InvokeScript call would have thrown InvalidOperationException
            // synchronously out of the (non-async) gate entry points the
            // handlers call first.
        }
        finally
        {
            // The editor view's {localize:Loc} bindings observe the
            // process-wide localizer. Drop them before a later test
            // switches language on another thread.
            view.DataContext = null;
            editor.Dispose();
            next?.Dispose();
            view = null;
            LocalizationTestHost.ReleaseUiObservers();
        }
    }

    private static DiaryEditorViewModel CreateEditorViewModel()
    {
        return new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
    }

    private static DiaryEntry Entry(string title, int year, int month, int day)
    {
        return new DiaryEntry
        {
            Title = title,
            Content = $"{title} content",
            DiaryDate = new DateOnly(year, month, day),
            CreatedAt = new DateTimeOffset(year, month, day, 9, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(year, month, day, 10, 0, 0, TimeSpan.Zero),
        };
    }
}
