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
        Exception? innerException = null,
        TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        ProviderName = providerName;
        StatusCode = statusCode;
        IsTransient = isTransient;
        RetryAfter = retryAfter;
    }

    public string ProviderName { get; }

    public HttpStatusCode StatusCode { get; }

    public bool IsTransient { get; }

    public TimeSpan? RetryAfter { get; }

    public static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header is null)
        {
            return null;
        }

        if (header.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta;
        }

        if (header.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : null;
        }

        return null;
    }
}
