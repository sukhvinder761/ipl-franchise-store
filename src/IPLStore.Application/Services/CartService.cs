using IPLStore.Application.Abstractions;
using IPLStore.Application.Contracts;
using IPLStore.Application.Errors;
using IPLStore.Domain.Entities;
using IPLStore.Domain.Rules;
using Microsoft.Extensions.Logging;

namespace IPLStore.Application.Services;

public sealed class CartService(ICartRepository carts, ICatalogRepository catalog, StoreContext store, TimeProvider clock, ILogger<CartService> logger)
{
    public const int MaxAttempts = 5;

    public async Task<CartView> GetAsync(string userId, CancellationToken ct) =>
        await BuildViewAsync(await carts.GetCartAsync(userId, ct) ?? NewCart(userId), ct);

    /// <summary>Adds a line or sets the quantity of an existing line (1-10, never above available stock).</summary>
    public Task<Outcome<CartView>> SetQuantityAsync(string userId, string productId, int quantity, string? idempotencyKey, CancellationToken ct)
    {
        Guard.ClientId(idempotencyKey, "Idempotency-Key");
        Guard.ProductId(productId);
        if (quantity is < StoreRules.MinLineQuantity or > StoreRules.MaxLineQuantity)
            throw RequestValidationException.For("quantity", $"quantity must be between {StoreRules.MinLineQuantity} and {StoreRules.MaxLineQuantity}. Use DELETE to remove a line.");

        return MutateAsync(userId, idempotencyKey!, $"set|{productId}|{quantity}", async cart =>
        {
            var product = await catalog.GetProductAsync(productId, ct);
            if (product is not { IsActive: true }) throw new ResourceNotFoundException($"Product '{productId}' was not found.");
            if (quantity > product.StockQuantity)
            {
                var ex = new BusinessConflictException(ErrorCodes.InsufficientStock,
                    product.StockQuantity == 0 ? $"{product.Name} is out of stock." : $"Only {product.StockQuantity} of {product.Name} available.");
                ex.Extensions["productId"] = productId;
                ex.Extensions["available"] = product.StockQuantity;
                throw ex;
            }
            var line = cart.Items.Find(i => i.ProductId == productId);
            if (line is null)
            {
                if (cart.Items.Count >= StoreRules.MaxCartLines)
                    throw new BusinessConflictException(ErrorCodes.CartLineLimit, $"A cart can hold at most {StoreRules.MaxCartLines} different products.");
                cart.Items.Add(new CartLine { ProductId = productId, Quantity = quantity, AddedPrice = product.Price });
            }
            else
            {
                // AddedPrice is deliberately kept: a quantity change must not silently accept a price change.
                line.Quantity = quantity;
            }
        }, ct);
    }

    /// <summary>Removes a line. Removing a line that is not in the cart succeeds (DELETE is idempotent).</summary>
    public Task<Outcome<CartView>> RemoveAsync(string userId, string productId, string? idempotencyKey, CancellationToken ct)
    {
        Guard.ClientId(idempotencyKey, "Idempotency-Key");
        Guard.ProductId(productId);
        return MutateAsync(userId, idempotencyKey!, $"remove|{productId}", cart =>
        {
            cart.Items.RemoveAll(i => i.ProductId == productId);
            return Task.CompletedTask;
        }, ct);
    }

    /// <summary>
    /// Idempotent, optimistic read-modify-write. The cart and the idempotency record are written in one batch in the
    /// user's partition, so "applied" and "remembered as applied" can never diverge.
    /// </summary>
    private async Task<Outcome<CartView>> MutateAsync(string userId, string key, string fingerprint, Func<Cart, Task> apply, CancellationToken ct)
    {
        var hash = Guard.Hash(fingerprint);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var prior = await carts.GetIdempotencyAsync(userId, IdempotencyId(key), ct);
            if (prior is not null)
            {
                if (prior.RequestHash != hash)
                    throw new BusinessConflictException(ErrorCodes.IdempotencyKeyReused, "This Idempotency-Key was already used for a different cart change.");
                StoreTelemetry.IdempotentReplays.Add(1, new KeyValuePair<string, object?>("operation", "cart"));
                return new Outcome<CartView>(await BuildViewAsync(prior.Result ?? NewCart(userId), ct), Replayed: true);
            }

            var existing = await carts.GetCartAsync(userId, ct);
            var cart = existing ?? NewCart(userId);
            await apply(cart);
            var now = clock.GetUtcNow();
            cart.UpdatedAtUtc = now;
            var snapshot = cart.Clone();
            snapshot.ETag = null;
            var record = new IdempotencyRecord
            {
                Id = IdempotencyId(key), StoreId = store.StoreId, UserId = userId, Operation = "cart",
                RequestHash = hash, ResourceId = cart.Id, Result = snapshot, CreatedAtUtc = now, UpdatedAtUtc = now
            };
            try
            {
                var saved = await carts.SaveCartAsync(cart, existing?.ETag, record, ct);
                return new Outcome<CartView>(await BuildViewAsync(saved, ct), Replayed: false);
            }
            catch (Exception ex) when (ex is ConcurrencyException or DuplicateException)
            {
                // Another tab/request changed the cart, or the same key raced us. Re-read and decide again.
                logger.LogDebug("Cart write conflict for attempt {Attempt}: {Reason}", attempt + 1, ex.GetType().Name);
                await Guard.Backoff(attempt, ct);
            }
        }
        throw new BusinessConflictException(ErrorCodes.Contention, "The cart is being changed concurrently. Please retry.");
    }

    /// <summary>Prices and stock are re-read on every view so the cart flags anything that changed since it was added.</summary>
    internal async Task<CartView> BuildViewAsync(Cart cart, CancellationToken ct)
    {
        var products = (await catalog.GetProductsAsync(cart.Items.Select(i => i.ProductId).ToList(), ct)).ToDictionary(p => p.Id);
        var lines = cart.Items.Select(item =>
        {
            products.TryGetValue(item.ProductId, out var p);
            if (p is not { IsActive: true })
                return new CartLineView(item.ProductId, item.ProductId, "", item.Quantity, item.AddedPrice, item.AddedPrice, 0m, false, 0, LineIssues.Unavailable);
            var issue = p.StockQuantity == 0 ? LineIssues.OutOfStock : p.StockQuantity < item.Quantity ? LineIssues.InsufficientStock : null;
            return new CartLineView(p.Id, p.Name, p.Franchise, item.Quantity, item.AddedPrice, p.Price, p.Price * item.Quantity,
                p.Price != item.AddedPrice, p.StockQuantity, issue);
        }).ToList();
        var subtotal = lines.Sum(l => l.LineTotal);
        var shipping = StoreRules.Shipping(subtotal);
        return new CartView(lines, subtotal, shipping, subtotal + shipping,
            RequiresPriceAcceptance: lines.Any(l => l.PriceChanged),
            CanCheckout: lines.Count > 0 && lines.All(l => l.Issue is null));
    }

    internal static string IdempotencyId(string key) => $"idem:cart:{key}";
    private Cart NewCart(string userId) => new() { Id = "cart", StoreId = store.StoreId, UserId = userId };
}
