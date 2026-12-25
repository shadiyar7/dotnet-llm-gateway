using LlmGateway.Api.Models;

namespace LlmGateway.Api.Backpressure;

public interface IJobStore
{
    string BackendName { get; }

    Task SaveAsync(AsyncCompletionJobStatus status, CancellationToken ct = default);

    Task<AsyncCompletionJobStatus?> GetAsync(string jobId, CancellationToken ct = default);

    Task DeleteAsync(string jobId, CancellationToken ct = default);

    /// <summary>
    /// Atomically binds an idempotency key to <paramref name="jobId"/>.
    /// Returns <c>null</c> when newly registered, or the existing jobId if the key was already seen.
    /// </summary>
    Task<string?> TryRegisterIdempotencyKeyAsync(string idempotencyKey, string jobId, CancellationToken ct = default);

    Task<bool> IsHealthyAsync(CancellationToken ct = default);
}
