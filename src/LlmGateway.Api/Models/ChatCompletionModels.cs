namespace LlmGateway.Api.Models;

public sealed record TokenUsage(
    int PromptTokens,
    int CompletionTokens,
    int TotalTokens,
    decimal EstimatedCostUsd);

public sealed record ChatCompletionChoice(
    int Index,
    ChatMessage Message,
    string FinishReason);

public sealed record ChatCompletionResponse(
    string Id,
    string Object,
    long Created,
    string Model,
    string Provider,
    bool FallbackOccurred,
    double TtftMs,
    double TotalDurationMs,
    IReadOnlyList<ChatCompletionChoice> Choices,
    TokenUsage Usage);

public sealed record LlmStreamChunk(
    string Id,
    long Created,
    string Model,
    string Provider,
    string Delta,
    bool IsFinal,
    bool FallbackOccurred,
    string? FinishReason = null,
    TokenUsage? Usage = null);
