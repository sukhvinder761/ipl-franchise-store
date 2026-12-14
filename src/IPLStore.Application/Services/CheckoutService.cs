using IPLStore.Application.Abstractions;
using IPLStore.Application.Contracts;
using IPLStore.Application.Errors;
using IPLStore.Domain.Entities;
using IPLStore.Domain.Rules;
using Microsoft.Extensions.Logging;

namespace IPLStore.Application.Services;

/// <summary>
/// Checkout = validate every line, then one atomic batch in the catalogue partition that deducts stock (each product
/// conditional on the ETag read during validation) and creates the checkout record. Nothing else is required for
/// correctness: the order document and cart clean-up are idempotent follow-ups driven from that record.
/// </summary>
public sealed class CheckoutService(
    ICatalogRepository catalog, ICartRepository carts, IOrderRepository orders,
    StoreContext store, TimeProvider clock, ILogger<CheckoutService> logger)
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan CompletedRecordRetention = TimeSpan.FromDays(30);

    public async Task<Outcome<OrderView>> CheckoutAsync(string userId, CheckoutRequest request, CancellationToken ct)
    {
        Guard.ClientId(request.OrderId, "orderId");
        if (request.ExpectedTotal is { } t && (t < 0 || !StoreRules.IsValidPrice(t)))
            throw RequestValidationException.For("expectedTotal", "expectedTotal must be a non-negative amount with at most two decimal places.");

        using var activity = StoreTelemetry.ActivitySource.StartActivity("checkout");
        activity?.SetTag("order.id", request.OrderId);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            // 1. Replay detection. Two point reads (~1 RU each).
            var existing = await orders.GetOrderAsync(userId, request.OrderId, ct);
            if (existing is not null) return Replay(existing);
            var committed = await catalog.GetCheckoutRecordAsync(userId, request.OrderId, ct);
            if (committed is not null) return Replay(await CompleteAsync(committed, ct));

            // 2. Validate the whole cart against current stock and price. Collect every failing line.
            var cart = await carts.GetCartAsync(userId, ct);
            if (cart is null || cart.Items.Count == 0) throw new BusinessConflictException(ErrorCodes.CartEmpty, "Your cart is empty.");
            var products = (await catalog.GetProductsAsync(cart.Items.Select(i => i.ProductId).ToList(), ct)).ToDictionary(p => p.Id);

            var problems = new List<CheckoutLineProblem>();
            var priceChanges = new List<CheckoutLineProblem>();
            foreach (var line in cart.Items)
            {
                if (!products.TryGetValue(line.ProductId, out var p) || !p.IsActive)
                    problems.Add(new(line.ProductId, line.ProductId, LineIssues.Unavailable, line.Quantity, 0, line.AddedPrice, null));
                else if (p.StockQuantity < line.Quantity)
                    problems.Add(new(p.Id, p.Name, p.StockQuantity == 0 ? LineIssues.OutOfStock : LineIssues.InsufficientStock, line.Quantity, p.StockQuantity, line.AddedPrice, p.Price));
                else if (p.Price != line.AddedPrice)
                    priceChanges.Add(new(p.Id, p.Name, LineIssues.PriceChanged, line.Quantity, p.StockQuantity, line.AddedPrice, p.Price));
            }

            var subtotal = cart.Items.Where(i => products.ContainsKey(i.ProductId)).Sum(i => products[i.ProductId].Price * i.Quantity);
            var shipping = StoreRules.Shipping(subtotal);
            var total = subtotal + shipping;

            if (problems.Count > 0)
                throw Rejected("Some items cannot be fulfilled. No order was created and your cart is unchanged.", problems.Concat(priceChanges), total);
            // The shopper accepts a new total by sending it back. A boolean "accept" could approve a second change they never saw.
            if (priceChanges.Count > 0 && request.ExpectedTotal != total)
                throw Rejected("Prices changed since you added these items. Review and accept the new total.", priceChanges, total);
            if (request.ExpectedTotal is { } expected && expected != total)
                throw Rejected("The order total changed. Review and accept the new total.", [], total);

            // 3. Build the immutable order snapshot and the conditional stock changes.
            var now = clock.GetUtcNow();
            var order = new Order
            {
                Id = request.OrderId, ClientOrderId = request.OrderId, StoreId = store.StoreId, UserId = userId,
                CreatedAtUtc = now, UpdatedAtUtc = now, Subtotal = subtotal, ShippingFee = shipping, Total = total,
                Items = cart.Items.Select(i =>
                {
                    var p = products[i.ProductId];
                    return new OrderLine { ProductId = p.Id, ProductName = p.Name, Franchise = p.Franchise, UnitPrice = p.Price, Quantity = i.Quantity };
                }).ToList()
            };
            var changes = cart.Items.Select(i =>
            {
                var p = products[i.ProductId];
                var updated = p.Clone();
                updated.StockQuantity = p.StockQuantity - i.Quantity; // >= 0: validated above, and guarded by the ETag
                updated.UpdatedAtUtc = now;
                updated.ETag = null;
                var audit = new AuditRecord
                {
                    StoreId = store.StoreId, EntityId = p.Id, Field = "stockQuantity", OldValue = p.StockQuantity.ToString(),
                    NewValue = updated.StockQuantity.ToString(), Reason = $"Order {request.OrderId}", ChangedBy = userId,
                    CreatedAtUtc = now, UpdatedAtUtc = now
                };
                return new StockChange(updated, p.ETag!, audit);
            }).ToList();
            var record = new CheckoutRecord
            {
                Id = CheckoutRecord.IdFor(userId, request.OrderId), StoreId = store.StoreId, UserId = userId,
                ClientOrderId = request.OrderId, Order = order, CartETag = cart.ETag, CreatedAtUtc = now, UpdatedAtUtc = now
            };

            // 4. Commit atomically. All-or-nothing: on any stale ETag no stock moves and the cart is untouched.
            try
            {
                await catalog.CommitCheckoutAsync(record, changes, ct);
            }
            catch (ConcurrencyException)
            {
                // A concurrent checkout or admin edit changed one of these products. Re-validate against fresh data:
                // this is how the loser of a race for the last unit is told it is out of stock.
                logger.LogInformation("Checkout {OrderId} lost an optimistic concurrency race on attempt {Attempt}", request.OrderId, attempt + 1);
                await Guard.Backoff(attempt, ct);
                continue;
            }
            catch (DuplicateException)
            {
                continue; // The same order id committed concurrently (double-click). Next iteration returns it.
            }

            StoreTelemetry.CheckoutsCommitted.Add(1);
            logger.LogInformation("Checkout {OrderId} committed: {LineCount} lines, total {Total}", request.OrderId, order.Items.Count, order.Total);
            return new Outcome<OrderView>((await CompleteAsync(record, ct)).ToView(), Replayed: false);
        }

        var contention = new BusinessConflictException(ErrorCodes.Contention, "These items are in high demand. Please retry; you will not be charged twice.");
        contention.Extensions["retryable"] = true;
        throw contention;
    }

    /// <summary>
    /// Idempotent follow-up after the stock batch committed: materialise the order in the user's partition,
    /// clear the cart if unchanged, then mark the record completed (with a TTL). Safe to run any number of times.
    /// </summary>
    public async Task<Order> CompleteAsync(CheckoutRecord record, CancellationToken ct)
    {
        var order = await orders.CreateOrderAsync(record.Order, ct);
        try
        {
            var cart = await carts.GetCartAsync(record.UserId, ct);
            if (cart is not null && cart.Items.Count > 0 && cart.ETag == record.CartETag)
            {
                cart.Items.Clear();
                cart.UpdatedAtUtc = clock.GetUtcNow();
                await carts.SaveCartAsync(cart, record.CartETag, null, ct);
            }
            if (record.Status != CheckoutStatus.Completed) await catalog.MarkCheckoutCompletedAsync(record, ct);
        }
        catch (Exception ex) when (ex is ConcurrencyException or DependencyUnavailableException)
        {
            // The order exists, so the shopper's result is final. Cart clean-up is best effort; the reconciler retries.
            logger.LogWarning(ex, "Post-commit clean-up for order {OrderId} deferred", record.ClientOrderId);
        }
        return order;
    }

    private static Outcome<OrderView> Replay(Order order)
    {
        StoreTelemetry.IdempotentReplays.Add(1, new KeyValuePair<string, object?>("operation", "checkout"));
        return new Outcome<OrderView>(order.ToView(), Replayed: true);
    }

    private static BusinessConflictException Rejected(string message, IEnumerable<CheckoutLineProblem> lines, decimal currentTotal)
    {
        StoreTelemetry.CheckoutsRejected.Add(1);
        var ex = new BusinessConflictException(ErrorCodes.CheckoutRejected, message);
        ex.Extensions["lines"] = lines.ToList();
        ex.Extensions["currentTotal"] = currentTotal;
        return ex;
    }
}

public sealed class OrderService(IOrderRepository orders)
{
    public async Task<OrderView> GetAsync(string userId, string orderId, CancellationToken ct)
    {
        Guard.ClientId(orderId, "orderId");
        var order = await orders.GetOrderAsync(userId, orderId, ct);
        return order?.ToView() ?? throw new ResourceNotFoundException($"Order '{orderId}' was not found.");
    }

    public async Task<PageView<OrderView>> ListAsync(string userId, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int? pageSize, string? continuationToken, CancellationToken ct)
    {
        if (fromUtc > toUtc) throw RequestValidationException.For("fromUtc", "fromUtc must be earlier than toUtc.");
        Guard.ContinuationToken(continuationToken);
        var size = StoreRules.ClampPageSize(pageSize);
        var page = await orders.QueryOrdersAsync(userId, fromUtc, toUtc, size, continuationToken, ct);
        return new PageView<OrderView>(page.Items.Select(o => o.ToView()).ToList(), page.ContinuationToken, size, null);
    }
}

/// <summary>Finishes checkouts whose process died between the stock batch and the order write (transactional outbox relay).</summary>
public sealed class CheckoutReconciler(ICatalogRepository catalog, CheckoutService checkout, TimeProvider clock, ILogger<CheckoutReconciler> logger)
{
    public async Task<int> RunOnceAsync(TimeSpan minAge, CancellationToken ct)
    {
        var pending = await catalog.GetPendingCheckoutsAsync(clock.GetUtcNow() - minAge, 50, ct);
        foreach (var record in pending)
        {
            await checkout.CompleteAsync(record, ct);
            logger.LogWarning("Reconciler completed checkout {OrderId}", record.ClientOrderId);
        }
        return pending.Count;
    }
}
