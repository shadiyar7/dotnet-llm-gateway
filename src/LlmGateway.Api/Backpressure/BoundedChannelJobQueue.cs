using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Observability;

namespace LlmGateway.Api.Backpressure;

public interface ICompletionJobQueue
{
    int Capacity { get; }

    int QueueDepth { get; }

    bool TryEnqueue(QueuedCompletionWorkItem item);

    IAsyncEnumerable<QueuedCompletionWorkItem> ReadAllAsync(CancellationToken ct);
}

public sealed class BoundedChannelJobQueue : ICompletionJobQueue
{
    private readonly Channel<QueuedCompletionWorkItem> _channel;
    private readonly GatewayMetrics _metrics;
    private int _depth;

    public BoundedChannelJobQueue(BackpressureOptions options, GatewayMetrics metrics)
    {
        Capacity = Math.Max(1, options.AsyncQueueCapacity);
        _metrics = metrics;
        _channel = Channel.CreateBounded<QueuedCompletionWorkItem>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = false
        });
    }

    public int Capacity { get; }

    public int QueueDepth => Volatile.Read(ref _depth);

    public bool TryEnqueue(QueuedCompletionWorkItem item)
    {
        if (!_channel.Writer.TryWrite(item))
        {
            _metrics.RecordBackpressureRejection();
            return false;
        }

        var depth = Interlocked.Increment(ref _depth);
        _metrics.SetQueueDepth(depth);
        return true;
    }

    public async IAsyncEnumerable<QueuedCompletionWorkItem> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in _channel.Reader.ReadAllAsync(ct))
        {
            var depth = Math.Max(0, Interlocked.Decrement(ref _depth));
            _metrics.SetQueueDepth(depth);
            yield return item;
        }
    }
}
