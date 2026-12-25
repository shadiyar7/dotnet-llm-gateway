using LlmGateway.Api.Configuration;

namespace LlmGateway.Api.Providers;

public static class LlmProviderFactory
{
    public static IReadOnlyList<ILlmProvider> BuildOrderedProviders(
        GatewayOptions options,
        IHttpClientFactory httpClientFactory)
    {
        var providers = new List<ILlmProvider>();
        var order = options.ProviderOrder.Count > 0
            ? options.ProviderOrder
            : options.Providers.Keys.ToList();

        foreach (var key in order)
        {
            if (!options.Providers.TryGetValue(key, out var cfg))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(cfg.Name))
            {
                cfg.Name = key;
            }

            ILlmProvider provider = cfg.Type switch
            {
                ProviderKind.OpenAiCompatible => new OpenAiCompatibleProvider(
                    httpClientFactory.CreateClient($"llm-{key}"),
                    cfg),
                ProviderKind.Anthropic => new AnthropicProvider(
                    httpClientFactory.CreateClient($"llm-{key}"),
                    cfg),
                _ => new MockLlmProvider(cfg, options.AllowFaultInjection)
            };

            providers.Add(provider);
        }

        if (providers.Count == 0)
        {
            providers.Add(new MockLlmProvider(new ProviderConfig
            {
                Name = "primary",
                Type = ProviderKind.Mock,
                DefaultModel = "mock-fast"
            }, options.AllowFaultInjection));
        }

        return providers;
    }
}
