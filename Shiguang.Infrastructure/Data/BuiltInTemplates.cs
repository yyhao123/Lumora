using Shiguang.Core.Entries;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// The built-in template set (Phase 2 package B): 7 regular + 3
/// question-style templates. All copy is original. Content uses the
/// Markdown — the canonical stored format — so a template seeds a
/// new entry's Content verbatim. (Installs seeded before the
/// Markdown-unique switch hold HTML rows under the same ids; those
/// are converted when applied, see TemplateContent.ToMarkdown.) Built-ins are seeded into DiaryTemplates on first use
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
            ## 今日最重要的一件事


            ## 三件想推进的小事

            - 
            - 
            - 

            ## 此刻的心情与身体状态


            ## 一句给今天的话

            > 
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 0, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("evening"), "evening", "晚间复盘",
            """
            ## 今天发生了什么


            ## 做得好的一件事


            ## 有点遗憾的一件事


            ## 明天想调整的一点
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 1, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("weekly"), "weekly", "周记",
            """
            ## 本周高光时刻


            ## 本周低谷与消耗


            ## 本周学到的东西


            ## 下周的三个关键词

            - 
            - 
            - 
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 2, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("monthly"), "monthly", "月度回顾",
            """
            ## 这个月的关键词


            ## 最值得记住的三件事

            - 
            - 
            - 

            ## 悄悄变好的地方


            ## 下个月想尝试的一件事
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 3, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("travel"), "travel", "旅行日记",
            """
            ## 今天去了哪里


            ## 最惊艳的一个瞬间


            ## 吃到的好味道


            ## 路上遇到的人与事


            ## 花费小记
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 4, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("reading"), "reading", "读书笔记",
            """
            ## 今天读了什么

            书名 / 章节：

            ## 打动我的一段话

            > 

            ## 我的想法


            ## 想记住的一个词或一个观点
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 5, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("gratitude"), "gratitude", "感恩日记",
            """
            ## 今天想感谢的人


            ## 一件微小但美好的事


            ## 想对自己说的一句谢谢
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 6, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("three-things"), "three-things", "三件小事",
            """
            ## 第一件小事

            发生了什么？当时是什么感觉？

            ## 第二件小事

            发生了什么？为什么偏偏记住了它？

            ## 第三件小事

            发生了什么？如果重来一次，会有什么不同？
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 7, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("daily-review"), "daily-review", "今日复盘",
            """
            ## 今天的时间花在了哪里？


            ## 哪件事最值得？哪件事最不值得？


            ## 今天有什么情绪反复出现？它在提醒什么？


            ## 如果今天可以重来，会改哪一个选择？
            """,
            IsBuiltIn: true, IsDefault: false, SortOrder: 8, CreatedAt: DateTimeOffset.MinValue, UpdatedAt: DateTimeOffset.MinValue),
        new(
            IdFor("heart-questions"), "heart-questions", "心事问答",
            """
            ## 最近心里悬着的一件事是什么？


            ## 它最坏会怎样？真的发生时，我能怎么办？


            ## 如果把这件事讲给最信任的人，他会说什么？


            ## 今晚能为它做的最小一步是什么？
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
