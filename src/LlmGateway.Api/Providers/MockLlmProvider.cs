using System.Net;
using System.Runtime.CompilerServices;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Observability;

namespace LlmGateway.Api.Providers;

public sealed class MockLlmProvider : ILlmProvider
{
    private readonly ProviderConfig _config;
    private readonly bool _allowFaultInjection;

    public MockLlmProvider(ProviderConfig config, bool allowFaultInjection = true)
    {
        _config = config;
        _allowFaultInjection = allowFaultInjection;
    }

    public string Name => _config.Name;

    public ProviderKind Kind => ProviderKind.Mock;

    public string DefaultModel => string.IsNullOrWhiteSpace(_config.DefaultModel) ? "mock-fast" : _config.DefaultModel;

    public async Task<ProviderCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        ThrowIfSimulatedFailure(request);

        var delayMs = Math.Max(0, _config.SimulatedFirstTokenDelayMs);
        if (delayMs > 0)
        {
            await Task.Delay(delayMs, ct);
        }

        var model = ResolveModel(request);
        var content = BuildDeterministicText(request);
        var promptTokens = ModelPricingCatalog.EstimatePromptTokens(request.Messages);
        var completionTokens = ModelPricingCatalog.EstimateTokens(content);

        return new ProviderCompletionResult(model, content, "stop", promptTokens, completionTokens);
    }

    public async IAsyncEnumerable<ProviderStreamDelta> StreamAsync(
        ChatCompletionRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ThrowIfSimulatedFailure(request);

        var firstDelay = Math.Max(0, _config.SimulatedFirstTokenDelayMs);
        if (firstDelay > 0)
        {
            await Task.Delay(firstDelay, ct);
        }

        var model = ResolveModel(request);
        var content = BuildDeterministicText(request);
        var tokens = content.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var chunkDelay = Math.Max(0, _config.SimulatedChunkDelayMs);
        var promptTokens = ModelPricingCatalog.EstimatePromptTokens(request.Messages);
        var completionTokens = ModelPricingCatalog.EstimateTokens(content);

        for (var i = 0; i < tokens.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var isLast = i == tokens.Length - 1;
            var piece = isLast ? tokens[i] : $"{tokens[i]} ";

            yield return new ProviderStreamDelta(
                Model: model,
                Text: piece,
                IsFinal: isLast,
                FinishReason: isLast ? "stop" : null,
                PromptTokens: isLast ? promptTokens : 0,
                CompletionTokens: isLast ? completionTokens : 0);

            if (!isLast && chunkDelay > 0)
            {
                await Task.Delay(chunkDelay, ct);
            }
        }
    }

    private string ResolveModel(ChatCompletionRequest request) =>
        string.IsNullOrWhiteSpace(request.Model) ? DefaultModel : request.Model;

    private string BuildDeterministicText(ChatCompletionRequest request)
    {
        var lastUserPrompt = request.Messages
            .LastOrDefault(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))
            ?.Content ?? request.Messages.Last().Content;

        var snippet = lastUserPrompt.Length > 80 ? $"{lastUserPrompt[..80]}..." : lastUserPrompt;
        return $"[{Name}] Processed request smoothly with resilience and streaming backpressure enabled. Prompt summary: {snippet}";
    }

    private void ThrowIfSimulatedFailure(ChatCompletionRequest request)
    {
        var isPrimary = string.Equals(Name, "primary", StringComparison.OrdinalIgnoreCase);
        if (_allowFaultInjection && isPrimary && request.SimulatePrimaryFailure)
        {
            throw new LlmProviderException(
                Name,
                HttpStatusCode.TooManyRequests,
                isTransient: true,
                $"Simulated HTTP 429 rate limit from provider '{Name}'.");
        }

        if (_config.SimulatedFailureRate > 0 && Random.Shared.NextDouble() < _config.SimulatedFailureRate)
        {
            var status = Enum.IsDefined(typeof(HttpStatusCode), _config.SimulateFailureStatusCode)
                ? (HttpStatusCode)_config.SimulateFailureStatusCode
                : HttpStatusCode.TooManyRequests;
            throw new LlmProviderException(
                Name,
                status,
                isTransient: (int)status >= 500 || status == HttpStatusCode.TooManyRequests,
                $"Injected failure {(int)status} from provider '{Name}'.");
        }
    }
}
