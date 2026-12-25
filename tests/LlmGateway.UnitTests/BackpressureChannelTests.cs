using System.Diagnostics.Metrics;
using FluentAssertions;
using LlmGateway.Api.Backpressure;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Observability;
using LlmGateway.Api.Providers;
using LlmGateway.Api.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LlmGateway.UnitTests;

public sealed class BackpressureChannelTests
{
    private static GatewayMetrics CreateMetrics()
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        return new GatewayMetrics(services.BuildServiceProvider().GetRequiredService<IMeterFactory>());
    }

    [Fact]
    public void TryEnqueue_RejectsWhenBoundedCapacityReached()
    {
        var metrics = CreateMetrics();
        var queue = new BoundedChannelJobQueue(new BackpressureOptions { AsyncQueueCapacity = 2 }, metrics);

        var req = new ChatCompletionRequest { Messages = [new ChatMessage("user", "hi")] };
        queue.TryEnqueue(new QueuedCompletionWorkItem("j1", req, DateTimeOffset.UtcNow)).Should().BeTrue();
        queue.TryEnqueue(new QueuedCompletionWorkItem("j2", req, DateTimeOffset.UtcNow)).Should().BeTrue();
        queue.QueueDepth.Should().Be(2);

        queue.TryEnqueue(new QueuedCompletionWorkItem("j3", req, DateTimeOffset.UtcNow)).Should().BeFalse();
        queue.QueueDepth.Should().Be(2);
    }

    [Fact]
    public async Task WorkerService_DrainsQueueAndCompletesJob()
    {
        var metrics = CreateMetrics();
        var backpressure = new BackpressureOptions { AsyncQueueCapacity = 4, WorkerConcurrency = 2 };
        var queue = new BoundedChannelJobQueue(backpressure, metrics);
        var store = new InMemoryJobStore();

        IReadOnlyList<ILlmProvider> providers =
        [
            new MockLlmProvider(new ProviderConfig
            {
                Name = "primary",
                Type = ProviderKind.Mock,
                SimulatedFirstTokenDelayMs = 5,
                SimulatedChunkDelayMs = 0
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
            backpressure,
            metrics,
            NullLogger<FallbackLlmRouter>.Instance);

        using var worker = new CompletionWorkerService(
            queue,
            store,
            router,
            backpressure,
            NullLogger<CompletionWorkerService>.Instance);

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);

        var now = DateTimeOffset.UtcNow;
        var req = new ChatCompletionRequest { Messages = [new ChatMessage("user", "Process async")] };
        await store.SaveAsync(new AsyncCompletionJobStatus("job-1", AsyncJobState.Queued, now, now));
        queue.TryEnqueue(new QueuedCompletionWorkItem("job-1", req, now)).Should().BeTrue();

        AsyncCompletionJobStatus? status = null;
        for (var i = 0; i < 40; i++)
        {
            status = await store.GetAsync("job-1");
            if (status?.State == AsyncJobState.Completed)
            {
                break;
            }

            await Task.Delay(25);
        }

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);

        status.Should().NotBeNull();
        status!.State.Should().Be(AsyncJobState.Completed);
        status.Result.Should().NotBeNull();
        status.Result!.Provider.Should().Be("primary");
    }
}
