using System.Text.Json.Serialization;

namespace Shiguang.Core.Ai;

/// <summary>Plaintext shape inside the wrapped AI-credential blob. Never persisted unwrapped, never logged.</summary>
public sealed record AiCredentialBlob
{
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; init; } = "";
    [JsonPropertyName("apiKey")] public string ApiKey { get; init; } = "";
    [JsonPropertyName("model")] public string Model { get; init; } = "";
}

/// <summary>OpenAI-compatible chat message (request and response share the shape).</summary>
public sealed record AiChatMessageDto
{
    [JsonPropertyName("role")] public string Role { get; init; } = "";
    [JsonPropertyName("content")] public string Content { get; init; } = "";
}

/// <summary>OpenAI-compatible /chat/completions request. Non-streaming: one request, one answer, cancellable.</summary>
public sealed record AiChatCompletionRequestDto
{
    [JsonPropertyName("model")] public string Model { get; init; } = "";
    [JsonPropertyName("messages")] public List<AiChatMessageDto> Messages { get; init; } = [];
    [JsonPropertyName("temperature")] public double Temperature { get; init; } = 0.3;
}

public sealed record AiChatChoiceDto
{
    [JsonPropertyName("message")] public AiChatMessageDto? Message { get; init; }
}

public sealed record AiChatCompletionResponseDto
{
    [JsonPropertyName("choices")] public List<AiChatChoiceDto>? Choices { get; init; }
}

/// <summary>One organize suggestion as returned by the model (JSON only, parsed locally).</summary>
public sealed record AiOrganizeSuggestionDto
{
    [JsonPropertyName("index")] public int Index { get; init; }
    [JsonPropertyName("tags")] public List<string>? Tags { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("summary")] public string? Summary { get; init; }
}

public sealed record AiOrganizeResponseDto
{
    [JsonPropertyName("suggestions")] public List<AiOrganizeSuggestionDto>? Suggestions { get; init; }
}

/// <summary>
/// One local audit line: when, which tier, which local tools ran,
/// how many items, which provider host. Never body text, never the
/// key, never the question.
/// </summary>
public sealed record AiAuditEntryDto
{
    [JsonPropertyName("at")] public string At { get; init; } = "";
    [JsonPropertyName("level")] public string Level { get; init; } = "";
    [JsonPropertyName("feature")] public string Feature { get; init; } = "";
    [JsonPropertyName("tools")] public List<string> Tools { get; init; } = [];
    [JsonPropertyName("entries")] public int Entries { get; init; }
    [JsonPropertyName("snippets")] public int Snippets { get; init; }
    [JsonPropertyName("transactions")] public int Transactions { get; init; }
    [JsonPropertyName("providerHost")] public string ProviderHost { get; init; } = "";
    [JsonPropertyName("outcome")] public string Outcome { get; init; } = "";
}

/// <summary>Source-generated JSON for every AI DTO (trimming / IL2026 rule: no reflection serialization).</summary>
[JsonSerializable(typeof(AiCredentialBlob))]
[JsonSerializable(typeof(AiChatCompletionRequestDto))]
[JsonSerializable(typeof(AiChatCompletionResponseDto))]
[JsonSerializable(typeof(AiOrganizeResponseDto))]
[JsonSerializable(typeof(AiAuditEntryDto))]
public sealed partial class AiJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
