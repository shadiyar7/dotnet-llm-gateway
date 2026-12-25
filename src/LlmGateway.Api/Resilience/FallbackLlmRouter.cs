using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Observability;
using LlmGateway.Api.Providers;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace LlmGateway.Api.Resilience;

public interface ILlmRouter
{
    Task<ChatCompletionResponse> CompleteAsync(ChatCompletionRequest request, CancellationToken ct);

    IAsyncEnumerable<LlmStreamChunk> StreamAsync(ChatCompletionRequest request, CancellationToken ct);
}

public sealed class FallbackLlmRouter : ILlmRouter
{
    private readonly IReadOnlyList<ILlmProvider> _providers;
    private readonly ProviderResilienceRegistry _registry;
    private readonly BackpressureOptions _backpressure;
    private readonly GatewayMetrics _metrics;
    private readonly ILogger<FallbackLlmRouter> _logger;

    public FallbackLlmRouter(
        IReadOnlyList<ILlmProvider> providers,
        ProviderResilienceRegistry registry,
        BackpressureOptions backpressure,
        GatewayMetrics metrics,
        ILogger<FallbackLlmRouter> logger)
    {
        _providers = providers;
        _registry = registry;
        _backpressure = backpressure;
        _metrics = metrics;
        _logger = logger;
    }

    public async Task<ChatCompletionResponse> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        using var activity = GatewayMetrics.ActivitySource.StartActivity("llm_gateway.complete");
        var stopwatch = Stopwatch.StartNew();
        Exception? lastException = null;

        for (var i = 0; i < _providers.Count; i++)
        {
            var provider = _providers[i];
            var isFallback = i > 0;
            var pipeline = _registry.GetPipeline(provider.Name);

            try
            {
                var result = await pipeline.ExecuteAsync(
                    async token => await provider.CompleteAsync(request, token),
                    ct);

                var elapsedMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
                var usage = ModelPricingCatalog.BuildUsage(result.Model, result.PromptTokens, result.CompletionTokens);

                _metrics.RecordCompletion(
                    provider.Name,
                    result.Model,
                    mode: "sync",
                    fallback: isFallback,
                    outcome: "success",
                    ttftMs: elapsedMs,
                    totalDurationMs: elapsedMs,
                    promptTokens: usage.PromptTokens,
                    completionTokens: usage.CompletionTokens,
                    estimatedCostUsd: usage.EstimatedCostUsd);

                activity?.SetTag("llm.provider", provider.Name);
                activity?.SetTag("llm.model", result.Model);
                activity?.SetTag("llm.fallback", isFallback);
                activity?.SetTag("llm.total_tokens", usage.TotalTokens);

                return new ChatCompletionResponse(
                    Id: $"chatcmpl-{Guid.NewGuid():N}",
                    Object: "chat.completion",
                    Created: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Model: result.Model,
                    Provider: provider.Name,
                    FallbackOccurred: isFallback,
                    TtftMs: elapsedMs,
                    TotalDurationMs: elapsedMs,
                    Choices:
                    [
                        new ChatCompletionChoice(
                            Index: 0,
                            Message: new ChatMessage("assistant", result.Content),
                            FinishReason: result.FinishReason)
                    ],
                    Usage: usage);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsFallbackEligible(ex))
            {
                lastException = ex;
                var reason = ClassifyFailure(ex);
                _metrics.RecordFailure(provider.Name, "sync", reason);
                _logger.LogWarning(
                    "Provider {Provider} failed ({Reason}); attempting fallback ({Index}/{Total})",
                    provider.Name,
                    reason,
                    i + 1,
                    _providers.Count);
            }
        }

        throw new InvalidOperationException(
            "All configured LLM providers failed to fulfill the request.",
            lastException);
    }

    public async IAsyncEnumerable<LlmStreamChunk> StreamAsync(
        ChatCompletionRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var activity = GatewayMetrics.ActivitySource.StartActivity("llm_gateway.stream");
        var capacity = Math.Max(4, _backpressure.StreamChannelCapacity);
        var channel = Channel.CreateBounded<LlmStreamChunk>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = true
        });

        var completionId = $"chatcmpl-{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var producerTask = Task.Run(() => ProduceStreamAsync(channel.Writer, completionId, created, request, activity, ct), ct);

        await foreach (var chunk in channel.Reader.ReadAllAsync(ct))
        {
            yield return chunk;
        }

        await producerTask;
    }

    private async Task ProduceStreamAsync(
        ChannelWriter<LlmStreamChunk> writer,
        string completionId,
        long created,
        ChatCompletionRequest request,
        Activity? activity,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        Exception? lastException = null;

        try
        {
            for (var i = 0; i < _providers.Count; i++)
            {
                var provider = _providers[i];
                var isFallback = i > 0;
                var emittedAnyChunk = false;
                double? ttftMs = null;
                var modelUsed = provider.DefaultModel;
                var promptTokens = 0;
                var completionTokens = 0;

                try
                {
                    var pipeline = _registry.GetPipeline(provider.Name);

                    // Execute ONLY stream acquisition + first token inside Polly so retries/fallbacks
                    // can NEVER restart a partially emitted stream and splice duplicate tokens.
                    var firstResult = await pipeline.ExecuteAsync(
                        async token =>
                        {
                            var candidate = provider.StreamAsync(request, token).GetAsyncEnumerator(token);
                            try
                            {
                                var hasFirst = await candidate.MoveNextAsync();
                                return (Enumerator: candidate, HasFirst: hasFirst);
                            }
                            catch
                            {
                                await candidate.DisposeAsync();
                                throw;
                            }
                        },
                        ct);

                    await using var enumerator = firstResult.Enumerator;
                    if (firstResult.HasFirst)
                    {
                        emittedAnyChunk = true;
                        ttftMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);

                        var current = enumerator.Current;
                        do
                        {
                            modelUsed = current.Model;
                            TokenUsage? usage = null;
                            if (current.IsFinal)
                            {
                                promptTokens = current.PromptTokens;
                                completionTokens = current.CompletionTokens;
                                usage = ModelPricingCatalog.BuildUsage(modelUsed, promptTokens, completionTokens);
                            }

                            var chunk = new LlmStreamChunk(
                                Id: completionId,
                                Created: created,
                                Model: modelUsed,
                                Provider: provider.Name,
                                Delta: current.Text,
                                IsFinal: current.IsFinal,
                                FallbackOccurred: isFallback,
                                FinishReason: current.FinishReason,
                                Usage: usage);

                            await writer.WriteAsync(chunk, ct);

                            if (!await enumerator.MoveNextAsync())
                            {
                                break;
                            }

                            current = enumerator.Current;
                        }
                        while (true);
                    }

                    var totalMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
                    var cost = ModelPricingCatalog.CalculateCostUsd(modelUsed, promptTokens, completionTokens);
                    _metrics.RecordCompletion(
                        provider.Name,
                        modelUsed,
                        mode: "stream",
                        fallback: isFallback,
                        outcome: "success",
                        ttftMs: ttftMs ?? totalMs,
                        totalDurationMs: totalMs,
                        promptTokens: promptTokens,
                        completionTokens: completionTokens,
                        estimatedCostUsd: cost);

                    activity?.SetTag("llm.provider", provider.Name);
                    activity?.SetTag("llm.fallback", isFallback);
                    activity?.SetTag("llm.ttft_ms", ttftMs ?? totalMs);

                    writer.TryComplete();
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    writer.TryComplete(new OperationCanceledException(ct));
                    return;
                }
                catch (Exception ex) when (!emittedAnyChunk && IsFallbackEligible(ex))
                {
                    // Safe to fall back cleanly because no token has been flushed to the client yet.
                    lastException = ex;
                    var reason = ClassifyFailure(ex);
                    _metrics.RecordFailure(provider.Name, "stream", reason);
                    _logger.LogWarning(
                        "Stream provider {Provider} failed before first token ({Reason}); falling back",
                        provider.Name,
                        reason);
                }
            }

            writer.TryComplete(new InvalidOperationException(
                "All configured LLM providers failed during streaming.",
                lastException));
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    private static bool IsFallbackEligible(Exception ex) =>
        ex is LlmProviderException
            or BrokenCircuitException
            or RateLimiterRejectedException
            or TimeoutRejectedException
            or HttpRequestException;

    private static string ClassifyFailure(Exception ex) => ex switch
    {
        BrokenCircuitException => "circuit_open",
        RateLimiterRejectedException => "rate_limited",
        TimeoutRejectedException => "timeout",
        LlmProviderException lpe => $"http_{(int)lpe.StatusCode}",
        _ => "error"
    };
}
