using System.Collections.Concurrent;
using LlmGateway.Api.Models;

namespace LlmGateway.Api.Backpressure;

public sealed class InMemoryJobStore : IJobStore
{
    private readonly ConcurrentDictionary<string, AsyncCompletionJobStatus> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _idempotencyKeys = new(StringComparer.Ordinal);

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

    public Task DeleteAsync(string jobId, CancellationToken ct = default)
    {
        _jobs.TryRemove(jobId, out _);
        return Task.CompletedTask;
    }

    public Task<string?> TryRegisterIdempotencyKeyAsync(string idempotencyKey, string jobId, CancellationToken ct = default)
    {
        var existing = _idempotencyKeys.GetOrAdd(idempotencyKey, jobId);
        return Task.FromResult(string.Equals(existing, jobId, StringComparison.Ordinal) ? null : existing);
    }

    public Task<bool> IsHealthyAsync(CancellationToken ct = default) => Task.FromResult(true);
}
