using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Observability;
using LlmGateway.Api.Providers;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace LlmGateway.Api.Resilience;

public sealed record ProviderStatusSnapshot(
    string Name,
    string Kind,
    string DefaultModel,
    string CircuitBreakerState);

public sealed class ProviderResilienceRegistry : IDisposable
{
    private readonly ConcurrentDictionary<string, ResiliencePipeline> _pipelines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TokenBucketRateLimiter> _limiters = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<ILlmProvider> _providers;
    private readonly ResilienceOptions _options;
    private readonly GatewayMetrics _metrics;
    private readonly ILogger<ProviderResilienceRegistry> _logger;

    public ProviderResilienceRegistry(
        IReadOnlyList<ILlmProvider> providers,
        ResilienceOptions options,
        GatewayMetrics metrics,
        ILogger<ProviderResilienceRegistry> logger)
    {
        _providers = providers;
        _options = options;
        _metrics = metrics;
        _logger = logger;

        foreach (var provider in providers)
        {
            _metrics.SetCircuitBreakerState(provider.Name, 0);
            _pipelines[provider.Name] = BuildPipeline(provider.Name);
        }
    }

    public ResiliencePipeline GetPipeline(string providerName) =>
        _pipelines.GetOrAdd(providerName, BuildPipeline);

    public IReadOnlyList<ProviderStatusSnapshot> GetSnapshots()
    {
        return _providers
            .Select(p =>
            {
                var stateCode = _metrics.GetCircuitBreakerState(p.Name);
                var stateLabel = stateCode switch
                {
                    2 => "Open",
                    1 => "HalfOpen",
                    _ => "Closed"
                };
                return new ProviderStatusSnapshot(p.Name, p.Kind.ToString(), p.DefaultModel, stateLabel);
            })
            .ToList();
    }

    private ResiliencePipeline BuildPipeline(string providerName)
    {
        var limiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = Math.Max(1, _options.RateLimitPermitLimit),
            TokensPerPeriod = Math.Max(1, _options.RateLimitPermitLimit),
            ReplenishmentPeriod = TimeSpan.FromSeconds(Math.Max(0.1, _options.RateLimitReplenishmentSeconds)),
            AutoReplenishment = true,
            QueueLimit = 0
        });
        _limiters[providerName] = limiter;

        var shouldHandle = new PredicateBuilder()
            .Handle<LlmProviderException>(ex => ex.IsTransient)
            .Handle<HttpRequestException>()
            .Handle<TimeoutRejectedException>();

        var builder = new ResiliencePipelineBuilder()
            .AddRateLimiter(limiter);

        if (_options.MaxRetryAttempts > 0)
        {
            builder.AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = shouldHandle,
                MaxRetryAttempts = _options.MaxRetryAttempts,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(Math.Max(10, _options.RetryBaseDelayMs)),
                DelayGenerator = args =>
                {
                    if (args.Outcome.Exception is LlmProviderException { RetryAfter: { } retryAfter })
                    {
                        var clampedMs = Math.Clamp(retryAfter.TotalMilliseconds, 10, 10_000);
                        return new ValueTask<TimeSpan?>(TimeSpan.FromMilliseconds(clampedMs));
                    }

                    return new ValueTask<TimeSpan?>((TimeSpan?)null);
                },
                OnRetry = args =>
                {
                    _logger.LogWarning(
                        "Retry {Attempt} for provider {Provider} after {DelayMs}ms: {Error}",
                        args.AttemptNumber + 1,
                        providerName,
                        Math.Round(args.RetryDelay.TotalMilliseconds, 1),
                        args.Outcome.Exception?.Message);
                    return ValueTask.CompletedTask;
                }
            });
        }

        return builder
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                ShouldHandle = shouldHandle,
                FailureRatio = Math.Clamp(_options.CircuitBreakerFailureRatio, 0.05, 1.0),
                MinimumThroughput = Math.Max(2, _options.CircuitBreakerMinimumThroughput),
                SamplingDuration = TimeSpan.FromSeconds(Math.Max(2, _options.CircuitBreakerSamplingDurationSeconds)),
                BreakDuration = TimeSpan.FromSeconds(Math.Max(1, _options.CircuitBreakerBreakDurationSeconds)),
                OnOpened = args =>
                {
                    _metrics.SetCircuitBreakerState(providerName, 2);
                    _logger.LogError(
                        "Circuit breaker OPENED for provider {Provider} for {BreakSeconds}s",
                        providerName,
                        args.BreakDuration.TotalSeconds);
                    return ValueTask.CompletedTask;
                },
                OnHalfOpened = _ =>
                {
                    _metrics.SetCircuitBreakerState(providerName, 1);
                    _logger.LogInformation("Circuit breaker HALF-OPEN for provider {Provider}", providerName);
                    return ValueTask.CompletedTask;
                },
                OnClosed = _ =>
                {
                    _metrics.SetCircuitBreakerState(providerName, 0);
                    _logger.LogInformation("Circuit breaker CLOSED for provider {Provider}", providerName);
                    return ValueTask.CompletedTask;
                }
            })
            .AddTimeout(TimeSpan.FromSeconds(Math.Max(1, _options.AttemptTimeoutSeconds)))
            .Build();
    }

    public void Dispose()
    {
        foreach (var limiter in _limiters.Values)
        {
            limiter.Dispose();
        }
    }
}
