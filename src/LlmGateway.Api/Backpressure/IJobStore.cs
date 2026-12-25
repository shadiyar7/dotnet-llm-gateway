using LlmGateway.Api.Models;

namespace LlmGateway.Api.Backpressure;

public interface IJobStore
{
    string BackendName { get; }

    Task SaveAsync(AsyncCompletionJobStatus status, CancellationToken ct = default);

    Task<AsyncCompletionJobStatus?> GetAsync(string jobId, CancellationToken ct = default);
}
