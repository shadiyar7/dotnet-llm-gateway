using System.Net;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;

namespace LlmGateway.Api.Providers;

public sealed record ProviderCompletionResult(
    string Model,
    string Content,
    string FinishReason,
    int PromptTokens,
    int CompletionTokens);

public sealed record ProviderStreamDelta(
    string Model,
    string Text,
    bool IsFinal,
    string? FinishReason = null,
    int PromptTokens = 0,
    int CompletionTokens = 0);

public interface ILlmProvider
{
    string Name { get; }

    ProviderKind Kind { get; }

    string DefaultModel { get; }

    Task<ProviderCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct);

    IAsyncEnumerable<ProviderStreamDelta> StreamAsync(ChatCompletionRequest request, CancellationToken ct);
}

public sealed class LlmProviderException : Exception
{
    public LlmProviderException(
        string providerName,
        HttpStatusCode statusCode,
        bool isTransient,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderName = providerName;
        StatusCode = statusCode;
        IsTransient = isTransient;
    }

    public string ProviderName { get; }

    public HttpStatusCode StatusCode { get; }

    public bool IsTransient { get; }
}
