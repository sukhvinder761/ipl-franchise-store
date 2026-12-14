using System.Net.Http.Json;
using System.Text.Json;
using IPLStore.Infrastructure.InMemory;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace IPLStore.Api.Tests;

/// <summary>Runs the real API pipeline (auth, rate limits, problem details) over the in-memory store.</summary>
public sealed class StoreApiFactory : WebApplicationFactory<Program>
{
    public int CheckoutBurst { get; init; } = 1000;
    public int SearchPerMinute { get; init; } = 10_000;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Storage:Provider", "InMemory");
        builder.UseSetting("Auth:Mode", "Development");
        builder.UseSetting("RateLimits:CheckoutBurst", CheckoutBurst.ToString());
        builder.UseSetting("RateLimits:CheckoutRefillSeconds", "60");
        builder.UseSetting("RateLimits:SearchPermitsPerMinute", SearchPerMinute.ToString());
    }

    public InMemoryDatabase Db => Services.GetRequiredService<InMemoryDatabase>();

    public HttpClient As(string user, bool admin = false)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Demo-User", user);
        if (admin) client.DefaultRequestHeaders.Add("X-Demo-Roles", "catalog.admin");
        return client;
    }
}

public static class Http
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static Task<HttpResponseMessage> SetItem(this HttpClient c, string productId, int qty, string? key = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/cart/items/{productId}") { Content = JsonContent.Create(new { quantity = qty }) };
        req.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        return c.SendAsync(req);
    }

    public static Task<HttpResponseMessage> Checkout(this HttpClient c, string orderId, decimal? expectedTotal = null) =>
        c.PostAsJsonAsync("/api/v1/checkout", new { orderId, expectedTotal });

    public static async Task<JsonElement> Body(this HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
}
