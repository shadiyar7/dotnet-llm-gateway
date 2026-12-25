using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using LlmGateway.Api.Backpressure;
using LlmGateway.Api.Models;
using LlmGateway.Api.Resilience;

namespace LlmGateway.Api.Endpoints;

public static class GatewayEndpoints
{
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapGatewayEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", (
            ProviderResilienceRegistry registry,
            ICompletionJobQueue queue,
            IJobStore jobStore) =>
        {
            return Results.Ok(new
            {
                status = "ok",
                service = "dotnet-llm-gateway",
                jobStore = jobStore.BackendName,
                queueDepth = queue.QueueDepth,
                queueCapacity = queue.Capacity,
                providers = registry.GetSnapshots()
            });
        })
        .WithName("HealthCheck")
        .WithTags("Operations");

        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }))
            .WithName("LivenessProbe")
            .WithTags("Operations");

        app.MapGet("/health/ready", async (
            ProviderResilienceRegistry registry,
            IJobStore jobStore,
            CancellationToken ct) =>
        {
            var storeHealthy = await jobStore.IsHealthyAsync(ct);
            var providers = registry.GetSnapshots();
            var hasHealthyProvider = providers.Any(p => !string.Equals(p.CircuitBreakerState, "Open", StringComparison.Ordinal));
            var ready = storeHealthy && hasHealthyProvider;

            var payload = new
            {
                status = ready ? "ready" : "not_ready",
                jobStore = jobStore.BackendName,
                jobStoreHealthy = storeHealthy,
                hasHealthyProvider,
                providers
            };

            return ready
                ? Results.Ok(payload)
                : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
        })
        .WithName("ReadinessProbe")
        .WithTags("Operations");

        app.MapGet("/api/v1/providers/status", (
            ProviderResilienceRegistry registry,
            ICompletionJobQueue queue) =>
        {
            return Results.Ok(new
            {
                queueDepth = queue.QueueDepth,
                queueCapacity = queue.Capacity,
                providers = registry.GetSnapshots()
            });
        })
        .WithName("GetProviderStatus")
        .WithTags("Operations");

        app.MapPost("/api/v1/chat/completions", async (
            ChatCompletionRequest request,
            HttpContext httpContext,
            ILlmRouter router,
            CancellationToken ct) =>
        {
            var validationError = ValidateRequest(request);
            if (validationError is not null)
            {
                return Results.ValidationProblem(validationError);
            }

            if (request.Stream)
            {
                await using var enumerator = router.StreamAsync(request, ct).GetAsyncEnumerator(ct);
                bool hasFirst;
                try
                {
                    hasFirst = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return Results.Empty;
                }
                catch (Exception ex)
                {
                    return Results.Problem(
                        title: "All upstream LLM providers failed",
                        detail: ex.Message,
                        statusCode: StatusCodes.Status502BadGateway);
                }

                httpContext.Response.StatusCode = StatusCodes.Status200OK;
                httpContext.Response.ContentType = "text/event-stream";
                httpContext.Response.Headers.CacheControl = "no-cache";
                httpContext.Response.Headers.Connection = "keep-alive";
                httpContext.Response.Headers["X-Accel-Buffering"] = "no";

                if (hasFirst)
                {
                    try
                    {
                        var current = enumerator.Current;
                        do
                        {
                            var json = JsonSerializer.Serialize(current, SseJsonOptions);
                            await httpContext.Response.WriteAsync($"data: {json}\n\n", ct);
                            await httpContext.Response.Body.FlushAsync(ct);

                            if (!await enumerator.MoveNextAsync())
                            {
                                break;
                            }

                            current = enumerator.Current;
                        }
                        while (true);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return Results.Empty;
                    }
                    catch (Exception ex)
                    {
                        var errJson = JsonSerializer.Serialize(new { error = ex.Message }, SseJsonOptions);
                        await httpContext.Response.WriteAsync($"event: error\ndata: {errJson}\n\n", CancellationToken.None);
                        await httpContext.Response.Body.FlushAsync(CancellationToken.None);
                        return Results.Empty;
                    }
                }

                await httpContext.Response.WriteAsync("data: [DONE]\n\n", ct);
                await httpContext.Response.Body.FlushAsync(ct);
                return Results.Empty;
            }

            try
            {
                var response = await router.CompleteAsync(request, ct);
                httpContext.Response.Headers["X-Provider-Used"] = response.Provider;
                httpContext.Response.Headers["X-Fallback-Occurred"] = response.FallbackOccurred ? "true" : "false";
                httpContext.Response.Headers["X-Estimated-Cost-Usd"] =
                    response.Usage.EstimatedCostUsd.ToString("F8", CultureInfo.InvariantCulture);
                httpContext.Response.Headers["X-TTFT-Ms"] =
                    response.TtftMs.ToString("F2", CultureInfo.InvariantCulture);

                return Results.Ok(response);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(
                    title: "All upstream LLM providers failed",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status502BadGateway);
            }
        })
        .WithName("ChatCompletions")
        .WithTags("Completions");

        app.MapPost("/api/v1/completions/async", async (
            ChatCompletionRequest request,
            HttpContext httpContext,
            ICompletionJobQueue queue,
            IJobStore jobStore,
            CancellationToken ct) =>
        {
            var validationError = ValidateRequest(request);
            if (validationError is not null)
            {
                return Results.ValidationProblem(validationError);
            }

            var jobId = $"job-{Guid.NewGuid():N}";
            var now = DateTimeOffset.UtcNow;

            var idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                var existingJobId = await jobStore.TryRegisterIdempotencyKeyAsync(idempotencyKey, jobId, ct);
                if (!string.IsNullOrEmpty(existingJobId))
                {
                    var existingStatus = await jobStore.GetAsync(existingJobId, ct);
                    var existingUrl = $"/api/v1/completions/async/{existingJobId}";
                    return Results.Accepted(
                        existingUrl,
                        new AsyncCompletionAccepted(
                            existingJobId,
                            existingStatus?.State.ToString() ?? AsyncJobState.Queued.ToString(),
                            existingUrl,
                            existingStatus?.CreatedAt ?? now));
                }
            }

            // Persist Queued state BEFORE enqueueing so a fast worker can never be overwritten.
            await jobStore.SaveAsync(new AsyncCompletionJobStatus(jobId, AsyncJobState.Queued, now, now), ct);
            var workItem = new QueuedCompletionWorkItem(jobId, request, now);

            if (!queue.TryEnqueue(workItem))
            {
                await jobStore.DeleteAsync(jobId, ct);
                httpContext.Response.Headers.RetryAfter = "2";
                return Results.Problem(
                    title: "Gateway queue saturated",
                    detail: $"Bounded Channel<T> capacity ({queue.Capacity}) reached. Retry shortly.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            var statusUrl = $"/api/v1/completions/async/{jobId}";
            return Results.Accepted(
                statusUrl,
                new AsyncCompletionAccepted(jobId, AsyncJobState.Queued.ToString(), statusUrl, now));
        })
        .WithName("EnqueueAsyncCompletion")
        .WithTags("Completions");

        app.MapGet("/api/v1/completions/async/{jobId}", async (
            string jobId,
            IJobStore jobStore,
            CancellationToken ct) =>
        {
            var status = await jobStore.GetAsync(jobId, ct);
            return status is null
                ? Results.NotFound(new { error = $"Job '{jobId}' not found." })
                : Results.Ok(status);
        })
        .WithName("GetAsyncCompletionStatus")
        .WithTags("Completions");

        return app;
    }

    private static Dictionary<string, string[]>? ValidateRequest(ChatCompletionRequest request)
    {
        var results = new List<ValidationResult>();
        var context = new ValidationContext(request);
        if (Validator.TryValidateObject(request, context, results, validateAllProperties: true) &&
            request.Messages.Count > 0)
        {
            return null;
        }

        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in results)
        {
            var key = result.MemberNames.FirstOrDefault() ?? "request";
            errors[key] = [result.ErrorMessage ?? "Invalid value."];
        }

        if (request.Messages.Count == 0 && !errors.ContainsKey(nameof(request.Messages)))
        {
            errors[nameof(request.Messages)] = ["At least one message is required."];
        }

        return errors;
    }
}
