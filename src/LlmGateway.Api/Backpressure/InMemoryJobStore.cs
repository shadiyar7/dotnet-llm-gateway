using System.Collections.Concurrent;
using LlmGateway.Api.Models;

namespace LlmGateway.Api.Backpressure;

public sealed class InMemoryJobStore : IJobStore
{
    private readonly ConcurrentDictionary<string, AsyncCompletionJobStatus> _jobs = new(StringComparer.Ordinal);

    public string BackendName => "in-memory";

    public Task SaveAsync(AsyncCompletionJobStatus status, CancellationToken ct = default)
    {
        _jobs[status.JobId] = status;
        return Task.CompletedTask;
    }

    public Task<AsyncCompletionJobStatus?> GetAsync(string jobId, CancellationToken ct = default)
    {
        _jobs.TryGetValue(jobId, out var status);
        return Task.FromResult(status);
    }
}
