using Microsoft.Data.Sqlite;
using Shiguang.App.ViewModels;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entries;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Markdown-unique format + wysiwyg acceptance: lazy conversion
/// with pre-conversion snapshot, measured loss list, undo /
/// history restore, snapshot repository (encryption, retention,
/// decryption-failed rows), template normalization and the
/// converter improvements the loss analyzer relies on.
/// </summary>
public sealed class MarkdownUniqueTests
{
    private sealed class FakeSnapshotRepository : IEntrySnapshotRepository
    {
        public List<EntrySnapshot> Snapshots { get; } = [];

        public Task<EntrySnapshot> CreateAsync(
            Guid entryId, EntrySnapshotReason reason, EntryEditorMode editorMode,
            string title, string content, CancellationToken cancellationToken = default)
        {
            var snapshot = new EntrySnapshot(
                Guid.NewGuid(), entryId, DateTimeOffset.UtcNow, reason, editorMode, title, content);
            Snapshots.Add(snapshot);
            return Task.FromResult(snapshot);
        }

        public Task<IReadOnlyList<EntrySnapshot>> ListByEntryAsync(
            Guid entryId, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<EntrySnapshot> result = Snapshots
                .Where(snapshot => snapshot.EntryId == entryId)
                .OrderByDescending(snapshot => snapshot.CreatedAt)
                .ToList();
            return Task.FromResult(result);
        }
    }

    private static DiaryEditorViewModel CreateEditor(
        FakeDiaryRepository repository, FakeSnapshotRepository snapshots)
    {
        return new DiaryEditorViewModel(
            repository,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository(),
            markdownRenderer: new MarkdownRenderService(),
            snapshotRepository: snapshots);
    }

    [Fact]
    public async Task LazyConversion_SnapshotsEditedRichState_ThenUndoRestoresIt()
    {
        var repository = new FakeDiaryRepository();
        var snapshots = new FakeSnapshotRepository();
        var editor = CreateEditor(repository, snapshots);
        var entry = new DiaryEntry { Title = "旧篇", Content = "<p>原文</p>" };
        editor.LoadEntry(entry);

        // Open/list/read: zero change, no snapshot, no banner.
        Assert.Empty(snapshots.Snapshots);
        Assert.False(editor.IsConversionBannerVisible);

        editor.UpdateEditorHtml("<p>原文，<u>下划线</u>改动</p>");
        Assert.True(editor.IsConversionBannerVisible);
        Assert.Contains("下划线", editor.ConversionBannerText);

        await editor.SaveAsync();
        Assert.True(editor.IsMarkdownMode);
        Assert.Equal(EntryEditorMode.Markdown, entry.EditorMode);
        Assert.Contains("原文，下划线改动", entry.Content);
        var snapshot = Assert.Single(snapshots.Snapshots);
        Assert.Equal(EntrySnapshotReason.BeforeMarkdownConversion, snapshot.Reason);
        Assert.Equal("<p>原文，<u>下划线</u>改动</p>", snapshot.Content);
        Assert.True(editor.IsConvertedNoticeVisible);

        await editor.UndoConversionCommand.ExecuteAsync(null);
        Assert.False(editor.IsMarkdownMode);
        Assert.True(editor.IsLegacyRichText);
        Assert.Equal("<p>原文，<u>下划线</u>改动</p>", entry.Content);
        Assert.Equal(EntryEditorMode.RichText, entry.EditorMode);
        // Restore snapshotted the converted state first.
        Assert.Equal(2, snapshots.Snapshots.Count);
        Assert.Equal(EntrySnapshotReason.BeforeRestore, snapshots.Snapshots[1].Reason);
    }

    [Fact]
    public async Task HistoryRestore_SnapshotsCurrentStateFirst()
    {
        var repository = new FakeDiaryRepository();
        var snapshots = new FakeSnapshotRepository();
        var editor = CreateEditor(repository, snapshots);
        var entry = new DiaryEntry
        {
            Title = "t",
            Content = "新版正文",
            EditorMode = EntryEditorMode.Markdown,
        };
        editor.LoadEntry(entry);
        var old = await snapshots.CreateAsync(
            entry.Id, EntrySnapshotReason.BeforeMarkdownConversion,
            EntryEditorMode.RichText, "旧标题", "<p>旧正文</p>");

        await editor.OpenHistoryCommand.ExecuteAsync(null);
        Assert.True(editor.IsHistoryOpen);
        var item = Assert.Single(editor.HistoryItems);
        await editor.RestoreSnapshotCommand.ExecuteAsync(item);

        Assert.Equal("<p>旧正文</p>", entry.Content);
        Assert.Equal("旧标题", entry.Title);
        Assert.Equal(EntryEditorMode.RichText, entry.EditorMode);
        Assert.Contains(snapshots.Snapshots, snapshot =>
            snapshot.Reason == EntrySnapshotReason.BeforeRestore
            && snapshot.Content == "新版正文");
        Assert.Equal(old.Id, item.Snapshot.Id);
    }

    [Fact]
    public void LossAnalyzer_LosslessForEditorProducedHtml()
    {
        var html = "<h2>标题</h2><p>正文<strong>粗</strong><em>斜</em><s>删</s></p>"
            + "<ul><li>一</li><li>二</li></ul><blockquote><p>引</p></blockquote>"
            + "<pre><code class=\"language-csharp\">var x = 1;</code></pre>"
            + "<table><tr><th>甲</th></tr><tr><td>乙</td></tr></table>"
            + "<p><img src=\"attachments/e/a.png\" alt=\"图\" data-shiguang-src=\"attachments/e/a.png\"></p>"
            + "<p><a class=\"shiguang-attachment\" data-shiguang-attachment=\"id\" href=\"attachments/e/f.pdf\">f.pdf</a></p>";

        Assert.Empty(RichTextLossAnalyzer.Analyze(html));
    }

    [Fact]
    public void LossAnalyzer_CountsRealLossesOnly()
    {
        var html = "<p><u>一</u><u>二</u> <span style=\"color:#f00\">红</span></p>"
            + "<ul><li>外<ul><li>内</li></ul></li></ul>"
            + "<table><tr><td colspan=\"2\" align=\"center\">合</td></tr></table>";

        var losses = RichTextLossAnalyzer.Analyze(html);

        Assert.Contains(losses, loss => loss.Kind == RichTextLossKind.Underline && loss.Count == 2);
        Assert.Contains(losses, loss => loss.Kind == RichTextLossKind.InlineStyle && loss.Count == 1);
        Assert.Contains(losses, loss => loss.Kind == RichTextLossKind.NestedList && loss.Count == 1);
        Assert.Contains(losses, loss => loss.Kind == RichTextLossKind.TableMergedCells && loss.Count == 1);
        Assert.Contains(losses, loss => loss.Kind == RichTextLossKind.TableAlignment && loss.Count == 1);
        Assert.Contains(losses, loss => loss.Kind == RichTextLossKind.TableForcedHeader && loss.Count == 1);
    }

    [Fact]
    public void ConvertBody_PreservesH4CodeLanguageAltAndHeadingInline()
    {
        var html = "<h4>小节 <strong>重点</strong></h4>"
            + "<pre><code class=\"language-python\">print(1)</code></pre>"
            + "<p><img src=\"x.png\" alt=\"海边\" data-shiguang-src=\"attachments/e/sea.png\"></p>"
            + "<blockquote><p>引用 <em>斜</em></p></blockquote>";

        var markdown = EntryMarkdownExporter.ConvertBody(html);

        Assert.Contains("#### 小节 **重点**", markdown);
        Assert.Contains("```python", markdown);
        Assert.Contains("![海边](attachments/e/sea.png)", markdown);
        Assert.Contains("> 引用 *斜*", markdown);
    }

    [Fact]
    public void TemplateContent_LegacyHtmlConverts_MarkdownUntouched()
    {
        Assert.Equal("## 标题\n\n正文", TemplateContent.ToMarkdown("<h2>标题</h2><p>正文</p>"));
        Assert.Equal("## 标题\n\n正文", TemplateContent.ToMarkdown("## 标题\n\n正文"));
        Assert.Equal(string.Empty, TemplateContent.ToMarkdown(null));
    }

    [Fact]
    public async Task SnapshotRepository_RetentionCap_AndRoundTrip()
    {
        var (repository, _) = CreateSnapshotRepository();
        var entryId = Guid.NewGuid();
        for (var i = 0; i < IEntrySnapshotRepository.MaxSnapshotsPerEntry + 3; i++)
        {
            await repository.CreateAsync(
                entryId, EntrySnapshotReason.BeforeRestore,
                EntryEditorMode.Markdown, "t" + i, "body" + i);
        }

        var listed = await repository.ListByEntryAsync(entryId);
        Assert.Equal(IEntrySnapshotRepository.MaxSnapshotsPerEntry, listed.Count);
        Assert.Equal("body12", listed[0].Content);
        Assert.All(listed, snapshot => Assert.False(snapshot.DecryptionFailed));
    }

    [Fact]
    public async Task SnapshotRepository_LockedDiary_RefusesPlaintextSnapshot()
    {
        var (repository, _) = CreateSnapshotRepository();
        repository.EncryptionSession = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            IsUnlocked = false,
        };

        await Assert.ThrowsAsync<DiaryEncryptionLockedException>(() =>
            repository.CreateAsync(
                Guid.NewGuid(), EntrySnapshotReason.BeforeMarkdownConversion,
                EntryEditorMode.RichText, "t", "<p>x</p>"));
    }

    [Fact]
    public async Task SnapshotRepository_TamperedPayload_ListedAsDecryptionFailed_NeverOverwritten()
    {
        var (repository, databasePath) = CreateSnapshotRepository();
        var entryId = Guid.NewGuid();
        var created = await repository.CreateAsync(
            entryId, EntrySnapshotReason.BeforeMarkdownConversion,
            EntryEditorMode.RichText, "t", "<p>原文</p>");

        await using (var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE EntrySnapshots SET Payload = 'not-json' WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", created.Id.ToString());
            await command.ExecuteNonQueryAsync();
        }

        var listed = await repository.ListByEntryAsync(entryId);
        var row = Assert.Single(listed);
        Assert.True(row.DecryptionFailed);
        Assert.Equal(string.Empty, row.Content);
    }

    [Fact]
    public async Task SchemaV17_EntrySnapshotsTableExists()
    {
        var (_, databasePath) = CreateSnapshotRepository();
        await DatabaseMigrator.EnsureMigratedAsync(databasePath);

        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(18, Convert.ToInt32(await command.ExecuteScalarAsync()));
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='EntrySnapshots';";
        Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public void WordCount_MarkdownMarkersDoNotCount()
    {
        var markdown = "# 标题\n\n正文 **粗体** [链接](https://example.com)\n\n- 列表项";
        var rich = "<h2>标题</h2><p>正文 <strong>粗体</strong> 链接</p><ul><li>列表项</li></ul>";

        Assert.Equal(
            TextStatistics.CountWords(rich, EntryEditorMode.RichText),
            TextStatistics.CountWords(markdown, EntryEditorMode.Markdown));
    }

    private static (SqliteEntrySnapshotRepository Repository, string DatabasePath) CreateSnapshotRepository()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "shiguang-mdunique-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "diary.db");
        return (new SqliteEntrySnapshotRepository(new StorageOptions(databasePath)), databasePath);
    }
}
