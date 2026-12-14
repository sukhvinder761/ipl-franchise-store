using IPLStore.Api.Endpoints;
using IPLStore.Api.Infrastructure;
using IPLStore.Application.Services;
using IPLStore.Infrastructure;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

// Composition root: wiring only. Rules live in IPLStore.Application; storage in IPLStore.Infrastructure.
var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---- Logging: structured JSON outside Development, with scopes (correlation id) on every line.
builder.Logging.ClearProviders();
if (builder.Environment.IsDevelopment()) builder.Logging.AddSimpleConsole(o => { o.IncludeScopes = true; o.SingleLine = true; });
else builder.Logging.AddJsonConsole(o => { o.IncludeScopes = true; o.UseUtcTimestamp = true; });

// ---- Telemetry: traces + metrics. Azure Monitor when a connection string is present, else OTLP if configured.
AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true); // Cosmos SDK spans
var otel = builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("ipl-store-api"))
    .WithTracing(t => t
        .AddSource(StoreTelemetry.Name, "Azure.Cosmos.Operation")
        .AddAspNetCoreInstrumentation(o => o.Filter = http => !http.Request.Path.StartsWithSegments("/health"))
        .AddHttpClientInstrumentation())
    .WithMetrics(m => m.AddMeter(StoreTelemetry.Name, "System.Runtime").AddAspNetCoreInstrumentation());
if (!string.IsNullOrWhiteSpace(config["APPLICATIONINSIGHTS_CONNECTION_STRING"])) otel.UseAzureMonitor();
else if (!string.IsNullOrWhiteSpace(config["OTEL_EXPORTER_OTLP_ENDPOINT"])) otel.UseOtlpExporter();

// ---- Application + storage, auth, errors, limits, health.
builder.Services.AddStoreInfrastructure(config, builder.Environment);
builder.Services.AddStoreAuth(config, builder.Environment);
builder.Services.AddStoreRateLimiting(config);
builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = ProblemDetailsExceptionHandler.Customize);
builder.Services.AddExceptionHandler<ProblemDetailsExceptionHandler>();
builder.Services.AddRequestTimeouts(o => o.DefaultPolicy = new() { Timeout = TimeSpan.FromSeconds(15), TimeoutStatusCode = StatusCodes.Status503ServiceUnavailable });
builder.Services.AddOpenApi();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(config.GetSection("Cors:Origins").Get<string[]>() ?? [])
    .WithHeaders("Content-Type", "Authorization", "Idempotency-Key", "If-Match", "X-Correlation-ID", "X-Demo-User", "X-Demo-Roles")
    .WithExposedHeaders("ETag", "Retry-After", "X-Correlation-ID", "Idempotent-Replayed", "Location", "api-version")
    .WithMethods("GET", "PUT", "POST", "DELETE")));
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    // Behind Container Apps ingress / the web tier's reverse proxy the API is not publicly reachable, so the
    // first hop is trusted. Keep false wherever the API is directly exposed, or rate-limit keys could be spoofed.
    if (config.GetValue<bool>("Network:TrustForwardedHeaders")) { o.KnownIPNetworks.Clear(); o.KnownProxies.Clear(); }
});

var app = builder.Build();

// Say which store is active, so nobody has to guess whether a run used Cosmos DB.
var storageProvider = config["Storage:Provider"] ?? "Cosmos";
if (string.Equals(storageProvider, "InMemory", StringComparison.OrdinalIgnoreCase))
    app.Logger.LogWarning("Storage: InMemory (data is lost on restart; not allowed in Production)");
else
    app.Logger.LogInformation("Storage: Azure Cosmos DB at {Endpoint}, database {Database}", config["Cosmos:Endpoint"], config["Cosmos:Database"] ?? "IPLStore");

app.UseForwardedHeaders();
app.UseMiddleware<CorrelationId>();
app.UseExceptionHandler();
app.UseStatusCodePages(); // problem details for framework 401/403/404/405
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.UseSecurityHeaders();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseRequestTimeouts();

if (app.Environment.IsDevelopment()) app.MapOpenApi();
// Liveness: process is up (no dependencies, so a Cosmos outage does not restart healthy replicas).
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
// Readiness: dependencies reachable; the platform stops routing traffic to a replica that cannot reach Cosmos.
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });
app.MapStoreV1();

app.Run();

public partial class Program;
