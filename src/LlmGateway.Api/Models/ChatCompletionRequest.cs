using System.ComponentModel.DataAnnotations;

namespace LlmGateway.Api.Models;

public sealed record ChatMessage(
    [property: Required] string Role,
    [property: Required] string Content);

public sealed class ChatCompletionRequest
{
    public string? Model { get; set; }

    [Required]
    [MinLength(1)]
    public List<ChatMessage> Messages { get; set; } = [];

    public bool Stream { get; set; }

    [Range(1, 4096)]
    public int MaxTokens { get; set; } = 256;

    [Range(0.0, 2.0)]
    public double Temperature { get; set; } = 0.2;

    /// <summary>
    /// Optional fault-injection toggle to deterministically simulate a primary provider HTTP 429
    /// for fallback demonstrations and automated resilience tests.
    /// </summary>
    public bool SimulatePrimaryFailure { get; set; }
}
