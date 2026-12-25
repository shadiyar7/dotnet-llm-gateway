using LlmGateway.Api.Configuration;

namespace LlmGateway.Api.Middleware;

public sealed class ApiKeyAuthMiddleware
{
    public const string ApiKeyHeader = "X-Api-Key";
    public const string TenantIdHeader = "X-Tenant-Id";

    private readonly RequestDelegate _next;
    private readonly AuthOptions _authOptions;

    public ApiKeyAuthMiddleware(RequestDelegate next, AuthOptions authOptions)
    {
        _next = next;
        _authOptions = authOptions;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_authOptions.RequireApiKey || IsAnonymousPath(context.Request.Path))
        {
            await _next(context);
            return;
        }

        var apiKey = ExtractApiKey(context.Request);
        if (string.IsNullOrWhiteSpace(apiKey) ||
            !_authOptions.ApiKeys.TryGetValue(apiKey, out var tenantId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsJsonAsync(new
            {
                type = "https://tools.ietf.org/html/rfc9110#section-15.5.2",
                title = "Unauthorized",
                status = StatusCodes.Status401Unauthorized,
                detail = "A valid X-Api-Key header or Bearer token is required."
            });
            return;
        }

        context.Items["TenantId"] = tenantId;
        context.Response.Headers[TenantIdHeader] = tenantId;
        await _next(context);
    }

    private static bool IsAnonymousPath(PathString path) =>
        path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/metrics", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/swagger", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractApiKey(HttpRequest request)
    {
        var headerKey = request.Headers[ApiKeyHeader].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(headerKey))
        {
            return headerKey.Trim();
        }

        var authHeader = request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return authHeader["Bearer ".Length..].Trim();
        }

        return null;
    }
}
