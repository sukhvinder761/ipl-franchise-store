using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace IPLStore.Api.Tests;

/// <summary>The assessment's example walkthrough, end to end over HTTP.</summary>
public sealed class WalkthroughApiTests : IClassFixture<StoreApiFactory>
{
    private readonly StoreApiFactory _api;
    public WalkthroughApiTests(StoreApiFactory api) => _api = api;

    [Fact]
    public async Task Full_walkthrough()
    {
        var anon = _api.CreateClient();
        var asha = _api.As("asha");
        var ravi = _api.As("ravi");
        var admin = _api.As("store-admin", admin: true);

        // Product list, page size 2
        var page = await (await anon.GetAsync("/api/v1/products?pageSize=2")).Body();
        Assert.Equal(["MI Jersey", "CSK Cap"], page.GetProperty("items").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        Assert.True(page.GetProperty("totalCount").GetInt32() > 2);
        Assert.False(string.IsNullOrEmpty(page.GetProperty("continuationToken").GetString()));

        // Search: type Cap + franchise CSK
        var caps = (await (await anon.GetAsync("/api/v1/products?type=cap&franchise=Chennai%20Super%20Kings")).Body()).GetProperty("items");
        var cap = Assert.Single(caps.EnumerateArray());
        Assert.Equal(499.00m, cap.GetProperty("price").GetDecimal());
        Assert.Equal("InStock", cap.GetProperty("stockStatus").GetString());

        // Asha's cart
        Assert.Equal(3998.00m, (await (await asha.SetItem("mi-jersey", 2)).Body()).GetProperty("total").GetDecimal());
        Assert.Equal(5495.00m, (await (await asha.SetItem("csk-cap", 3)).Body()).GetProperty("total").GetDecimal());
        var key = Guid.NewGuid().ToString("N");
        var once = await asha.SetItem("kkr-signed-photo", 1, key);
        var twice = await asha.SetItem("kkr-signed-photo", 1, key); // double-click
        Assert.Equal(10494.00m, (await twice.Body()).GetProperty("total").GetDecimal());
        Assert.False(once.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", twice.Headers.GetValues("Idempotent-Replayed").Single());

        // One photo is left; Ravi holds it in his cart.
        var photo = await anon.GetAsync("/api/v1/products/kkr-signed-photo");
        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/admin/products/kkr-signed-photo") { Content = JsonContent.Create(new { price = 4999.00m, stockQuantity = 1, reason = "One unit reserved for display" }) };
        put.Headers.TryAddWithoutValidation("If-Match", photo.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(put)).StatusCode);
        // Asha's line was added when 2 were in stock; she wants 1, so she can still buy it.
        Assert.Equal(HttpStatusCode.OK, (await ravi.SetItem("kkr-signed-photo", 1)).StatusCode);

        // Simultaneous checkouts
        var results = await Task.WhenAll(asha.Checkout("order-asha-0001"), ravi.Checkout("order-ravi-0001"));
        var winner = Assert.Single(results, r => r.StatusCode == HttpStatusCode.Created);
        var loser = Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        var problem = await loser.Body();
        Assert.Equal("CHECKOUT_REJECTED", problem.GetProperty("code").GetString());
        Assert.Equal("OUT_OF_STOCK", problem.GetProperty("lines")[0].GetProperty("reason").GetString());

        var ashaWon = winner == results[0];
        var stock = (await (await anon.GetAsync("/api/v1/products?pageSize=10")).Body()).GetProperty("items").EnumerateArray()
            .ToDictionary(p => p.GetProperty("id").GetString()!, p => p.GetProperty("stockQuantity").GetInt32());
        Assert.Equal(0, stock["kkr-signed-photo"]);
        if (ashaWon)
        {
            Assert.Equal(10494.00m, (await winner.Body()).GetProperty("total").GetDecimal());
            Assert.Equal(48, stock["mi-jersey"]);
            Assert.Equal(97, stock["csk-cap"]);
            Assert.Single((await (await ravi.GetAsync("/api/v1/cart")).Body()).GetProperty("lines").EnumerateArray()); // Ravi's cart kept
        }
        else
        {
            Assert.Equal(50, stock["mi-jersey"]); // Asha's whole order rejected: nothing deducted
            Assert.Equal(3, (await (await asha.GetAsync("/api/v1/cart")).Body()).GetProperty("lines").GetArrayLength());
            return; // remaining steps assume Asha won (as in the brief)
        }
        Assert.Equal("/api/v1/orders/order-asha-0001", winner.Headers.Location!.OriginalString);

        // Retry with the same order id
        var retry = await asha.Checkout("order-asha-0001");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(48, (await (await anon.GetAsync("/api/v1/products/mi-jersey")).Body()).GetProperty("stockQuantity").GetInt32());

        // Admin raises the cap price; the order history keeps ₹499
        var capResponse = await anon.GetAsync("/api/v1/products/csk-cap");
        var raise = new HttpRequestMessage(HttpMethod.Put, "/api/v1/admin/products/csk-cap") { Content = JsonContent.Create(new { price = 549.00m, stockQuantity = 97, reason = "Season price" }) };
        raise.Headers.TryAddWithoutValidation("If-Match", capResponse.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(raise)).StatusCode);

        var orders = (await (await asha.GetAsync("/api/v1/orders")).Body()).GetProperty("items");
        var order = Assert.Single(orders.EnumerateArray());
        Assert.Equal(10494.00m, order.GetProperty("total").GetDecimal());
        Assert.Equal(499.00m, order.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("productId").GetString() == "csk-cap").GetProperty("unitPrice").GetDecimal());
        Assert.Equal(549.00m, (await (await anon.GetAsync("/api/v1/products/csk-cap")).Body()).GetProperty("price").GetDecimal());
    }
}
