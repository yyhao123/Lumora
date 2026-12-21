using System.Text.Json;

namespace Shiguang.Core.Ai;

/// <summary>
/// Tool definitions offered to the model. The model decides
/// whether a question needs the user's data at all: general
/// questions are answered directly with no tool call and no
/// personal data attached. The user's privacy tier is the ceiling
/// on which tools exist — L0 aggregates, L1 + titles, L2 + search
/// snippets. The password vault is never a tool. Every tool call
/// is previewed and approved by the user before its result is
/// sent back.
/// </summary>
public static class AiTools
{
    public static IReadOnlyList<AiToolDefinitionDto> DefinitionsFor(
        AiPrivacyLevel ceiling)
    {
        var tools = new List<AiToolDefinitionDto>
        {
            Define("accounting_stats",
                "用户某年的记账统计：总收入、总支出、结余、月度与分类汇总，金额由本地算好。问花钱、收入、预算、记账时调用。",
                YearParams()),
            Define("diary_stats",
                "用户某年的日记统计：篇数、字数、活跃天数、心情分布。问写了多少日记、心情时调用。",
                YearParams()),
        };
        if (ceiling >= AiPrivacyLevel.L1Titles)
        {
            tools.Add(Define("diary_titles",
                "用户某年的日记标题列表（日期+标题+分类+心情）。问今年做了什么、回顾日记时调用。",
                YearParams()));
        }

        if (ceiling >= AiPrivacyLevel.L2Snippets)
        {
            tools.Add(Define("search_diary",
                "按关键词检索用户日记正文片段。问具体事件、人物、地点细节时调用，query 给核心关键词。",
                Params(("query", "string", "检索关键词"))));
        }

        return tools;
    }

    private static AiToolDefinitionDto Define(
        string name, string description, JsonElement parameters) => new()
    {
        Function = new AiToolFunctionDefinitionDto
        {
            Name = name,
            Description = description,
            Parameters = parameters,
        },
    };

    private static JsonElement YearParams() =>
        Params(("year", "integer", "年份，如 2026；不填为今年"));

    private static JsonElement Params(
        params (string Name, string Type, string Description)[] properties)
    {
        var props = string.Join(",", properties.Select(p =>
            $"\"{p.Name}\":{{\"type\":\"{p.Type}\",\"description\":\"{p.Description}\"}}"));
        using var doc = JsonDocument.Parse(
            $"{{\"type\":\"object\",\"properties\":{{{props}}}}}");
        return doc.RootElement.Clone();
    }

    /// <summary>Parses one tool call's arguments; malformed JSON yields defaults, never throws.</summary>
    public static (int? Year, string? Query) ParseArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(arguments);
            int? year = doc.RootElement.TryGetProperty("year", out var y)
                && y.TryGetInt32(out var yearValue)
                    ? yearValue
                    : null;
            var query = doc.RootElement.TryGetProperty("query", out var q)
                && q.ValueKind == JsonValueKind.String
                    ? q.GetString()
                    : null;
            return (year, query);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
