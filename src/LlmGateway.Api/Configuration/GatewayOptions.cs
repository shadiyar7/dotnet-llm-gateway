namespace LlmGateway.Api.Configuration;

public sealed class GatewayOptions
{
    public const string SectionName = "Gateway";

    public List<string> ProviderOrder { get; set; } = [];

    public Dictionary<string, ProviderConfig> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ResilienceOptions Resilience { get; set; } = new();

    public BackpressureOptions Backpressure { get; set; } = new();

    public AuthOptions Auth { get; set; } = new();

    /// <summary>
    /// Enables client-requested fault injection (<c>simulatePrimaryFailure</c>) for local demos and tests.
    /// Must remain <c>false</c> in production deployments.
    /// </summary>
    public bool AllowFaultInjection { get; set; }

    public string? RedisConnectionString { get; set; }
}

public sealed class AuthOptions
{
    public bool RequireApiKey { get; set; }

    /// <summary>
    /// Maps valid API keys to tenant identifiers (emitted as <c>X-Tenant-Id</c>).
    /// </summary>
    public Dictionary<string, string> ApiKeys { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ProviderConfig
{
    public string Name { get; set; } = string.Empty;

    public ProviderKind Type { get; set; } = ProviderKind.Mock;

    public string BaseUrl { get; set; } = string.Empty;

    public string ApiKey { get; set; } = string.Empty;

    public string DefaultModel { get; set; } = "mock-fast";

    public int SimulatedFirstTokenDelayMs { get; set; } = 15;

    public int SimulatedChunkDelayMs { get; set; } = 4;

    public double SimulatedFailureRate { get; set; }

    public int SimulateFailureStatusCode { get; set; } = 429;
}

public enum ProviderKind
{
    Mock,
    OpenAiCompatible,
    Anthropic
}

public sealed class ResilienceOptions
{
    public double AttemptTimeoutSeconds { get; set; } = 10;

    public int MaxRetryAttempts { get; set; } = 2;

    public int RetryBaseDelayMs { get; set; } = 120;

    public double CircuitBreakerFailureRatio { get; set; } = 0.5;

    public int CircuitBreakerMinimumThroughput { get; set; } = 4;

    public double CircuitBreakerSamplingDurationSeconds { get; set; } = 30;

    public double CircuitBreakerBreakDurationSeconds { get; set; } = 15;

    public int RateLimitPermitLimit { get; set; } = 200;

    public double RateLimitReplenishmentSeconds { get; set; } = 1;
}

public sealed class BackpressureOptions
{
    public int StreamChannelCapacity { get; set; } = 32;

    public int AsyncQueueCapacity { get; set; } = 64;

    public int WorkerConcurrency { get; set; } = 4;
}
