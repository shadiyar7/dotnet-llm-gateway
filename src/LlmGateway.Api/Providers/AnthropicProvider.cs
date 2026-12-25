using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Observability;

namespace LlmGateway.Api.Providers;

public sealed class AnthropicProvider : ILlmProvider
{
    private const string AnthropicVersion = "2023-06-01";
    private readonly HttpClient _httpClient;
    private readonly ProviderConfig _config;

    public AnthropicProvider(HttpClient httpClient, ProviderConfig config)
    {
        _httpClient = httpClient;
        _config = config;
    }

    public string Name => _config.Name;

    public ProviderKind Kind => ProviderKind.Anthropic;

    public string DefaultModel => string.IsNullOrWhiteSpace(_config.DefaultModel)
        ? "claude-3-5-sonnet-latest"
        : _config.DefaultModel;

    public async Task<ProviderCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        var model = ResolveModel(request);
        using var message = BuildHttpRequest(request, model, stream: false);
        using var response = await _httpClient.SendAsync(message, ct);
        await EnsureSuccessAsync(response, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        var contentBuilder = new StringBuilder();
        if (doc.RootElement.TryGetProperty("content", out var contentArr))
        {
            foreach (var item in contentArr.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                {
                    contentBuilder.Append(textEl.GetString());
                }
            }
        }

        var content = contentBuilder.ToString();
        var promptTokens = ModelPricingCatalog.EstimatePromptTokens(request.Messages);
        var completionTokens = ModelPricingCatalog.EstimateTokens(content);

        if (doc.RootElement.TryGetProperty("usage", out var usageEl))
        {
            if (usageEl.TryGetProperty("input_tokens", out var inputTokens))
            {
                promptTokens = inputTokens.GetInt32();
            }

            if (usageEl.TryGetProperty("output_tokens", out var outputTokens))
            {
                completionTokens = outputTokens.GetInt32();
            }
        }

        return new ProviderCompletionResult(model, content, "stop", promptTokens, completionTokens);
    }

    public async IAsyncEnumerable<ProviderStreamDelta> StreamAsync(
        ChatCompletionRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var model = ResolveModel(request);
        using var message = BuildHttpRequest(request, model, stream: true);
        using var response = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var promptTokens = ModelPricingCatalog.EstimatePromptTokens(request.Messages);
        var accumulated = new StringBuilder();
        var emittedFinal = false;

        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line["data:".Length..].Trim();
            using var doc = JsonDocument.Parse(data);
            var eventType = doc.RootElement.TryGetProperty("type", out var typeEl)
                ? typeEl.GetString()
                : null;

            if (string.Equals(eventType, "content_block_delta", StringComparison.Ordinal) &&
                doc.RootElement.TryGetProperty("delta", out var deltaEl) &&
                deltaEl.TryGetProperty("text", out var textEl) &&
                textEl.ValueKind == JsonValueKind.String)
            {
                var piece = textEl.GetString() ?? string.Empty;
                accumulated.Append(piece);
                yield return new ProviderStreamDelta(model, piece, IsFinal: false);
            }
            else if (string.Equals(eventType, "message_stop", StringComparison.Ordinal))
            {
                yield return new ProviderStreamDelta(
                    model,
                    string.Empty,
                    IsFinal: true,
                    FinishReason: "stop",
                    PromptTokens: promptTokens,
                    CompletionTokens: ModelPricingCatalog.EstimateTokens(accumulated.ToString()));
                emittedFinal = true;
                yield break;
            }
        }

        if (!emittedFinal)
        {
            yield return new ProviderStreamDelta(
                model,
                string.Empty,
                IsFinal: true,
                FinishReason: "stop",
                PromptTokens: promptTokens,
                CompletionTokens: ModelPricingCatalog.EstimateTokens(accumulated.ToString()));
        }
    }

    private HttpRequestMessage BuildHttpRequest(ChatCompletionRequest request, string model, bool stream)
    {
        var baseUrl = string.IsNullOrWhiteSpace(_config.BaseUrl)
            ? "https://api.anthropic.com"
            : _config.BaseUrl.TrimEnd('/');
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/messages");
        if (!string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            httpRequest.Headers.Add("x-api-key", _config.ApiKey);
        }

        httpRequest.Headers.Add("anthropic-version", AnthropicVersion);

        var systemPrompt = string.Join(
            "\n",
            request.Messages
                .Where(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Content));

        var messages = request.Messages
            .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(m => new { role = m.Role, content = m.Content })
            .ToList();

        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["max_tokens"] = request.MaxTokens,
            ["temperature"] = request.Temperature,
            ["messages"] = messages,
            ["stream"] = stream
        };

        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            payload["system"] = systemPrompt;
        }

        httpRequest.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return httpRequest;
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        var code = (int)response.StatusCode;
        var transient = response.StatusCode == HttpStatusCode.TooManyRequests || code >= 500;
        throw new LlmProviderException(
            Name,
            response.StatusCode,
            transient,
            $"Provider '{Name}' returned HTTP {code}: {body}",
            retryAfter: LlmProviderException.ParseRetryAfter(response));
    }

    private string ResolveModel(ChatCompletionRequest request) =>
        string.IsNullOrWhiteSpace(request.Model) ? DefaultModel : request.Model;
}
