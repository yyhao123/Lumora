using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Shiguang.Core.Ai;

/// <summary>Honest failure classes for one AI request; the UI maps each to plain copy.</summary>
public enum AiChatErrorKind
{
    /// <summary>401/403: key wrong or no permission.</summary>
    Auth,

    /// <summary>429: provider rate limit / quota.</summary>
    RateLimited,

    /// <summary>Other non-2xx from the provider.</summary>
    Provider,

    /// <summary>DNS/connect/TLS failure — nothing reached the provider.</summary>
    Network,

    /// <summary>Local timeout elapsed.</summary>
    Timeout,

    /// <summary>2xx but no usable answer text.</summary>
    EmptyResponse,

    /// <summary>Base URL is not a valid absolute http(s) URL.</summary>
    InvalidEndpoint,
}

/// <summary>
/// One failed AI request. Carries only the error class and HTTP
/// status — never the key, never the request/response body (provider
/// error bodies can echo request content).
/// </summary>
public sealed class AiChatException(AiChatErrorKind kind, int? statusCode = null)
    : Exception($"AI request failed: {kind} ({statusCode?.ToString() ?? "-"})")
{
    public AiChatErrorKind Kind { get; } = kind;
    public int? StatusCode { get; } = statusCode;
}

/// <summary>One completion: answer text, or tool calls the model wants run locally.</summary>
public sealed record AiCompletionResult(
    string? Content, IReadOnlyList<AiToolCallDto> ToolCalls);

public interface IAiChatClient
{
    /// <summary>
    /// One completion with tools offered. Only the messages given
    /// here leave the device; the model decides whether to answer
    /// directly or request a local tool. Tool results are sent back
    /// by the caller only after user approval.
    /// </summary>
    Task<AiCompletionResult> CompleteWithToolsAsync(
        AiCredentials credentials,
        IReadOnlyList<AiChatMessageDto> messages,
        IReadOnlyList<AiToolDefinitionDto> tools,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// One non-streaming completion. Throws <see cref="AiChatException"/>
    /// on failure and <see cref="OperationCanceledException"/> when the
    /// caller's token is cancelled (user pressed stop).
    /// </summary>
    Task<string> CompleteAsync(
        AiCredentials credentials,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// OpenAI-compatible /chat/completions client (BYOK: the request goes
/// from this device straight to the user's provider; Shiguang has no
/// server in between). Standard POST, so Android's default handler is
/// fine — no custom HTTP method is used. Nothing here logs the key,
/// the prompts, or the answer.
/// </summary>
public sealed class OpenAiCompatibleChatClient : IAiChatClient
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    public OpenAiCompatibleChatClient(
        HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        _http = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        _timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>Normalizes a user-typed base URL to the completions endpoint.</summary>
    public static Uri ResolveEndpoint(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new AiChatException(AiChatErrorKind.InvalidEndpoint);
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            path += "/chat/completions";
        }

        return new UriBuilder(uri) { Path = path, Query = string.Empty }.Uri;
    }

    public async Task<string> CompleteAsync(
        AiCredentials credentials,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default)
    {
        var result = await CompleteWithToolsAsync(
            credentials,
            [
                new AiChatMessageDto { Role = "system", Content = systemPrompt },
                new AiChatMessageDto { Role = "user", Content = userPrompt },
            ],
            [],
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result.Content))
        {
            throw new AiChatException(AiChatErrorKind.EmptyResponse);
        }

        return result.Content.Trim();
    }

    public async Task<AiCompletionResult> CompleteWithToolsAsync(
        AiCredentials credentials,
        IReadOnlyList<AiChatMessageDto> messages,
        IReadOnlyList<AiToolDefinitionDto> tools,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var endpoint = ResolveEndpoint(credentials.BaseUrl);
        var request = new AiChatCompletionRequestDto
        {
            Model = credentials.Model,
            Messages = messages.ToList(),
            Tools = tools.Count == 0 ? null : tools.ToList(),
            ToolChoice = tools.Count == 0 ? null : "auto",
        };
        var json = JsonSerializer.Serialize(
            request, AiJsonContext.Default.AiChatCompletionRequestDto);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", credentials.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(message, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new AiChatException(AiChatErrorKind.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new AiChatException(AiChatErrorKind.Network);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new AiChatException(
                    response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                            => AiChatErrorKind.Auth,
                        HttpStatusCode.TooManyRequests => AiChatErrorKind.RateLimited,
                        _ => AiChatErrorKind.Provider,
                    },
                    (int)response.StatusCode);
            }

            string body;
            try
            {
                body = await response.Content
                    .ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw new AiChatException(AiChatErrorKind.Timeout);
            }

            AiChatCompletionResponseDto? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(
                    body, AiJsonContext.Default.AiChatCompletionResponseDto);
            }
            catch (JsonException)
            {
                throw new AiChatException(AiChatErrorKind.EmptyResponse);
            }

            var messageDto = parsed?.Choices?.FirstOrDefault()?.Message;
            var toolCalls = messageDto?.ToolCalls?
                .Where(c => c.Function is not null
                    && !string.IsNullOrWhiteSpace(c.Function.Name))
                .ToList() ?? [];
            var answer = messageDto?.Content?.Trim();
            if (toolCalls.Count == 0 && string.IsNullOrWhiteSpace(answer))
            {
                throw new AiChatException(AiChatErrorKind.EmptyResponse);
            }

            return new AiCompletionResult(
                string.IsNullOrWhiteSpace(answer) ? null : answer, toolCalls);
        }
    }
}
