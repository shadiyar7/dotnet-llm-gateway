using LlmGateway.Api.Models;

namespace LlmGateway.Api.Observability;

public sealed record ModelPrice(decimal InputPerMillionUsd, decimal OutputPerMillionUsd);

public static class ModelPricingCatalog
{
    private static readonly Dictionary<string, ModelPrice> Prices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-4o-mini"] = new(0.15m, 0.60m),
        ["gpt-4o"] = new(2.50m, 10.00m),
        ["claude-3-5-sonnet-latest"] = new(3.00m, 15.00m),
        ["mock-fast"] = new(0.10m, 0.30m),
        ["mock-fallback"] = new(0.12m, 0.40m)
    };

    private static readonly ModelPrice DefaultPrice = new(0.50m, 1.50m);

    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        // Fast ~4 chars/token approximation suitable for cost telemetry when providers omit usage.
        return Math.Max(1, (int)Math.Ceiling(text.Length / 4.0));
    }

    public static int EstimatePromptTokens(IEnumerable<ChatMessage> messages)
    {
        var total = 0;
        foreach (var message in messages)
        {
            total += EstimateTokens(message.Role) + EstimateTokens(message.Content) + 4;
        }

        return Math.Max(1, total);
    }

    public static decimal CalculateCostUsd(string model, int promptTokens, int completionTokens)
    {
        var price = Prices.TryGetValue(model, out var configured) ? configured : DefaultPrice;
        var inputCost = (promptTokens / 1_000_000m) * price.InputPerMillionUsd;
        var outputCost = (completionTokens / 1_000_000m) * price.OutputPerMillionUsd;
        return Math.Round(inputCost + outputCost, 8);
    }

    public static TokenUsage BuildUsage(string model, int promptTokens, int completionTokens)
    {
        var cost = CalculateCostUsd(model, promptTokens, completionTokens);
        return new TokenUsage(promptTokens, completionTokens, promptTokens + completionTokens, cost);
    }
}
