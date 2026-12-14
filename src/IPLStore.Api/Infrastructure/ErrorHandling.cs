using System.Diagnostics;
using IPLStore.Application.Abstractions;
using IPLStore.Application.Errors;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace IPLStore.Api.Infrastructure;

/// <summary>
/// One place that turns exceptions into RFC 9457 problem details. Every problem carries a stable "code",
/// the trace id and the correlation id. Internal messages are never returned for 5xx.
/// </summary>
public sealed class ProblemDetailsExceptionHandler(IProblemDetailsService problems, ILogger<ProblemDetailsExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        if (exception is OperationCanceledException && http.RequestAborted.IsCancellationRequested) return true; // client went away

        var (status, code, title, detail) = exception switch
        {
            RequestValidationException e => (400, e.Code, "Validation failed", e.Message),
            BadHttpRequestException e => (e.StatusCode, "BAD_REQUEST", "Malformed request", "The request body or parameters could not be read."),
            ResourceNotFoundException e => (404, e.Code, "Not found", e.Message),
            BusinessConflictException e => (409, e.Code, "Conflict", e.Message),
            VersionMismatchException e => (412, e.Code, "Precondition failed", e.Message),
            VersionRequiredException e => (428, e.Code, "Precondition required", e.Message),
            DependencyUnavailableException e => (503, "DEPENDENCY_UNAVAILABLE", "Service temporarily unavailable", "Please retry shortly."),
            OperationCanceledException => (503, "TIMEOUT", "Service temporarily unavailable", "The request timed out. Please retry."),
            _ => (500, "INTERNAL_ERROR", "Unexpected error", "An unexpected error occurred.")
        };

        if (status >= 500) logger.LogError(exception, "Request failed with {Status} {Code}", status, code);
        else logger.LogInformation("Request rejected with {Status} {Code}", status, code);

        ProblemDetails problem = exception is RequestValidationException v
            ? new HttpValidationProblemDetails(v.Errors) { Status = status, Title = title, Detail = detail }
            : new ProblemDetails { Status = status, Title = title, Detail = detail };
        problem.Type = $"https://ipl-store.example/problems/{code.ToLowerInvariant().Replace('_', '-')}";
        problem.Extensions["code"] = code;
        if (exception is StoreException se)
            foreach (var (key, value) in se.Extensions) problem.Extensions[key] = value;

        var retryAfter = exception switch
        {
            DependencyUnavailableException d => d.RetryAfter ?? TimeSpan.FromSeconds(2),
            BusinessConflictException { Code: ErrorCodes.Contention } => TimeSpan.FromSeconds(1),
            OperationCanceledException => TimeSpan.FromSeconds(2),
            _ => (TimeSpan?)null
        };
        if (retryAfter is { } ra) http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(ra.TotalSeconds)).ToString();

        http.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem, Exception = exception });
    }

    /// <summary>Adds trace and correlation ids to every problem response, including framework-generated ones (401/403/404/429).</summary>
    public static void Customize(ProblemDetailsContext context)
    {
        context.ProblemDetails.Instance ??= context.HttpContext.Request.Path;
        if (!context.ProblemDetails.Extensions.ContainsKey("code"))
            context.ProblemDetails.Extensions["code"] = context.ProblemDetails.Status switch
            {
                400 => "BAD_REQUEST", 401 => "UNAUTHENTICATED", 403 => "FORBIDDEN", 404 => "NOT_FOUND",
                405 => "METHOD_NOT_ALLOWED", 415 => "UNSUPPORTED_MEDIA_TYPE", _ => "ERROR"
            };
        context.ProblemDetails.Extensions["traceId"] = Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;
        if (context.HttpContext.Items[CorrelationId.ItemKey] is string cid) context.ProblemDetails.Extensions["correlationId"] = cid;
    }
}
