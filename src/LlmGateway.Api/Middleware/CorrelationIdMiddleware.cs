using System.Diagnostics;

namespace LlmGateway.Api.Middleware;

public sealed class CorrelationIdMiddleware
{
    public const string RequestIdHeader = "X-Request-Id";
    public const string TraceIdHeader = "X-Trace-Id";

    private readonly RequestDelegate _next;

    public CorrelationIdMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var requestId = context.Request.Headers[RequestIdHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(requestId))
        {
            requestId = Guid.NewGuid().ToString("N");
        }

        context.Items[RequestIdHeader] = requestId;
        context.Response.Headers[RequestIdHeader] = requestId;

        var activity = Activity.Current;
        if (activity is not null)
        {
            activity.SetTag("http.request_id", requestId);
            context.Response.Headers[TraceIdHeader] = activity.TraceId.ToString();
        }

        await _next(context);
    }
}
