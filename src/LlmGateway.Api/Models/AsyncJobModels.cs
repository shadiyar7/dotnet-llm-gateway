namespace LlmGateway.Api.Models;

public enum AsyncJobState
{
    Queued,
    Processing,
    Completed,
    Failed
}

public sealed record AsyncCompletionAccepted(
    string JobId,
    string Status,
    string StatusUrl,
    DateTimeOffset EnqueuedAt);

public sealed record AsyncCompletionJobStatus(
    string JobId,
    AsyncJobState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    ChatCompletionResponse? Result = null,
    string? Error = null);

public sealed record QueuedCompletionWorkItem(
    string JobId,
    ChatCompletionRequest Request,
    DateTimeOffset EnqueuedAt);
