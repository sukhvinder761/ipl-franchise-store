using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace IPLStore.Api.Infrastructure;

/// <summary>
/// Accepts a caller's X-Correlation-ID (if well formed) or creates one, echoes it on the response, and puts it in the
/// logging scope and the current trace span, so one id links browser, API logs and Cosmos calls.
/// </summary>
public sealed partial class CorrelationId(RequestDelegate next, ILogger<CorrelationId> logger)
{
    public const string Header = "X-Correlation-ID";
    public const string ItemKey = "CorrelationId";

    [GeneratedRegex("^[A-Za-z0-9-]{8,64}$")] private static partial Regex Valid();

    public async Task InvokeAsync(HttpContext http)
    {
        var incoming = http.Request.Headers[Header].ToString();
        var id = Valid().IsMatch(incoming) ? incoming : Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
        http.Items[ItemKey] = id;
        http.Response.Headers[Header] = id;
        Activity.Current?.SetTag("correlation.id", id);
        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = id }))
            await next(http);
    }
}

public static class SecurityHeaders
{
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        var h = http.Response.Headers;
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h.CacheControl = "no-store"; // carts and orders are per-user; nothing here should be cached by intermediaries
        await next();
    });
}

public sealed class RateLimitOptions
{
    public int SearchPermitsPerMinute { get; set; } = 120;
    public int CheckoutBurst { get; set; } = 5;
    public int CheckoutRefillSeconds { get; set; } = 10;
}

public static class RateLimits
{
    public const string Search = "search";
    public const string Checkout = "checkout";

    /// <summary>
    /// Per-client limits: authenticated user id, else client IP. In-process limits are per replica (N replicas = N x the
    /// limit); a global limit belongs at the edge (Front Door WAF rate-limit rule), documented in DESIGN.md.
    /// </summary>
    public static IServiceCollection AddStoreRateLimiting(this IServiceCollection services, IConfiguration config)
    {
        var o = config.GetSection("RateLimits").Get<RateLimitOptions>() ?? new RateLimitOptions();
        services.AddRateLimiter(options =>
        {
            options.AddPolicy(Search, http => RateLimitPartition.GetSlidingWindowLimiter(ClientKey(http), _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = o.SearchPermitsPerMinute, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6, QueueLimit = 0
            }));
            options.AddPolicy(Checkout, http => RateLimitPartition.GetTokenBucketLimiter(ClientKey(http), _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = o.CheckoutBurst, TokensPerPeriod = 1, ReplenishmentPeriod = TimeSpan.FromSeconds(o.CheckoutRefillSeconds), QueueLimit = 0
            }));
            options.OnRejected = async (context, ct) =>
            {
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var ra) ? ra : TimeSpan.FromSeconds(o.CheckoutRefillSeconds);
                var http = context.HttpContext;
                http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                var problems = http.RequestServices.GetRequiredService<IProblemDetailsService>();
                await problems.WriteAsync(new ProblemDetailsContext
                {
                    HttpContext = http,
                    ProblemDetails = new ProblemDetails
                    {
                        Status = 429, Title = "Too many requests", Type = "https://ipl-store.example/problems/rate-limited",
                        Detail = "You are sending requests too quickly. Wait and retry.", Extensions = { ["code"] = "RATE_LIMITED" }
                    }
                });
            };
        });
        return services;
    }

    private static string ClientKey(HttpContext http) =>
        http.User.Identity?.IsAuthenticated == true ? $"user:{http.User.UserId()}" : $"ip:{http.Connection.RemoteIpAddress}";
}
