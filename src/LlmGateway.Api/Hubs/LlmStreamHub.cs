using LlmGateway.Api.Models;
using LlmGateway.Api.Resilience;
using Microsoft.AspNetCore.SignalR;

namespace LlmGateway.Api.Hubs;

public sealed class LlmStreamHub : Hub
{
    private readonly ILlmRouter _router;

    public LlmStreamHub(ILlmRouter router)
    {
        _router = router;
    }

    public IAsyncEnumerable<LlmStreamChunk> StreamCompletion(
        ChatCompletionRequest request,
        CancellationToken cancellationToken)
    {
        return _router.StreamAsync(request, cancellationToken);
    }
}
