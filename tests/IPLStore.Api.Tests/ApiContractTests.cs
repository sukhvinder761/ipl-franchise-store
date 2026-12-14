using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace IPLStore.Api.Tests;

public sealed class ApiContractTests : IClassFixture<StoreApiFactory>
{
    private readonly StoreApiFactory _api;
    public ApiContractTests(StoreApiFactory api) => _api = api;

    private static async Task AssertProblem(HttpResponseMessage r, HttpStatusCode status, string code)
    {
        Assert.Equal(status, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        var body = await r.Body();
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("traceId").GetString()));
        Assert.False(string.IsNullOrEmpty(body.GetProperty("correlationId").GetString()));
    }

    [Fact]
    public async Task Validation_errors_are_400_problem_details_with_field_errors()
    {
        var r = await _api.As("val-user").SetItem("mi-jersey", 11);
        await AssertProblem(r, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.True((await r.Body()).GetProperty("errors").TryGetProperty("quantity", out _));
    }

    [Fact]
    public async Task Missing_idempotency_key_is_400()
    {
        var r = await _api.As("val-user").PutAsJsonAsync("/api/v1/cart/items/mi-jersey", new { quantity = 1 });
        await AssertProblem(r, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    [Fact]
    public async Task Malformed_json_is_400()
    {
        var r = await _api.As("val-user").PostAsync("/api/v1/checkout", new StringContent("{bad", System.Text.Encoding.UTF8, "application/json"));
        await AssertProblem(r, HttpStatusCode.BadRequest, "BAD_REQUEST");
    }

    [Fact]
    public async Task Unknown_product_is_404()
    {
        await AssertProblem(await _api.CreateClient().GetAsync("/api/v1/products/nope"), HttpStatusCode.NotFound, "NOT_FOUND");
    }

    [Fact]
    public async Task Over_stock_is_409_with_available_quantity()
    {
        var r = await _api.As("stock-user").SetItem("kkr-signed-photo", 3);
        await AssertProblem(r, HttpStatusCode.Conflict, "INSUFFICIENT_STOCK");
        Assert.Equal(2, (await r.Body()).GetProperty("available").GetInt32());
    }

    [Fact]
    public async Task Admin_update_needs_if_match_428_and_rejects_stale_412_and_returns_new_etag()
    {
        var admin = _api.As("admin-a", admin: true);
        HttpRequestMessage Put(string? etag, decimal price)
        {
            var m = new HttpRequestMessage(HttpMethod.Put, "/api/v1/admin/products/rcb-flag") { Content = JsonContent.Create(new { price, stockQuantity = 200, reason = "Price review" }) };
            if (etag is not null) m.Headers.TryAddWithoutValidation("If-Match", etag);
            return m;
        }
        await AssertProblem(await admin.SendAsync(Put(null, 349m)), (HttpStatusCode)428, "VERSION_REQUIRED");

        var etag = (await _api.CreateClient().GetAsync("/api/v1/products/rcb-flag")).Headers.ETag!.Tag;
        var ok = await admin.SendAsync(Put(etag, 349m));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.NotEqual(etag, ok.Headers.ETag!.Tag);

        await AssertProblem(await admin.SendAsync(Put(etag, 399m)), HttpStatusCode.PreconditionFailed, "VERSION_MISMATCH");
    }

    [Fact]
    public async Task Cart_requires_authentication_and_admin_requires_role()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.CreateClient().GetAsync("/api/v1/cart")).StatusCode);
        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/admin/products/rcb-flag") { Content = JsonContent.Create(new { price = 1m, stockQuantity = 1, reason = "hack" }) };
        put.Headers.TryAddWithoutValidation("If-Match", "\"x\"");
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.As("not-admin").SendAsync(put)).StatusCode);
    }

    [Fact]
    public async Task Shoppers_cannot_read_each_others_orders()
    {
        var owner = _api.As("owner-1");
        await owner.SetItem("rcb-flag", 1);
        Assert.Equal(HttpStatusCode.Created, (await owner.Checkout("order-owner-0001")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/api/v1/orders/order-owner-0001")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _api.As("intruder").GetAsync("/api/v1/orders/order-owner-0001")).StatusCode);
    }

    [Fact]
    public async Task Correlation_id_is_echoed_and_generated_when_absent()
    {
        var c = _api.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/products");
        req.Headers.Add("X-Correlation-ID", "client-corr-12345");
        Assert.Equal("client-corr-12345", (await c.SendAsync(req)).Headers.GetValues("X-Correlation-ID").Single());
        Assert.False(string.IsNullOrEmpty((await c.GetAsync("/api/v1/products")).Headers.GetValues("X-Correlation-ID").Single()));
    }

    /// <summary>Backwards-compatibility guard: v1 fields must never be removed or renamed. New fields may only be added.</summary>
    [Fact]
    public async Task V1_product_contract_keeps_all_original_fields_and_adds_stockStatus()
    {
        var product = (await (await _api.CreateClient().GetAsync("/api/v1/products?pageSize=1")).Body()).GetProperty("items")[0];
        string[] v1Fields = ["id", "name", "type", "franchise", "description", "price", "stockQuantity", "isLimitedEdition", "version"];
        foreach (var field in v1Fields) Assert.True(product.TryGetProperty(field, out _), $"v1 field '{field}' missing");
        Assert.True(product.TryGetProperty("stockStatus", out _)); // added in v1.1
    }

    [Fact]
    public async Task Page_size_is_capped_at_50()
    {
        var body = await (await _api.CreateClient().GetAsync("/api/v1/products?pageSize=1000")).Body();
        Assert.Equal(50, body.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task Health_endpoints()
    {
        Assert.Equal(HttpStatusCode.OK, (await _api.CreateClient().GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _api.CreateClient().GetAsync("/health/ready")).StatusCode);
    }
}

public sealed class RateLimitTests
{
    [Fact]
    public async Task Checkout_over_the_limit_is_429_with_retry_after_and_limits_are_per_client()
    {
        using var api = new StoreApiFactory { CheckoutBurst = 2 };
        var asha = api.As("asha");
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++) codes.Add((await asha.Checkout($"order-rl-{i:0000}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, codes[0]); // empty cart, but the request counted
        var limited = await asha.Checkout("order-rl-9999");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(int.Parse(limited.Headers.GetValues("Retry-After").Single()) >= 1);
        Assert.Equal("RATE_LIMITED", (await limited.Body()).GetProperty("code").GetString());

        // Another shopper has their own bucket.
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await api.As("ravi").Checkout("order-rl-ravi1")).StatusCode);
    }

    [Fact]
    public async Task Search_is_rate_limited()
    {
        using var api = new StoreApiFactory { SearchPerMinute = 3 };
        var c = api.CreateClient();
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/products")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await c.GetAsync("/api/v1/products")).StatusCode);
    }
}

public sealed class ConcurrencyApiTests
{
    [Fact]
    public async Task Double_submitted_checkout_over_http_creates_one_order()
    {
        using var api = new StoreApiFactory();
        api.Db.OperationDelay = TimeSpan.FromMilliseconds(2);
        var asha = api.As("asha");
        await asha.SetItem("mi-jersey", 1);
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => asha.Checkout("order-dbl-0001")));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK));
        var stock = (await (await api.CreateClient().GetAsync("/api/v1/products/mi-jersey")).Body()).GetProperty("stockQuantity").GetInt32();
        Assert.Equal(49, stock);
    }
}
