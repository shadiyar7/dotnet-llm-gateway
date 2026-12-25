using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using LlmGateway.Api.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;

namespace LlmGateway.IntegrationTests;

public sealed class GatewayApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public GatewayApiTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:AllowFaultInjection", "true");
        });
    }

    [Fact]
    public async Task HealthAndProvidersStatus_ReturnOk()
    {
        using var client = _factory.CreateClient();

        var health = await client.GetAsync("/health");
        health.StatusCode.Should().Be(HttpStatusCode.OK);
        var healthBody = await health.Content.ReadAsStringAsync();
        healthBody.Should().Contain("dotnet-llm-gateway");

        var status = await client.GetAsync("/api/v1/providers/status");
        status.StatusCode.Should().Be(HttpStatusCode.OK);
        (await status.Content.ReadAsStringAsync()).Should().Contain("Closed");
    }

    [Fact]
    public async Task ChatCompletions_JsonAndFallbackHeaders_Work()
    {
        using var client = _factory.CreateClient();

        var okResp = await client.PostAsJsonAsync("/api/v1/chat/completions", new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Integration test")]
        });
        okResp.StatusCode.Should().Be(HttpStatusCode.OK);
        okResp.Headers.GetValues("X-Provider-Used").Single().Should().Be("primary");
        okResp.Headers.GetValues("X-Fallback-Occurred").Single().Should().Be("false");

        var fbResp = await client.PostAsJsonAsync("/api/v1/chat/completions", new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Force fallback")],
            SimulatePrimaryFailure = true
        });
        fbResp.StatusCode.Should().Be(HttpStatusCode.OK);
        fbResp.Headers.GetValues("X-Provider-Used").Single().Should().Be("secondary");
        fbResp.Headers.GetValues("X-Fallback-Occurred").Single().Should().Be("true");

        var metricsResp = await client.GetAsync("/metrics");
        metricsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var metricsText = await metricsResp.Content.ReadAsStringAsync();
        metricsText.Should().Contain("llm_gateway_requests_total");
        metricsText.Should().Contain("llm_gateway_ttft_ms");
        metricsText.Should().Contain("llm_gateway_circuit_breaker_state");
    }

    [Fact]
    public async Task ChatCompletions_SseStream_EndsWithDoneMarker()
    {
        using var client = _factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/chat/completions")
        {
            Content = JsonContent.Create(new ChatCompletionRequest
            {
                Messages = [new ChatMessage("user", "Stream tokens")],
                Stream = true
            })
        };

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("data: ");
        body.Should().Contain("data: [DONE]");
    }

    [Fact]
    public async Task AsyncCompletions_Returns202_AndCompletesViaBackgroundWorker()
    {
        using var client = _factory.CreateClient();

        var enqueue = await client.PostAsJsonAsync("/api/v1/completions/async", new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Async channel test")]
        });
        enqueue.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var accepted = await enqueue.Content.ReadFromJsonAsync<AsyncCompletionAccepted>();
        accepted.Should().NotBeNull();

        AsyncCompletionJobStatus? status = null;
        for (var i = 0; i < 40; i++)
        {
            var poll = await client.GetAsync(accepted!.StatusUrl);
            poll.StatusCode.Should().Be(HttpStatusCode.OK);
            status = await poll.Content.ReadFromJsonAsync<AsyncCompletionJobStatus>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (status?.State == AsyncJobState.Completed)
            {
                break;
            }

            await Task.Delay(50);
        }

        status.Should().NotBeNull();
        status!.State.Should().Be(AsyncJobState.Completed);
        status.Result.Should().NotBeNull();
    }

    [Fact]
    public async Task SignalRHub_StreamsChunksOverTestServer()
    {
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/llm-stream"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
            })
            .Build();

        await connection.StartAsync();

        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in connection.StreamAsync<LlmStreamChunk>(
            "StreamCompletion",
            new ChatCompletionRequest { Messages = [new ChatMessage("user", "SignalR live test")] }))
        {
            chunks.Add(chunk);
        }

        chunks.Should().NotBeEmpty();
        chunks[^1].IsFinal.Should().BeTrue();
    }

    [Fact]
    public async Task AsyncCompletions_IdempotencyKey_ReturnsExistingJobId()
    {
        using var client = _factory.CreateClient();
        var reqBody = new ChatCompletionRequest { Messages = [new ChatMessage("user", "Idempotent call")] };

        using var firstMsg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/completions/async")
        {
            Content = JsonContent.Create(reqBody)
        };
        firstMsg.Headers.Add("Idempotency-Key", "req-idem-42");

        using var secondMsg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/completions/async")
        {
            Content = JsonContent.Create(reqBody)
        };
        secondMsg.Headers.Add("Idempotency-Key", "req-idem-42");

        var first = await client.SendAsync(firstMsg);
        var second = await client.SendAsync(secondMsg);

        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        second.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var firstAccepted = await first.Content.ReadFromJsonAsync<AsyncCompletionAccepted>();
        var secondAccepted = await second.Content.ReadFromJsonAsync<AsyncCompletionAccepted>();
        secondAccepted!.JobId.Should().Be(firstAccepted!.JobId);
    }

    [Fact]
    public async Task AsyncCompletions_Returns429WithRetryAfter_WhenChannelSaturated()
    {
        await using var saturatedFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Backpressure:AsyncQueueCapacity", "1");
            builder.UseSetting("Gateway:Backpressure:WorkerConcurrency", "1");
            builder.UseSetting("Gateway:Providers:primary:SimulatedFirstTokenDelayMs", "250");
        });

        using var client = saturatedFactory.CreateClient();
        var tasks = Enumerable.Range(0, 8)
            .Select(i => client.PostAsJsonAsync("/api/v1/completions/async", new ChatCompletionRequest
            {
                Messages = [new ChatMessage("user", $"Burst item {i}")]
            }));

        var responses = await Task.WhenAll(tasks);
        var rejected = responses.Where(r => r.StatusCode == HttpStatusCode.TooManyRequests).ToList();
        rejected.Should().NotBeEmpty();
        rejected[0].Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(2));

        var metricsText = await (await client.GetAsync("/metrics")).Content.ReadAsStringAsync();
        metricsText.Should().Contain("llm_gateway_backpressure_rejections_total");
    }

    [Fact]
    public async Task ApiKeyAuth_RejectsUnauthorized_AndAcceptsValidTenantKey()
    {
        await using var authFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Auth:RequireApiKey", "true");
            builder.UseSetting("Gateway:Auth:ApiKeys:secret-tenant-key", "acme-corp");
        });

        using var client = authFactory.CreateClient();

        // Health probes stay accessible without an API key.
        (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);

        var unauth = await client.PostAsJsonAsync("/api/v1/chat/completions", new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "No key")]
        });
        unauth.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var authedReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/chat/completions")
        {
            Content = JsonContent.Create(new ChatCompletionRequest
            {
                Messages = [new ChatMessage("user", "Valid key")]
            })
        };
        authedReq.Headers.Add("X-Api-Key", "secret-tenant-key");

        var authed = await client.SendAsync(authedReq);
        authed.StatusCode.Should().Be(HttpStatusCode.OK);
        authed.Headers.GetValues("X-Tenant-Id").Single().Should().Be("acme-corp");
    }

    [Fact]
    public async Task FaultInjectionDisabled_DoesNotTriggerFallback()
    {
        await using var safeFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:AllowFaultInjection", "false");
        });

        using var client = safeFactory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/v1/chat/completions", new ChatCompletionRequest
        {
            Messages = [new ChatMessage("user", "Try spoofing 429")],
            SimulatePrimaryFailure = true
        });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        resp.Headers.GetValues("X-Provider-Used").Single().Should().Be("primary");
        resp.Headers.GetValues("X-Fallback-Occurred").Single().Should().Be("false");
    }

    [Fact]
    public async Task HealthProbes_ReturnLiveAndReady_AndCorrelationHeadersPresent()
    {
        using var client = _factory.CreateClient();

        using var liveReq = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        liveReq.Headers.Add("X-Request-Id", "trace-req-99");
        var liveResp = await client.SendAsync(liveReq);

        liveResp.StatusCode.Should().Be(HttpStatusCode.OK);
        liveResp.Headers.GetValues("X-Request-Id").Single().Should().Be("trace-req-99");
        liveResp.Headers.Contains("X-Trace-Id").Should().BeTrue();

        var readyResp = await client.GetAsync("/health/ready");
        readyResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await readyResp.Content.ReadAsStringAsync()).Should().Contain("\"ready\"");
    }
}
