using System.Diagnostics.Metrics;
using FluentAssertions;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Observability;
using LlmGateway.Api.Providers;
using LlmGateway.Api.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LlmGateway.UnitTests;

public sealed class FallbackRouterTests
{
    private static GatewayMetrics CreateMetrics()
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        var sp = services.BuildServiceProvider();
        return new GatewayMetrics(sp.GetRequiredService<IMeterFactory>());
    }

    private static (FallbackLlmRouter Router, ProviderResilienceRegistry Registry, GatewayMetrics Metrics)
        BuildRouter(ResilienceOptions? resilience = null)
    {
        var metrics = CreateMetrics();
        IReadOnlyList<ILlmProvider> providers =
        [
            new MockLlmProvider(new ProviderConfig
            {
                Name = "primary",
                Type = ProviderKind.Mock,
                DefaultModel = "mock-fast",
                SimulatedFirstTokenDelayMs = 1,
                SimulatedChunkDelayMs = 0
            }),
            new MockLlmProvider(new ProviderConfig
            {
                Name = "secondary",
                Type = ProviderKind.Mock,
                DefaultModel = "mock-fallback",
                SimulatedFirstTokenDelayMs = 1,
                SimulatedChunkDelayMs = 0
            })
        ];

        var registry = new ProviderResilienceRegistry(
            providers,
            resilience ?? new ResilienceOptions { MaxRetryAttempts = 1, RetryBaseDelayMs = 10 },
            metrics,
            NullLogger<ProviderResilienceRegistry>.Instance);

        var router = new FallbackLlmRouter(
            providers,
            registry,
            new BackpressureOptions { StreamChannelCapacity = 8 },
            metrics,
            NullLogger<FallbackLlmRouter>.Instance);

        return (router, registry, metrics);
    }

    [Fact]
    public async Task CompleteAsync_UsesPrimary_WhenHealthy()
    {
        var (router, registry, _) = BuildRouter();
        using var _ = registry;

        var request = new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Hello gateway")]
        };

        var response = await router.CompleteAsync(request, CancellationToken.None);

        response.Provider.Should().Be("primary");
        response.FallbackOccurred.Should().BeFalse();
        response.Usage.TotalTokens.Should().BeGreaterThan(0);
        response.Choices.Should().ContainSingle();
    }

    [Fact]
    public async Task CompleteAsync_FallsBackToSecondary_OnPrimary429()
    {
        var (router, registry, _) = BuildRouter();
        using var _ = registry;

        var request = new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Trigger fallback")],
            SimulatePrimaryFailure = true
        };

        var response = await router.CompleteAsync(request, CancellationToken.None);

        response.Provider.Should().Be("secondary");
        response.FallbackOccurred.Should().BeTrue();
        response.Choices[0].Message.Content.Should().Contain("[secondary]");
    }

    [Fact]
    public async Task CircuitBreaker_OpensAfterRepeatedFailures_AndRoutesToSecondary()
    {
        var resilience = new ResilienceOptions
        {
            MaxRetryAttempts = 0,
            CircuitBreakerFailureRatio = 0.5,
            CircuitBreakerMinimumThroughput = 2,
            CircuitBreakerSamplingDurationSeconds = 30,
            CircuitBreakerBreakDurationSeconds = 30
        };
        var (router, registry, metrics) = BuildRouter(resilience);
        using var _ = registry;

        var failingRequest = new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Trip breaker")],
            SimulatePrimaryFailure = true
        };

        await router.CompleteAsync(failingRequest, CancellationToken.None);
        await router.CompleteAsync(failingRequest, CancellationToken.None);

        metrics.GetCircuitBreakerState("primary").Should().Be(2);

        // Even a healthy request should short-circuit straight to secondary while Open.
        var normalRequest = new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "While breaker open")]
        };
        var response = await router.CompleteAsync(normalRequest, CancellationToken.None);
        response.Provider.Should().Be("secondary");
        response.FallbackOccurred.Should().BeTrue();
    }

    [Fact]
    public async Task StreamAsync_FallsBackBeforeFirstToken_AndMarksFinalChunkWithUsage()
    {
        var (router, registry, _) = BuildRouter();
        using var _ = registry;

        var request = new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Stream fallback test")],
            Stream = true,
            SimulatePrimaryFailure = true
        };

        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in router.StreamAsync(request, CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        chunks.Should().NotBeEmpty();
        chunks.Should().OnlyContain(c => c.Provider == "secondary" && c.FallbackOccurred);
        chunks[^1].IsFinal.Should().BeTrue();
        chunks[^1].Usage.Should().NotBeNull();
    }

    [Fact]
    public async Task StreamAsync_MidStreamFailure_DoesNotRetryOrSpliceTokens()
    {
        var metrics = CreateMetrics();
        var failingPrimary = new MidStreamFailingProvider();
        IReadOnlyList<ILlmProvider> providers =
        [
            failingPrimary,
            new MockLlmProvider(new ProviderConfig
            {
                Name = "secondary",
                Type = ProviderKind.Mock,
                DefaultModel = "mock-fallback",
                SimulatedFirstTokenDelayMs = 1,
                SimulatedChunkDelayMs = 0
            })
        ];

        using var registry = new ProviderResilienceRegistry(
            providers,
            new ResilienceOptions { MaxRetryAttempts = 2, RetryBaseDelayMs = 10 },
            metrics,
            NullLogger<ProviderResilienceRegistry>.Instance);

        var router = new FallbackLlmRouter(
            providers,
            registry,
            new BackpressureOptions { StreamChannelCapacity = 8 },
            metrics,
            NullLogger<FallbackLlmRouter>.Instance);

        var emitted = new List<string>();
        var act = async () =>
        {
            await foreach (var chunk in router.StreamAsync(
                new ChatCompletionRequest { Messages = [new ChatMessage("user", "drop mid stream")], Stream = true },
                CancellationToken.None))
            {
                emitted.Add(chunk.Delta);
            }
        };

        await act.Should().ThrowAsync<LlmProviderException>();
        failingPrimary.StreamCalls.Should().Be(1);
        emitted.Should().Equal("part1 ", "part2 ");
    }

    [Fact]
    public async Task FaultInjectionDisabled_IgnoresSimulatePrimaryFailure()
    {
        var metrics = CreateMetrics();
        IReadOnlyList<ILlmProvider> providers =
        [
            new MockLlmProvider(new ProviderConfig
            {
                Name = "primary",
                Type = ProviderKind.Mock,
                DefaultModel = "mock-fast",
                SimulatedFirstTokenDelayMs = 1,
                SimulatedChunkDelayMs = 0
            }, allowFaultInjection: false),
            new MockLlmProvider(new ProviderConfig
            {
                Name = "secondary",
                Type = ProviderKind.Mock,
                DefaultModel = "mock-fallback",
                SimulatedFirstTokenDelayMs = 1,
                SimulatedChunkDelayMs = 0
            }, allowFaultInjection: false)
        ];

        using var registry = new ProviderResilienceRegistry(
            providers,
            new ResilienceOptions(),
            metrics,
            NullLogger<ProviderResilienceRegistry>.Instance);

        var router = new FallbackLlmRouter(
            providers,
            registry,
            new BackpressureOptions { StreamChannelCapacity = 8 },
            metrics,
            NullLogger<FallbackLlmRouter>.Instance);

        var response = await router.CompleteAsync(new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Attempt spoofed failure")],
            SimulatePrimaryFailure = true
        }, CancellationToken.None);

        response.Provider.Should().Be("primary");
        response.FallbackOccurred.Should().BeFalse();
    }

    [Fact]
    public async Task StreamAsync_PropagatesCancellation()
    {
        var metrics = CreateMetrics();
        IReadOnlyList<ILlmProvider> providers =
        [
            new MockLlmProvider(new ProviderConfig
            {
                Name = "primary",
                Type = ProviderKind.Mock,
                DefaultModel = "mock-fast",
                SimulatedFirstTokenDelayMs = 1,
                SimulatedChunkDelayMs = 40
            })
        ];
        using var registry = new ProviderResilienceRegistry(
            providers,
            new ResilienceOptions(),
            metrics,
            NullLogger<ProviderResilienceRegistry>.Instance);
        var router = new FallbackLlmRouter(
            providers,
            registry,
            new BackpressureOptions { StreamChannelCapacity = 4 },
            metrics,
            NullLogger<FallbackLlmRouter>.Instance);

        using var cts = new CancellationTokenSource();
        var count = 0;

        var act = async () =>
        {
            await foreach (var __ in router.StreamAsync(
                new ChatCompletionRequest { Messages = [new ChatMessage("user", "Cancel me")], Stream = true },
                cts.Token))
            {
                count++;
                await cts.CancelAsync();
            }
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
        count.Should().Be(1);
    }

    private sealed class MidStreamFailingProvider : ILlmProvider
    {
        public int StreamCalls { get; private set; }

        public string Name => "primary";

        public ProviderKind Kind => ProviderKind.Mock;

        public string DefaultModel => "stub-stream";

        public Task<ProviderCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ProviderStreamDelta> StreamAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            StreamCalls++;
            yield return new ProviderStreamDelta(DefaultModel, "part1 ", IsFinal: false);
            await Task.Yield();
            yield return new ProviderStreamDelta(DefaultModel, "part2 ", IsFinal: false);
            await Task.Yield();
            throw new LlmProviderException(Name, System.Net.HttpStatusCode.ServiceUnavailable, isTransient: true, "Upstream dropped");
        }
    }
}
