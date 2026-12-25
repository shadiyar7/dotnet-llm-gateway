using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Observability;

namespace LlmGateway.Api.Providers;

public sealed class OpenAiCompatibleProvider : ILlmProvider
{
    private readonly HttpClient _httpClient;
    private readonly ProviderConfig _config;

    public OpenAiCompatibleProvider(HttpClient httpClient, ProviderConfig config)
    {
        _httpClient = httpClient;
        _config = config;
    }

    public string Name => _config.Name;

    public ProviderKind Kind => ProviderKind.OpenAiCompatible;

    public string DefaultModel => string.IsNullOrWhiteSpace(_config.DefaultModel) ? "gpt-4o-mini" : _config.DefaultModel;

    public async Task<ProviderCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        var model = ResolveModel(request);
        using var message = BuildHttpRequest(request, model, stream: false);
        using var response = await _httpClient.SendAsync(message, ct);
        await EnsureSuccessAsync(response, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        var choice = doc.RootElement.GetProperty("choices")[0];
        var content = choice.GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
        var finishReason = choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String
            ? fr.GetString() ?? "stop"
            : "stop";

        var promptTokens = ModelPricingCatalog.EstimatePromptTokens(request.Messages);
        var completionTokens = ModelPricingCatalog.EstimateTokens(content);

        if (doc.RootElement.TryGetProperty("usage", out var usageEl))
        {
            if (usageEl.TryGetProperty("prompt_tokens", out var pt))
            {
                promptTokens = pt.GetInt32();
            }

            if (usageEl.TryGetProperty("completion_tokens", out var ctProp))
            {
                completionTokens = ctProp.GetInt32();
            }
        }

        return new ProviderCompletionResult(model, content, finishReason, promptTokens, completionTokens);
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
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
            {
                if (!emittedFinal)
                {
                    yield return new ProviderStreamDelta(
                        model,
                        string.Empty,
                        IsFinal: true,
                        FinishReason: "stop",
                        PromptTokens: promptTokens,
                        CompletionTokens: ModelPricingCatalog.EstimateTokens(accumulated.ToString()));
                    emittedFinal = true;
                }

                yield break;
            }

            using var doc = JsonDocument.Parse(data);
            var choice = doc.RootElement.GetProperty("choices")[0];
            var deltaText = choice.TryGetProperty("delta", out var delta) &&
                            delta.TryGetProperty("content", out var contentEl) &&
                            contentEl.ValueKind == JsonValueKind.String
                ? contentEl.GetString() ?? string.Empty
                : string.Empty;

            var finishReason = choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String
                ? fr.GetString()
                : null;

            accumulated.Append(deltaText);
            var isFinal = !string.IsNullOrEmpty(finishReason);
            if (isFinal)
            {
                emittedFinal = true;
            }

            yield return new ProviderStreamDelta(
                model,
                deltaText,
                isFinal,
                finishReason,
                isFinal ? promptTokens : 0,
                isFinal ? ModelPricingCatalog.EstimateTokens(accumulated.ToString()) : 0);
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
        var baseUrl = string.IsNullOrWhiteSpace(_config.BaseUrl) ? "https://api.openai.com" : _config.BaseUrl.TrimEnd('/');
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/chat/completions");
        if (!string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);
        }

        var payload = new
        {
            model,
            messages = request.Messages.Select(m => new { role = m.Role, content = m.Content }),
            max_tokens = request.MaxTokens,
            temperature = request.Temperature,
            stream
        };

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
        var transient = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
        throw new LlmProviderException(
            Name,
            response.StatusCode,
            transient,
            $"Provider '{Name}' returned HTTP {(int)response.StatusCode}: {body}",
            retryAfter: LlmProviderException.ParseRetryAfter(response));
    }

    private string ResolveModel(ChatCompletionRequest request) =>
        string.IsNullOrWhiteSpace(request.Model) ? DefaultModel : request.Model;
}
