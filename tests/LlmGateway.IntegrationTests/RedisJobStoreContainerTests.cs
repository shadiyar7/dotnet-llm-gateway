using FluentAssertions;
using LlmGateway.Api.Backpressure;
using LlmGateway.Api.Models;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace LlmGateway.IntegrationTests;

public sealed class RedisJobStoreContainerTests : IAsyncLifetime
{
    private readonly RedisContainer _redisContainer = new RedisBuilder()
        .WithImage("redis:7-alpine")
        .Build();

    private IConnectionMultiplexer _connection = null!;

    public async Task InitializeAsync()
    {
        await _redisContainer.StartAsync();
        _connection = await ConnectionMultiplexer.ConnectAsync(_redisContainer.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        await _connection.DisposeAsync();
        await _redisContainer.DisposeAsync();
    }

    [Fact]
    public async Task RedisJobStore_PersistsAndRetrievesJobStatus()
    {
        var store = new RedisJobStore(_connection);
        store.BackendName.Should().Be("redis");

        (await store.GetAsync("missing-id")).Should().BeNull();

        var now = DateTimeOffset.UtcNow;
        var expected = new AsyncCompletionJobStatus(
            JobId: "job-redis-1",
            State: AsyncJobState.Completed,
            CreatedAt: now,
            UpdatedAt: now,
            Result: new ChatCompletionResponse(
                Id: "chatcmpl-1",
                Object: "chat.completion",
                Created: now.ToUnixTimeSeconds(),
                Model: "mock-fast",
                Provider: "primary",
                FallbackOccurred: false,
                TtftMs: 12.5,
                TotalDurationMs: 15.0,
                Choices: [new ChatCompletionChoice(0, new ChatMessage("assistant", "ok"), "stop")],
                Usage: new TokenUsage(10, 5, 15, 0.0000025m)));

        await store.SaveAsync(expected);
        var actual = await store.GetAsync("job-redis-1");

        actual.Should().NotBeNull();
        actual!.JobId.Should().Be("job-redis-1");
        actual.State.Should().Be(AsyncJobState.Completed);
        actual.Result!.Provider.Should().Be("primary");

        (await store.IsHealthyAsync()).Should().BeTrue();

        // Atomic idempotency key registration via Redis SET NX.
        (await store.TryRegisterIdempotencyKeyAsync("idem-redis-1", "job-redis-1")).Should().BeNull();
        (await store.TryRegisterIdempotencyKeyAsync("idem-redis-1", "job-redis-2")).Should().Be("job-redis-1");

        await store.DeleteAsync("job-redis-1");
        (await store.GetAsync("job-redis-1")).Should().BeNull();
    }
}
