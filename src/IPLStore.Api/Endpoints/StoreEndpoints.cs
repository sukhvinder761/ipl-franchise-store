using IPLStore.Api.Infrastructure;
using IPLStore.Application.Contracts;
using IPLStore.Application.Services;
using Microsoft.AspNetCore.Mvc;

namespace IPLStore.Api.Endpoints;

/// <summary>
/// v1 HTTP surface. Endpoints only translate HTTP (route, headers, status codes) to application calls; all rules live
/// in the application layer. A future v2 gets its own group and contracts and reuses the same services.
/// </summary>
public static class StoreEndpoints
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    public static RouteGroupBuilder MapStoreV1(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup("/api/v1").WithTags("v1");
        v1.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers["api-version"] = "1.1";
            return await next(ctx);
        });

        // Catalogue: anonymous, rate-limited per client.
        var products = v1.MapGroup("/products").RequireRateLimiting(RateLimits.Search);
        products.MapGet("/", async ([AsParameters] ProductQueryParams q, CatalogService catalog, CancellationToken ct) =>
            Results.Ok(await catalog.ListAsync(new ProductQuery(q.Search, q.Type, q.Franchise, q.InStock ?? false, q.PageSize, q.ContinuationToken), ct)))
            .WithName("ListProducts");
        products.MapGet("/{id}", async (string id, HttpContext http, CatalogService catalog, CancellationToken ct) =>
        {
            var product = await catalog.GetAsync(id, ct);
            http.Response.Headers.ETag = product.Version;
            return Results.Ok(product);
        }).WithName("GetProduct");

        // Cart: per authenticated shopper. Every mutation needs an Idempotency-Key.
        var cart = v1.MapGroup("/cart").RequireAuthorization(Auth.ShopperPolicy);
        cart.MapGet("/", async (HttpContext http, CartService carts, CancellationToken ct) => Results.Ok(await carts.GetAsync(http.User.UserId(), ct)));
        cart.MapPut("/items/{productId}", async (string productId, SetCartItemRequest body, HttpContext http, CartService carts, CancellationToken ct) =>
            Replayable(http, await carts.SetQuantityAsync(http.User.UserId(), productId, body.Quantity, http.Request.Headers[IdempotencyKeyHeader], ct)));
        cart.MapDelete("/items/{productId}", async (string productId, HttpContext http, CartService carts, CancellationToken ct) =>
            Replayable(http, await carts.RemoveAsync(http.User.UserId(), productId, http.Request.Headers[IdempotencyKeyHeader], ct)));

        // Checkout: client-generated order id makes it idempotent. 201 first time, 200 + Idempotent-Replayed on retry.
        v1.MapPost("/checkout", async (CheckoutRequest body, HttpContext http, CheckoutService checkout, CancellationToken ct) =>
        {
            var outcome = await checkout.CheckoutAsync(http.User.UserId(), body, ct);
            if (outcome.Replayed)
            {
                http.Response.Headers[ReplayedHeader] = "true";
                return Results.Ok(outcome.Value);
            }
            return Results.Created($"/api/v1/orders/{outcome.Value.OrderId}", outcome.Value);
        }).RequireAuthorization(Auth.ShopperPolicy).RequireRateLimiting(RateLimits.Checkout);

        var orders = v1.MapGroup("/orders").RequireAuthorization(Auth.ShopperPolicy);
        orders.MapGet("/", async (DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int? pageSize, string? continuationToken, HttpContext http, OrderService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(http.User.UserId(), fromUtc, toUtc, pageSize, continuationToken, ct)));
        orders.MapGet("/{orderId}", async (string orderId, HttpContext http, OrderService service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(http.User.UserId(), orderId, ct)));

        // Admin: role-protected. Optimistic concurrency through If-Match (428 if missing, 412 if stale).
        var admin = v1.MapGroup("/admin/products").RequireAuthorization(Auth.CatalogAdminPolicy);
        admin.MapPut("/{id}", async (string id, ProductUpdateRequest body, [FromHeader(Name = "If-Match")] string? ifMatch, HttpContext http, CatalogService catalog, CancellationToken ct) =>
        {
            var product = await catalog.UpdateAsync(id, body, ifMatch, http.User.UserId(), ct);
            http.Response.Headers.ETag = product.Version;
            return Results.Ok(product);
        });
        admin.MapGet("/{id}/audit", async (string id, int? pageSize, string? continuationToken, CatalogService catalog, CancellationToken ct) =>
            Results.Ok(await catalog.AuditAsync(id, pageSize, continuationToken, ct)));

        return v1;
    }

    private static IResult Replayable(HttpContext http, Outcome<CartView> outcome)
    {
        if (outcome.Replayed) http.Response.Headers[ReplayedHeader] = "true";
        return Results.Ok(outcome.Value);
    }

    public sealed record ProductQueryParams(string? Search, string? Type, string? Franchise, bool? InStock, int? PageSize, string? ContinuationToken);
}
