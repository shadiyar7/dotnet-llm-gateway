using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Resilience;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LlmGateway.Api.Backpressure;

public sealed class CompletionWorkerService : BackgroundService
{
    private readonly ICompletionJobQueue _queue;
    private readonly IJobStore _jobStore;
    private readonly ILlmRouter _router;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ILogger<CompletionWorkerService> _logger;

    public CompletionWorkerService(
        ICompletionJobQueue queue,
        IJobStore jobStore,
        ILlmRouter router,
        BackpressureOptions backpressureOptions,
        ILogger<CompletionWorkerService> logger)
    {
        _queue = queue;
        _jobStore = jobStore;
        _router = router;
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, backpressureOptions.WorkerConcurrency));
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var activeTasks = new List<Task>();

        await foreach (var item in _queue.ReadAllAsync(stoppingToken))
        {
            await _concurrencyGate.WaitAsync(stoppingToken);
            var task = ProcessItemAsync(item, stoppingToken);
            activeTasks.Add(task);
            activeTasks.RemoveAll(t => t.IsCompleted);
        }

        await Task.WhenAll(activeTasks);
    }

    private async Task ProcessItemAsync(QueuedCompletionWorkItem item, CancellationToken ct)
    {
        try
        {
            await _jobStore.SaveAsync(new AsyncCompletionJobStatus(
                JobId: item.JobId,
                State: AsyncJobState.Processing,
                CreatedAt: item.EnqueuedAt,
                UpdatedAt: DateTimeOffset.UtcNow), ct);

            var response = await _router.CompleteAsync(item.Request, ct);

            await _jobStore.SaveAsync(new AsyncCompletionJobStatus(
                JobId: item.JobId,
                State: AsyncJobState.Completed,
                CreatedAt: item.EnqueuedAt,
                UpdatedAt: DateTimeOffset.UtcNow,
                Result: response), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Graceful host shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Async completion job {JobId} failed", item.JobId);
            await _jobStore.SaveAsync(new AsyncCompletionJobStatus(
                JobId: item.JobId,
                State: AsyncJobState.Failed,
                CreatedAt: item.EnqueuedAt,
                UpdatedAt: DateTimeOffset.UtcNow,
                Error: ex.Message), CancellationToken.None);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }
}
