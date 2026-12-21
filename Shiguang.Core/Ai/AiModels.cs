namespace Shiguang.Core.Ai;

/// <summary>
/// Privacy tiers for anything that leaves the device toward the
/// user's own AI provider (AI接入方案 L0–L3). The tier is chosen by
/// the user / local routing rules — never by the model.
/// </summary>
public enum AiPrivacyLevel
{
    /// <summary>Aggregates only: totals, category shares, counts, mood distribution.</summary>
    L0Aggregate = 0,

    /// <summary>L0 + diary titles, dates, categories, moods.</summary>
    L1Titles = 1,

    /// <summary>L1 + locally retrieved diary snippets (truncated). Every send is previewed and confirmed first.</summary>
    L2Snippets = 2,

    /// <summary>Whole entries / per-transaction detail. Forbidden by default; no code path builds it.</summary>
    L3Raw = 3,
}

/// <summary>
/// The single BYOK "AI channel" (dsh-go model-channel shape: the key
/// is entered once and shared by chat, organize and any future AI
/// feature). The whole triple lives inside platform custody — the
/// base URL can embed an account path, so it is treated as secret
/// material too and never enters settings, sync or logs.
/// </summary>
public sealed record AiCredentials(string BaseUrl, string ApiKey, string Model)
{
    /// <summary>Host only, for honest "data goes to X" copy and the audit log. Never the full URL.</summary>
    public string ProviderHost =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
}

/// <summary>One diary source cited under an AI answer; tapping opens the entry.</summary>
public sealed record AiSource(Guid EntryId, DateOnly Date, string Title);

/// <summary>
/// The exact payload prepared for one send, shown to the user before
/// anything leaves the device (mandatory confirmation at L2).
/// <see cref="PayloadText"/> is byte-for-byte the context block that
/// will be sent; <see cref="Sources"/> never leaves the device.
/// </summary>
public sealed record AiSendPreview(
    AiPrivacyLevel Level,
    string PayloadText,
    IReadOnlyList<AiSource> Sources,
    IReadOnlyList<string> ToolNames,
    int DiaryEntryCount,
    int SnippetCount,
    int TransactionCount);

/// <summary>Thrown when a payload above the allowed tier is requested (L3).</summary>
public sealed class AiPrivacyLevelForbiddenException(AiPrivacyLevel level)
    : Exception($"AI privacy level {level} is forbidden.")
{
    public AiPrivacyLevel Level { get; } = level;
}
