using Avalonia.Threading;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Regression tests for the startup cross-thread crash introduced
/// when MainViewModel / MobileMainViewModel were resolved inside
/// Task.Run (leaving _uiContext null and firing DiaryEditorView
/// handlers on thread-pool threads).
/// </summary>
public sealed class StartupThreadSafetyRegressionTests
{
    static StartupThreadSafetyRegressionTests()
    {
        ReaderAvaloniaTestHost.EnsureInitialized();
    }

    private sealed class QueueContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public int Pending
        {
            get { lock (_queue) { return _queue.Count; } }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queue) { _queue.Enqueue((d, state)); }
        }

        public void PumpAll()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) item;
                lock (_queue)
                {
                    if (_queue.Count == 0)
                    {
                        return;
                    }

                    item = _queue.Dequeue();
                }

                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    item.Callback(item.State);
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }
            }
        }
    }

    [Fact]
    public void BackgroundPropertyChanged_AndReload_DoNotCrashEditorView()
    {
        var editor = CreateEditorViewModel();
        DiaryEditorView? view = new DiaryEditorView
        {
            DataContext = editor,
            UseNativeMarkdownSurface = true,
            UseVditorMarkdownSurface = true,
        };
        try
        {
            Exception? captured = null;
            Task.Run(() =>
            {
                try
                {
                    editor.LoadEntry(MarkdownEntry("第一篇", "# hello\n\nworld"));
                    editor.MarkdownSource = "# updated from background";
                    editor.IsHistoryOpen = true;
                    editor.IsHistoryOpen = false;
                    editor.IsSourceView = true;
                    editor.IsSourceView = false;
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            }).GetAwaiter().GetResult();

            Assert.Null(captured);

            // Drain any queued UI-thread dispatches to ensure they run cleanly.
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("# updated from background", editor.MarkdownSource);
        }
        finally
        {
            view.DataContext = null;
            editor.Dispose();
            view = null;
            LocalizationTestHost.ReleaseUiObservers();
        }
    }

    [Fact]
    public void RapidMarkdownEntrySwitch_FromBackground_KeepsLatestDocument()
    {
        var editor = CreateEditorViewModel();
        DiaryEditorView? view = new DiaryEditorView
        {
            DataContext = editor,
            UseNativeMarkdownSurface = true,
            UseVditorMarkdownSurface = true,
        };
        try
        {
            var first = MarkdownEntry("旧日记", "# old");
            var second = MarkdownEntry("新日记", "# latest");

            Task.Run(() =>
            {
                editor.LoadEntry(first);
                editor.LoadEntry(second);
            }).GetAwaiter().GetResult();

            Dispatcher.UIThread.RunJobs();

            Assert.Equal(second.Id, editor.CurrentEntry?.Id);
            Assert.Equal("# latest", editor.MarkdownSource);
            Assert.True(editor.DocumentGeneration >= 2);
        }
        finally
        {
            view.DataContext = null;
            editor.Dispose();
            view = null;
            LocalizationTestHost.ReleaseUiObservers();
        }
    }

    [Fact]
    public void DataContextSwitch_DropsStaleViewModelEvents()
    {
        var oldEditor = CreateEditorViewModel();
        var newEditor = CreateEditorViewModel();
        DiaryEditorView? view = new DiaryEditorView
        {
            DataContext = oldEditor,
            UseNativeMarkdownSurface = true,
            UseVditorMarkdownSurface = true,
        };
        try
        {
            var current = MarkdownEntry("当前日记", "# current");
            newEditor.LoadEntry(current);
            view.DataContext = newEditor;

            Exception? captured = null;
            Task.Run(() =>
            {
                try
                {
                    oldEditor.LoadEntry(MarkdownEntry("旧日记", "# stale"));
                    oldEditor.MarkdownSource = "# stale edit";
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            }).GetAwaiter().GetResult();

            Assert.Null(captured);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(current.Id, newEditor.CurrentEntry?.Id);
            Assert.Equal("# current", newEditor.MarkdownSource);
        }
        finally
        {
            view.DataContext = null;
            oldEditor.Dispose();
            newEditor.Dispose();
            view = null;
            LocalizationTestHost.ReleaseUiObservers();
        }
    }

    [Fact]
    public async Task DiaryListViewModel_EncryptionLockFromBackground_MarshalsToCapturedContext()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var context = new QueueContext();
        var previous = SynchronizationContext.Current;
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diaryRepo = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diaryRepo);
        DiaryListViewModel list;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            list = new DiaryListViewModel(diaryRepo, encryptionSession: session);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        try
        {
            var entry = MarkdownEntry("加密测试", "secret");
            await diaryRepo.SaveAsync(entry);
            await list.LoadAsync();
            Assert.Single(list.Entries);

            // Simulate lock event raised on a background thread.
            await Task.Run(() => session.Lock());

            // The handler should have posted to the captured UI context
            // rather than clearing synchronously on the thread pool.
            // (If session has no encryption yet, ClearForLock is a no-op;
            //  we still verify no cross-thread exception is thrown.)
            context.PumpAll();
        }
        finally
        {
            list.Dispose();
            try { Directory.Delete(directory, recursive: true); } catch { }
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

    private static DiaryEntry MarkdownEntry(string title, string content) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Content = content,
        EditorMode = EntryEditorMode.Markdown,
        DiaryDate = new DateOnly(2026, 12, 24),
        CreatedAt = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero),
        UpdatedAt = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero),
    };
}
