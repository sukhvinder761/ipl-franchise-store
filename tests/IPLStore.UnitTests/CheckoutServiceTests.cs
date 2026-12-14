using IPLStore.Application.Abstractions;
using IPLStore.Application.Contracts;
using IPLStore.Application.Errors;
using IPLStore.Domain.Entities;
using Xunit;

namespace IPLStore.UnitTests;

public sealed class CheckoutServiceTests
{
    private readonly TestStore _store = new();

    private async Task FillAshaCart()
    {
        await _store.Add("asha", "mi-jersey", 2);
        await _store.Add("asha", "csk-cap", 3);
        await _store.Add("asha", "kkr-signed-photo", 1);
    }

    private static string NewOrderId() => Guid.NewGuid().ToString("N");

    [Fact]
    public async Task Checkout_creates_order_with_snapshots_deducts_stock_and_clears_cart()
    {
        await FillAshaCart();
        var result = await _store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest("order-asha-0001", null), default);

        Assert.False(result.Replayed);
        Assert.Equal(10494.00m, result.Value.Total);
        Assert.Equal(499m, result.Value.Lines.Single(l => l.ProductId == "csk-cap").UnitPrice);
        Assert.Equal("CSK Cap", result.Value.Lines.Single(l => l.ProductId == "csk-cap").ProductName);
        Assert.Equal(48, await _store.Stock("mi-jersey"));
        Assert.Equal(97, await _store.Stock("csk-cap"));
        Assert.Equal(1, await _store.Stock("kkr-signed-photo"));
        Assert.Empty((await _store.CartService().GetAsync("asha", default)).Lines);
    }

    [Fact]
    public async Task Retried_checkout_returns_the_same_order_and_never_deducts_twice()
    {
        await FillAshaCart();
        var service = _store.CheckoutService();
        var first = await service.CheckoutAsync("asha", new CheckoutRequest("order-asha-0001", null), default);
        await _store.Add("asha", "rcb-flag", 1); // new cart contents must not leak into the retried order
        var retry = await service.CheckoutAsync("asha", new CheckoutRequest("order-asha-0001", null), default);

        Assert.True(retry.Replayed);
        Assert.Equal(first.Value.OrderId, retry.Value.OrderId);
        Assert.Equal(first.Value.Total, retry.Value.Total);
        Assert.Equal(first.Value.CreatedAtUtc, retry.Value.CreatedAtUtc);
        Assert.Equal(3, retry.Value.Lines.Count);
        Assert.Equal(48, await _store.Stock("mi-jersey"));
        Assert.Equal(200, await _store.Stock("rcb-flag"));
        Assert.Single((await _store.OrderService().ListAsync("asha", null, null, 50, null, default)).Items);
    }

    [Fact]
    public async Task Concurrent_double_submit_of_one_order_id_creates_one_order()
    {
        await FillAshaCart();
        _store.Db.OperationDelay = TimeSpan.FromMilliseconds(2);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => _store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest("order-asha-0001", null), default))));

        Assert.Single(results, r => !r.Replayed);
        Assert.All(results, r => Assert.Equal("order-asha-0001", r.Value.OrderId));
        Assert.Equal(48, await _store.Stock("mi-jersey"));
        Assert.Equal(1, await _store.Stock("kkr-signed-photo"));
    }

    [Fact]
    public async Task Two_shoppers_racing_for_the_last_signed_photo_only_one_wins()
    {
        await _store.SetStock("kkr-signed-photo", 1);
        await FillAshaCart();
        await _store.Add("ravi", "kkr-signed-photo", 1);
        _store.Db.OperationDelay = TimeSpan.FromMilliseconds(2);

        async Task<object> Attempt(string user) {
            try { return await _store.CheckoutService().CheckoutAsync(user, new CheckoutRequest(NewOrderId(), null), default); }
            catch (BusinessConflictException ex) { return ex; }
        }
        var outcomes = await Task.WhenAll(Task.Run(() => Attempt("asha")), Task.Run(() => Attempt("ravi")));

        Assert.Single(outcomes.OfType<Outcome<OrderView>>());
        var loser = Assert.IsType<BusinessConflictException>(Assert.Single(outcomes.OfType<BusinessConflictException>()));
        Assert.Equal(ErrorCodes.CheckoutRejected, loser.Code);
        var line = Assert.Single((IEnumerable<CheckoutLineProblem>)loser.Extensions["lines"]!);
        Assert.Equal(LineIssues.OutOfStock, line.Reason);
        Assert.Equal(0, await _store.Stock("kkr-signed-photo"));
    }

    [Fact]
    public async Task Many_concurrent_buyers_never_oversell()
    {
        await _store.SetStock("kkr-signed-photo", 5);
        var users = Enumerable.Range(0, 25).Select(i => $"fan-{i}").ToList();
        foreach (var u in users) await _store.Add(u, "kkr-signed-photo", 1);
        _store.Db.OperationDelay = TimeSpan.FromMilliseconds(1);

        var outcomes = await Task.WhenAll(users.Select(u => Task.Run(async () =>
        {
            try { await _store.CheckoutService().CheckoutAsync(u, new CheckoutRequest(NewOrderId(), null), default); return "ok"; }
            catch (BusinessConflictException ex) { return ex.Code; }
        })));

        Assert.Equal(5, outcomes.Count(o => o == "ok"));
        Assert.All(outcomes.Where(o => o != "ok"), o => Assert.Contains(o, new[] { ErrorCodes.CheckoutRejected, ErrorCodes.Contention }));
        Assert.Equal(0, await _store.Stock("kkr-signed-photo"));
        var audits = await _store.Catalog.GetAuditAsync("kkr-signed-photo", 50, null, default);
        Assert.Equal(5, audits.Items.Count); // one stock audit per successful order, none for rejected ones
    }

    [Fact]
    public async Task Partial_failure_rejects_the_whole_order_and_changes_nothing()
    {
        await _store.Add("asha", "mi-jersey", 2);
        await _store.Add("asha", "kkr-signed-photo", 2);
        await _store.SetStock("kkr-signed-photo", 1); // drops after it was added

        var ex = await Assert.ThrowsAsync<BusinessConflictException>(() =>
            _store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest(NewOrderId(), null), default));

        var failing = Assert.Single((IEnumerable<CheckoutLineProblem>)ex.Extensions["lines"]!);
        Assert.Equal("kkr-signed-photo", failing.ProductId);
        Assert.Equal(LineIssues.InsufficientStock, failing.Reason);
        Assert.Equal(1, failing.Available);
        Assert.Equal(50, await _store.Stock("mi-jersey"));     // no partial deduction
        Assert.Equal(2, (await _store.CartService().GetAsync("asha", default)).Lines.Count); // cart kept
        Assert.Empty((await _store.OrderService().ListAsync("asha", null, null, 50, null, default)).Items);
        Assert.Empty((await _store.Catalog.GetAuditAsync("mi-jersey", 50, null, default)).Items);
    }

    [Fact]
    public async Task Every_failing_line_is_reported()
    {
        await _store.Add("asha", "mi-jersey", 2);
        await _store.Add("asha", "kkr-signed-photo", 2);
        await _store.SetStock("mi-jersey", 0);
        await _store.SetStock("kkr-signed-photo", 1);
        var ex = await Assert.ThrowsAsync<BusinessConflictException>(() =>
            _store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest(NewOrderId(), null), default));
        Assert.Equal(2, ((IEnumerable<CheckoutLineProblem>)ex.Extensions["lines"]!).Count());
    }

    [Fact]
    public async Task Price_change_requires_accepting_the_new_total()
    {
        await _store.Add("asha", "csk-cap", 3);
        await _store.SetStock("csk-cap", 100, price: 549m);
        var service = _store.CheckoutService();

        var unaccepted = await Assert.ThrowsAsync<BusinessConflictException>(() => service.CheckoutAsync("asha", new CheckoutRequest(NewOrderId(), null), default));
        Assert.Equal(1647m, unaccepted.Extensions["currentTotal"]);
        await Assert.ThrowsAsync<BusinessConflictException>(() => service.CheckoutAsync("asha", new CheckoutRequest(NewOrderId(), 1497m), default));

        var accepted = await service.CheckoutAsync("asha", new CheckoutRequest(NewOrderId(), 1647m), default);
        Assert.Equal(549m, accepted.Value.Lines[0].UnitPrice);
        Assert.Equal(97, await _store.Stock("csk-cap"));
    }

    [Fact]
    public async Task Later_price_changes_never_alter_past_orders()
    {
        await FillAshaCart();
        await _store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest("order-asha-0001", null), default);
        await _store.SetStock("csk-cap", 97, price: 549m);

        var order = await _store.OrderService().GetAsync("asha", "order-asha-0001", default);
        Assert.Equal(499m, order.Lines.Single(l => l.ProductId == "csk-cap").UnitPrice);
        Assert.Equal(10494.00m, order.Total);
    }

    [Fact]
    public async Task Empty_cart_cannot_check_out()
    {
        var ex = await Assert.ThrowsAsync<BusinessConflictException>(() => _store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest(NewOrderId(), null), default));
        Assert.Equal(ErrorCodes.CartEmpty, ex.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("has spaces in it")]
    [InlineData("../../etc/passwd")]
    public async Task Order_id_is_validated(string orderId)
    {
        await Assert.ThrowsAsync<RequestValidationException>(() => _store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest(orderId, null), default));
    }

    [Fact]
    public async Task Crash_after_stock_commit_is_recovered_by_retry_or_reconciler()
    {
        await FillAshaCart();
        var realOrders = _store.Orders;
        _store.Orders = new FailingOrderRepository(realOrders);

        await Assert.ThrowsAsync<DependencyUnavailableException>(() =>
            _store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest("order-asha-0001", null), default));
        Assert.Equal(48, await _store.Stock("mi-jersey"));                       // stock committed...
        Assert.Null(await realOrders.GetOrderAsync("asha", "order-asha-0001", default)); // ...order not yet written

        _store.Orders = realOrders;
        _store.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await _store.Reconciler().RunOnceAsync(TimeSpan.FromMinutes(1), default));

        var order = await realOrders.GetOrderAsync("asha", "order-asha-0001", default);
        Assert.NotNull(order);
        Assert.Equal(10494.00m, order.Total);
        Assert.Empty((await _store.CartService().GetAsync("asha", default)).Lines);
        Assert.Equal(48, await _store.Stock("mi-jersey")); // never deducted twice
        Assert.Equal(0, await _store.Reconciler().RunOnceAsync(TimeSpan.FromMinutes(1), default));
    }

    private sealed class FailingOrderRepository(IOrderRepository inner) : IOrderRepository
    {
        public Task<Order?> GetOrderAsync(string userId, string orderId, CancellationToken ct) => inner.GetOrderAsync(userId, orderId, ct);
        public Task<Order> CreateOrderAsync(Order order, CancellationToken ct) => throw new DependencyUnavailableException("orders container down");
        public Task<Page<Order>> QueryOrdersAsync(string u, DateTimeOffset? f, DateTimeOffset? t, int s, string? c, CancellationToken ct) => inner.QueryOrdersAsync(u, f, t, s, c, ct);
    }
}
