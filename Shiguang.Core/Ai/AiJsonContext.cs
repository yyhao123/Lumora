using System.Text.Json.Serialization;

namespace Shiguang.Core.Ai;

/// <summary>Plaintext shape inside the wrapped AI-credential blob. Never persisted unwrapped, never logged.</summary>
public sealed record AiCredentialBlob
{
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; init; } = "";
    [JsonPropertyName("apiKey")] public string ApiKey { get; init; } = "";
    [JsonPropertyName("model")] public string Model { get; init; } = "";
}

/// <summary>One model-requested tool call (OpenAI-compatible shape).</summary>
public sealed record AiToolCallDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("type")] public string Type { get; init; } = "function";
    [JsonPropertyName("function")] public AiToolFunctionCallDto? Function { get; init; }
}

public sealed record AiToolFunctionCallDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    /// <summary>JSON-encoded arguments, exactly as the model produced them.</summary>
    [JsonPropertyName("arguments")] public string Arguments { get; init; } = "{}";
}

/// <summary>OpenAI-compatible chat message (request and response share the shape).</summary>
public sealed record AiChatMessageDto
{
    [JsonPropertyName("role")] public string Role { get; init; } = "";
    [JsonPropertyName("content")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Content { get; init; }
    [JsonPropertyName("tool_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AiToolCallDto>? ToolCalls { get; init; }
    [JsonPropertyName("tool_call_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; init; }
}

/// <summary>Tool definition offered to the model; it decides whether to call.</summary>
public sealed record AiToolDefinitionDto
{
    [JsonPropertyName("type")] public string Type { get; init; } = "function";
    [JsonPropertyName("function")] public AiToolFunctionDefinitionDto Function { get; init; } = new();
}

public sealed record AiToolFunctionDefinitionDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("description")] public string Description { get; init; } = "";
    [JsonPropertyName("parameters")] public System.Text.Json.JsonElement Parameters { get; init; }
}

/// <summary>OpenAI-compatible /chat/completions request. Non-streaming: one request, one answer, cancellable.</summary>
public sealed record AiChatCompletionRequestDto
{
    [JsonPropertyName("model")] public string Model { get; init; } = "";
    [JsonPropertyName("messages")] public List<AiChatMessageDto> Messages { get; init; } = [];
    [JsonPropertyName("temperature")] public double Temperature { get; init; } = 0.3;
    [JsonPropertyName("tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AiToolDefinitionDto>? Tools { get; init; }
    [JsonPropertyName("tool_choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolChoice { get; init; }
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
