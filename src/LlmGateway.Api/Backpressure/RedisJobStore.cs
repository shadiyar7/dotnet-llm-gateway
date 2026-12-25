using System.Text.Json;
using LlmGateway.Api.Models;
using StackExchange.Redis;

namespace LlmGateway.Api.Backpressure;

public sealed class RedisJobStore : IJobStore
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(1);
    private readonly IConnectionMultiplexer _redis;

    public RedisJobStore(IConnectionMultiplexer redis)
    {
        _redis = redis;
    }

    public string BackendName => "redis";

    public async Task SaveAsync(AsyncCompletionJobStatus status, CancellationToken ct = default)
    {
        var db = _redis.GetDatabase();
        var payload = JsonSerializer.Serialize(status);
        await db.StringSetAsync(KeyFor(status.JobId), payload, DefaultTtl);
    }

    public async Task<AsyncCompletionJobStatus?> GetAsync(string jobId, CancellationToken ct = default)
    {
        var db = _redis.GetDatabase();
        var value = await db.StringGetAsync(KeyFor(jobId));
        if (value.IsNullOrEmpty)
        {
            return null;
        }

        return JsonSerializer.Deserialize<AsyncCompletionJobStatus>(value.ToString());
    }

    private static string KeyFor(string jobId) => $"llmgw:job:{jobId}";
}
