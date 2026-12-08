using Shiguang.Core.Entries;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// The built-in template set (Phase 2 package B): 7 regular + 3
/// question-style templates. All copy is original. Content uses the
/// editor's stored-HTML format (the same subset the editor produces:
/// h2 / p / ul / blockquote), so a template seeds an entry's Content
/// verbatim. Built-ins are seeded into DiaryTemplates on first use
/// (see <see cref="SqliteTemplateService"/>) with fixed ids derived
/// from their keys, so re-seeding is a no-op.
/// </summary>
internal static class BuiltInTemplates
{
    public static IReadOnlyList<DiaryTemplate> All { get; } =
    [
        new(
            IdFor("morning"), "morning", "晨间计划",
            """
            <h2>今日最重要的一件事</h2>
            <p></p>
            <h2>三件想推进的小事</h2>
            <ul><li></li><li></li><li></li></ul>
            <h2>此刻的心情与身体状态</h2>
            <p></p>
            <h2>一句给今天的话</h2>
            <blockquote><p></p></blockquote>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 0, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("evening"), "evening", "晚间复盘",
            """
            <h2>今天发生了什么</h2>
            <p></p>
            <h2>做得好的一件事</h2>
            <p></p>
            <h2>有点遗憾的一件事</h2>
            <p></p>
            <h2>明天想调整的一点</h2>
            <p></p>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 1, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("weekly"), "weekly", "周记",
            """
            <h2>本周高光时刻</h2>
            <p></p>
            <h2>本周低谷与消耗</h2>
            <p></p>
            <h2>本周学到的东西</h2>
            <p></p>
            <h2>下周的三个关键词</h2>
            <ul><li></li><li></li><li></li></ul>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 2, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("monthly"), "monthly", "月度回顾",
            """
            <h2>这个月的关键词</h2>
            <p></p>
            <h2>最值得记住的三件事</h2>
            <ul><li></li><li></li><li></li></ul>
            <h2>悄悄变好的地方</h2>
            <p></p>
            <h2>下个月想尝试的一件事</h2>
            <p></p>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 3, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("travel"), "travel", "旅行日记",
            """
            <h2>今天去了哪里</h2>
            <p></p>
            <h2>最惊艳的一个瞬间</h2>
            <p></p>
            <h2>吃到的好味道</h2>
            <p></p>
            <h2>路上遇到的人与事</h2>
            <p></p>
            <h2>花费小记</h2>
            <p></p>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 4, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("reading"), "reading", "读书笔记",
            """
            <h2>今天读了什么</h2>
            <p>书名 / 章节：</p>
            <h2>打动我的一段话</h2>
            <blockquote><p></p></blockquote>
            <h2>我的想法</h2>
            <p></p>
            <h2>想记住的一个词或一个观点</h2>
            <p></p>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 5, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("gratitude"), "gratitude", "感恩日记",
            """
            <h2>今天想感谢的人</h2>
            <p></p>
            <h2>一件微小但美好的事</h2>
            <p></p>
            <h2>想对自己说的一句谢谢</h2>
            <p></p>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 6, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("three-things"), "three-things", "三件小事",
            """
            <h2>第一件小事</h2>
            <p>发生了什么？当时是什么感觉？</p>
            <h2>第二件小事</h2>
            <p>发生了什么？为什么偏偏记住了它？</p>
            <h2>第三件小事</h2>
            <p>发生了什么？如果重来一次，会有什么不同？</p>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 7, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("daily-review"), "daily-review", "今日复盘",
            """
            <h2>今天的时间花在了哪里？</h2>
            <p></p>
            <h2>哪件事最值得？哪件事最不值得？</h2>
            <p></p>
            <h2>今天有什么情绪反复出现？它在提醒什么？</h2>
            <p></p>
            <h2>如果今天可以重来，会改哪一个选择？</h2>
            <p></p>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 8, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("heart-questions"), "heart-questions", "心事问答",
            """
            <h2>最近心里悬着的一件事是什么？</h2>
            <p></p>
            <h2>它最坏会怎样？真的发生时，我能怎么办？</h2>
            <p></p>
            <h2>如果把这件事讲给最信任的人，他会说什么？</h2>
            <p></p>
            <h2>今晚能为它做的最小一步是什么？</h2>
            <p></p>
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 9, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
    ];

    /// <summary>Deterministic id for a built-in key, so seeding is idempotent.</summary>
    public static Guid IdFor(string key)
    {
        // Simple stable hash (FNV-1a over the key) folded into a Guid.
        var hash = 1469598103934665603UL;
        foreach (var ch in "shiguang-template:" + key)
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }

        var bytes = new byte[16];
        BitConverter.GetBytes(hash).CopyTo(bytes, 0);
        BitConverter.GetBytes(hash ^ 0x9E3779B97F4A7C15UL).CopyTo(bytes, 8);
        return new Guid(bytes);
    }
}
