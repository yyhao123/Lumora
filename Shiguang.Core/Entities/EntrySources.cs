namespace Shiguang.Core.Entities;

/// <summary>Entry provenance values stored in <see cref="DiaryEntry.Source"/>.</summary>
public static class EntrySources
{
    public const string User = "user";
    public const string Import = "import";

    private const string AiPrefix = "ai:";

    public static string ForAiClient(Guid clientId) => AiPrefix + clientId.ToString("D");

    public static bool TryGetAiClientId(string? source, out Guid clientId)
    {
        clientId = Guid.Empty;
        return source is not null
               && source.StartsWith(AiPrefix, StringComparison.Ordinal)
               && Guid.TryParse(source[AiPrefix.Length..], out clientId);
    }

    public static bool IsAi(string? source) => TryGetAiClientId(source, out _);
}
