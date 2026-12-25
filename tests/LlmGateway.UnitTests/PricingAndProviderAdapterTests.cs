using System.Net;
using System.Text;
using FluentAssertions;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Models;
using LlmGateway.Api.Observability;
using LlmGateway.Api.Providers;

namespace LlmGateway.UnitTests;

public sealed class PricingAndProviderAdapterTests
{
    [Fact]
    public void PricingCatalog_CalculatesExpectedUsdCost()
    {
        var cost = ModelPricingCatalog.CalculateCostUsd("gpt-4o-mini", 1_000_000, 1_000_000);
        cost.Should().Be(0.75m);

        ModelPricingCatalog.EstimateTokens("").Should().Be(0);
        ModelPricingCatalog.EstimateTokens("abcd1234").Should().Be(2);
    }

    [Fact]
    public async Task OpenAiAdapter_ParsesJsonAndMaps429ToTransientException()
    {
        const string okJson = """
            {
              "choices": [{ "message": { "content": "Hello from OpenAI" }, "finish_reason": "stop" }],
              "usage": { "prompt_tokens": 12, "completion_tokens": 4 }
            }
            """;

        using var okClient = new HttpClient(new StubHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okJson, Encoding.UTF8, "application/json")
            }));

        var provider = new OpenAiCompatibleProvider(okClient, new ProviderConfig
        {
            Name = "openai",
            Type = ProviderKind.OpenAiCompatible,
            BaseUrl = "https://api.openai.test",
            ApiKey = "test-key",
            DefaultModel = "gpt-4o-mini"
        });

        var req = new ChatCompletionRequest { Messages = [new ChatMessage("user", "Ping")] };
        var result = await provider.CompleteAsync(req, CancellationToken.None);
        result.Content.Should().Be("Hello from OpenAI");
        result.PromptTokens.Should().Be(12);
        result.CompletionTokens.Should().Be(4);

        using var rateLimitedClient = new HttpClient(new StubHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("rate limited", Encoding.UTF8, "text/plain")
            }));

        var limitedProvider = new OpenAiCompatibleProvider(rateLimitedClient, new ProviderConfig
        {
            Name = "openai",
            Type = ProviderKind.OpenAiCompatible,
            BaseUrl = "https://api.openai.test"
        });

        var act = async () => await limitedProvider.CompleteAsync(req, CancellationToken.None);
        var ex = await act.Should().ThrowAsync<LlmProviderException>();
        ex.Which.IsTransient.Should().BeTrue();
        ex.Which.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task AnthropicAdapter_SendsVersionHeaderAndParsesSse()
    {
        HttpRequestMessage? captured = null;
        const string sseBody = """
            data: {"type":"content_block_delta","delta":{"text":"Hi "}}

            data: {"type":"content_block_delta","delta":{"text":"there"}}

            data: {"type":"message_stop"}

            """;

        using var client = new HttpClient(new StubHandler((req, _) =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
            };
        }));

        var provider = new AnthropicProvider(client, new ProviderConfig
        {
            Name = "anthropic",
            Type = ProviderKind.Anthropic,
            BaseUrl = "https://api.anthropic.test",
            ApiKey = "ant-key",
            DefaultModel = "claude-3-5-sonnet-latest"
        });

        var req = new ChatCompletionRequest
        {
            Messages = [new ChatMessage("system", "Be brief"), new ChatMessage("user", "Say hi")],
            Stream = true
        };

        var pieces = new List<string>();
        await foreach (var delta in provider.StreamAsync(req, CancellationToken.None))
        {
            pieces.Add(delta.Text);
        }

        string.Concat(pieces).Should().Be("Hi there");
        captured!.Headers.Contains("anthropic-version").Should().BeTrue();
        captured.Headers.GetValues("x-api-key").Single().Should().Be("ant-key");
    }

    [Fact]
    public async Task OpenAiAdapter_ParsesSseStream_AndExtractsRetryAfterHeader()
    {
        const string sseBody = """
            data: {"choices":[{"delta":{"content":"Hello "},"finish_reason":null}]}

            data: {"choices":[{"delta":{"content":"world"},"finish_reason":null}]}

            data: [DONE]

            """;

        using var sseClient = new HttpClient(new StubHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
            }));

        var sseProvider = new OpenAiCompatibleProvider(sseClient, new ProviderConfig
        {
            Name = "openai",
            Type = ProviderKind.OpenAiCompatible,
            BaseUrl = "https://api.openai.test",
            DefaultModel = "gpt-4o-mini"
        });

        var req = new ChatCompletionRequest { Messages = [new ChatMessage("user", "Say hello")], Stream = true };
        var pieces = new List<string>();
        await foreach (var delta in sseProvider.StreamAsync(req, CancellationToken.None))
        {
            pieces.Add(delta.Text);
        }

        string.Concat(pieces).Should().Be("Hello world");

        using var retryClient = new HttpClient(new StubHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("slow down", Encoding.UTF8, "text/plain")
            };
            resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return resp;
        }));

        var retryProvider = new OpenAiCompatibleProvider(retryClient, new ProviderConfig
        {
            Name = "openai",
            Type = ProviderKind.OpenAiCompatible,
            BaseUrl = "https://api.openai.test"
        });

        var act = async () => await retryProvider.CompleteAsync(req, CancellationToken.None);
        var ex = await act.Should().ThrowAsync<LlmProviderException>();
        ex.Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(3));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> _fn;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> fn) => _fn = fn;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_fn(request, cancellationToken));
    }
}
