using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace LlmGateway.Api.Observability;

public sealed class GatewayMetrics
{
    public const string ServiceName = "DotNetLlmGateway";
    public const string MeterVersion = "1.0.0";

    public static readonly ActivitySource ActivitySource = new(ServiceName, MeterVersion);

    private readonly Meter _meter;
    private readonly Histogram<double> _ttftMs;
    private readonly Histogram<double> _requestDurationMs;
    private readonly Counter<long> _requestsTotal;
    private readonly Counter<long> _tokensTotal;
    private readonly Counter<double> _costUsdTotal;
    private readonly Counter<long> _backpressureRejectionsTotal;
    private readonly ConcurrentDictionary<string, int> _circuitStates = new(StringComparer.OrdinalIgnoreCase);
    private int _queueDepth;

    public GatewayMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(ServiceName, MeterVersion);

        _ttftMs = _meter.CreateHistogram<double>(
            "llm_gateway_ttft_ms",
            unit: "ms",
            description: "Time to first token in milliseconds");

        _requestDurationMs = _meter.CreateHistogram<double>(
            "llm_gateway_request_duration_ms",
            unit: "ms",
            description: "End-to-end LLM gateway request duration in milliseconds");

        _requestsTotal = _meter.CreateCounter<long>(
            "llm_gateway_requests_total",
            description: "Total LLM gateway requests partitioned by provider, mode, fallback, and outcome");

        _tokensTotal = _meter.CreateCounter<long>(
            "llm_gateway_tokens_total",
            description: "Total prompt and completion tokens processed");

        _costUsdTotal = _meter.CreateCounter<double>(
            "llm_gateway_cost_usd_total",
            unit: "usd",
            description: "Estimated cumulative LLM usage cost in USD");

        _backpressureRejectionsTotal = _meter.CreateCounter<long>(
            "llm_gateway_backpressure_rejections_total",
            description: "Total async requests rejected with HTTP 429 due to bounded channel saturation");

        _meter.CreateObservableGauge(
            "llm_gateway_circuit_breaker_state",
            ObserveCircuitStates,
            description: "Circuit breaker state per provider (0=Closed, 1=HalfOpen, 2=Open)");

        _meter.CreateObservableGauge(
            "llm_gateway_channel_queue_depth",
            () => new Measurement<int>(Volatile.Read(ref _queueDepth)),
            description: "Current number of items queued in the bounded async Channel<T>");
    }

    public void RecordCompletion(
        string provider,
        string model,
        string mode,
        bool fallback,
        string outcome,
        double ttftMs,
        double totalDurationMs,
        int promptTokens,
        int completionTokens,
        decimal estimatedCostUsd)
    {
        _ttftMs.Record(ttftMs, new KeyValuePair<string, object?>("provider", provider), new KeyValuePair<string, object?>("mode", mode));
        _requestDurationMs.Record(totalDurationMs, new KeyValuePair<string, object?>("provider", provider), new KeyValuePair<string, object?>("mode", mode));

        _requestsTotal.Add(
            1,
            new KeyValuePair<string, object?>("provider", provider),
            new KeyValuePair<string, object?>("mode", mode),
            new KeyValuePair<string, object?>("fallback", fallback ? "true" : "false"),
            new KeyValuePair<string, object?>("outcome", outcome));

        if (promptTokens > 0)
        {
            _tokensTotal.Add(
                promptTokens,
                new KeyValuePair<string, object?>("provider", provider),
                new KeyValuePair<string, object?>("model", model),
                new KeyValuePair<string, object?>("type", "prompt"));
        }

        if (completionTokens > 0)
        {
            _tokensTotal.Add(
                completionTokens,
                new KeyValuePair<string, object?>("provider", provider),
                new KeyValuePair<string, object?>("model", model),
                new KeyValuePair<string, object?>("type", "completion"));
        }

        if (estimatedCostUsd > 0)
        {
            _costUsdTotal.Add(
                (double)estimatedCostUsd,
                new KeyValuePair<string, object?>("provider", provider),
                new KeyValuePair<string, object?>("model", model));
        }
    }

    public void RecordFailure(string provider, string mode, string reason)
    {
        _requestsTotal.Add(
            1,
            new KeyValuePair<string, object?>("provider", provider),
            new KeyValuePair<string, object?>("mode", mode),
            new KeyValuePair<string, object?>("fallback", "false"),
            new KeyValuePair<string, object?>("outcome", reason));
    }

    public void RecordBackpressureRejection() => _backpressureRejectionsTotal.Add(1);

    public void SetCircuitBreakerState(string provider, int state) => _circuitStates[provider] = state;

    public int GetCircuitBreakerState(string provider) => _circuitStates.TryGetValue(provider, out var s) ? s : 0;

    public void SetQueueDepth(int depth) => Volatile.Write(ref _queueDepth, Math.Max(0, depth));

    private IEnumerable<Measurement<int>> ObserveCircuitStates()
    {
        foreach (var kvp in _circuitStates)
        {
            yield return new Measurement<int>(kvp.Value, new KeyValuePair<string, object?>("provider", kvp.Key));
        }
    }
}
