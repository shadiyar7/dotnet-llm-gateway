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
}
