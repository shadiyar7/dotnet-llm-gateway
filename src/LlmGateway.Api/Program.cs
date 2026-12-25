using LlmGateway.Api.Backpressure;
using LlmGateway.Api.Configuration;
using LlmGateway.Api.Endpoints;
using LlmGateway.Api.Hubs;
using LlmGateway.Api.Middleware;
using LlmGateway.Api.Observability;
using LlmGateway.Api.Providers;
using LlmGateway.Api.Resilience;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection(GatewayOptions.SectionName));
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<GatewayOptions>>().Value);
builder.Services.AddSingleton(sp => sp.GetRequiredService<GatewayOptions>().Resilience);
builder.Services.AddSingleton(sp => sp.GetRequiredService<GatewayOptions>().Backpressure);
builder.Services.AddSingleton(sp => sp.GetRequiredService<GatewayOptions>().Auth);

builder.Services.AddHttpClient();
builder.Services.AddSignalR();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new()
    {
        Title = ".NET 8 LLM Gateway",
        Version = "v1",
        Description = "Production-style LLM Gateway with SSE/SignalR streaming, Polly v8 resilience, bounded Channel backpressure, and OpenTelemetry."
    });
});

builder.Services.AddSingleton<GatewayMetrics>();
builder.Services.AddSingleton<IReadOnlyList<ILlmProvider>>(sp =>
{
    var options = sp.GetRequiredService<GatewayOptions>();
    var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
    return LlmProviderFactory.BuildOrderedProviders(options, httpClientFactory);
});
builder.Services.AddSingleton<ProviderResilienceRegistry>();
builder.Services.AddSingleton<ILlmRouter, FallbackLlmRouter>();
builder.Services.AddSingleton<ICompletionJobQueue, BoundedChannelJobQueue>();

var gatewaySettings = builder.Configuration.GetSection(GatewayOptions.SectionName).Get<GatewayOptions>() ?? new GatewayOptions();
if (!string.IsNullOrWhiteSpace(gatewaySettings.RedisConnectionString))
{
    builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    {
        var cfg = ConfigurationOptions.Parse(gatewaySettings.RedisConnectionString);
        cfg.AbortOnConnectFail = false;
        cfg.ConnectTimeout = 3000;
        return ConnectionMultiplexer.Connect(cfg);
    });
}

builder.Services.AddSingleton<IJobStore>(sp =>
{
    var mux = sp.GetService<IConnectionMultiplexer>();
    if (mux is not null)
    {
        return new RedisJobStore(mux);
    }

    return new InMemoryJobStore();
});

builder.Services.AddHostedService<CompletionWorkerService>();

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(GatewayMetrics.ServiceName, serviceVersion: GatewayMetrics.MeterVersion))
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddMeter(GatewayMetrics.ServiceName)
        .AddPrometheusExporter())
    .WithTracing(tracing => tracing
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddSource(GatewayMetrics.ServiceName));

var app = builder.Build();

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSwagger();
app.UseSwaggerUI();
app.UseMiddleware<ApiKeyAuthMiddleware>();

app.MapPrometheusScrapingEndpoint("/metrics");
app.MapHub<LlmStreamHub>("/hubs/llm-stream");
app.MapGatewayEndpoints();

app.Run();

public partial class Program;
