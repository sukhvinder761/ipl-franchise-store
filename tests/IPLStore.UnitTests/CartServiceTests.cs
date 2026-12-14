using IPLStore.Application.Contracts;
using IPLStore.Application.Errors;
using IPLStore.Domain.Entities;
using Xunit;

namespace IPLStore.UnitTests;

public sealed class CartServiceTests
{
    private readonly TestStore _store = new();

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task Quantity_boundaries_1_and_10_are_accepted(int qty)
    {
        var view = (await _store.CartService().SetQuantityAsync("asha", "mi-jersey", qty, TestStore.NewKey(), default)).Value;
        Assert.Equal(qty, Assert.Single(view.Lines).Quantity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(-1)]
    public async Task Quantity_outside_1_to_10_is_a_validation_error(int qty)
    {
        var ex = await Assert.ThrowsAsync<RequestValidationException>(() => _store.CartService().SetQuantityAsync("asha", "mi-jersey", qty, TestStore.NewKey(), default));
        Assert.Contains("quantity", ex.Errors.Keys);
    }

    [Fact]
    public async Task Stock_of_exactly_1_allows_1_and_rejects_2()
    {
        await _store.SetStock("kkr-signed-photo", 1);
        var ok = await _store.CartService().SetQuantityAsync("asha", "kkr-signed-photo", 1, TestStore.NewKey(), default);
        Assert.Equal(1, ok.Value.Lines[0].Quantity);

        var ex = await Assert.ThrowsAsync<BusinessConflictException>(() => _store.CartService().SetQuantityAsync("asha", "kkr-signed-photo", 2, TestStore.NewKey(), default));
        Assert.Equal(ErrorCodes.InsufficientStock, ex.Code);
        Assert.Equal(1, ex.Extensions["available"]);
    }

    [Fact]
    public async Task Missing_or_malformed_idempotency_key_is_rejected()
    {
        await Assert.ThrowsAsync<RequestValidationException>(() => _store.CartService().SetQuantityAsync("asha", "mi-jersey", 1, null, default));
        await Assert.ThrowsAsync<RequestValidationException>(() => _store.CartService().SetQuantityAsync("asha", "mi-jersey", 1, "bad key!", default));
    }

    [Fact]
    public async Task Repeated_request_id_is_applied_once_and_returns_the_original_result()
    {
        var service = _store.CartService();
        var key = TestStore.NewKey();
        var first = await service.SetQuantityAsync("asha", "kkr-signed-photo", 1, key, default);
        // Something else changes the cart in between; the replay must still return the original result.
        await _store.Add("asha", "csk-cap", 3);
        var second = await service.SetQuantityAsync("asha", "kkr-signed-photo", 1, key, default);

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(first.Value.Lines.Select(l => (l.ProductId, l.Quantity)), second.Value.Lines.Select(l => (l.ProductId, l.Quantity)));
    }

    [Fact]
    public async Task Remove_with_a_repeated_request_id_does_not_remove_a_line_added_later()
    {
        var service = _store.CartService();
        await _store.Add("asha", "csk-cap", 2);
        var key = TestStore.NewKey();
        await service.RemoveAsync("asha", "csk-cap", key, default);
        await _store.Add("asha", "csk-cap", 1);           // shopper adds it back
        var retry = await service.RemoveAsync("asha", "csk-cap", key, default); // late retry of the old delete

        Assert.True(retry.Replayed);
        Assert.Equal(1, Assert.Single((await service.GetAsync("asha", default)).Lines).Quantity);
    }

    [Fact]
    public async Task Reusing_a_request_id_with_a_different_payload_is_a_conflict()
    {
        var key = TestStore.NewKey();
        await _store.CartService().SetQuantityAsync("asha", "mi-jersey", 1, key, default);
        var ex = await Assert.ThrowsAsync<BusinessConflictException>(() => _store.CartService().SetQuantityAsync("asha", "mi-jersey", 2, key, default));
        Assert.Equal(ErrorCodes.IdempotencyKeyReused, ex.Code);
    }

    [Fact]
    public async Task Concurrent_duplicates_of_one_request_apply_exactly_once()
    {
        _store.Db.OperationDelay = TimeSpan.FromMilliseconds(2);
        var key = TestStore.NewKey();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            Task.Run(() => _store.CartService().SetQuantityAsync("asha", "kkr-signed-photo", 1, key, default))));

        Assert.Single(results, r => !r.Replayed);
        Assert.All(results, r => Assert.Equal(1, Assert.Single(r.Value.Lines).Quantity));
    }

    [Fact]
    public async Task Concurrent_changes_from_two_tabs_are_both_kept()
    {
        _store.Db.OperationDelay = TimeSpan.FromMilliseconds(2);
        await Task.WhenAll(
            Task.Run(() => _store.Add("asha", "mi-jersey", 2)),
            Task.Run(() => _store.Add("asha", "csk-cap", 3)),
            Task.Run(() => _store.Add("asha", "rcb-flag", 1)));
        var cart = await _store.CartService().GetAsync("asha", default);
        Assert.Equal(3, cart.Lines.Count); // optimistic concurrency: no lost update
    }

    [Fact]
    public async Task Walkthrough_cart_totals()
    {
        await _store.Add("asha", "mi-jersey", 2);
        var afterCaps = (await _store.CartService().SetQuantityAsync("asha", "csk-cap", 3, TestStore.NewKey(), default)).Value;
        Assert.Equal(1497.00m, afterCaps.Lines.Single(l => l.ProductId == "csk-cap").LineTotal);
        Assert.Equal(5495.00m, afterCaps.Total);
        var afterPhoto = (await _store.CartService().SetQuantityAsync("asha", "kkr-signed-photo", 1, TestStore.NewKey(), default)).Value;
        Assert.Equal(10494.00m, afterPhoto.Total);
        Assert.Equal(0m, afterPhoto.Shipping);
    }

    [Fact]
    public async Task Price_and_stock_changes_after_adding_are_flagged()
    {
        await _store.Add("asha", "csk-cap", 3);
        await _store.SetStock("csk-cap", 2, price: 549m);
        var line = Assert.Single((await _store.CartService().GetAsync("asha", default)).Lines);

        Assert.True(line.PriceChanged);
        Assert.Equal(499m, line.AddedPrice);
        Assert.Equal(549m, line.CurrentPrice);
        Assert.Equal(LineIssues.InsufficientStock, line.Issue);
        var cart = await _store.CartService().GetAsync("asha", default);
        Assert.True(cart.RequiresPriceAcceptance);
        Assert.False(cart.CanCheckout);
    }

    [Fact]
    public async Task Changing_quantity_does_not_silently_accept_a_new_price()
    {
        await _store.Add("asha", "csk-cap", 3);
        await _store.SetStock("csk-cap", 100, price: 549m);
        var line = (await _store.CartService().SetQuantityAsync("asha", "csk-cap", 4, TestStore.NewKey(), default)).Value.Lines.Single();
        Assert.Equal(499m, line.AddedPrice);
        Assert.True(line.PriceChanged);
    }

    [Fact]
    public async Task Unknown_product_is_not_found()
    {
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _store.Add("asha", "does-not-exist", 1));
    }

    [Fact]
    public async Task Cart_line_limit_keeps_checkout_within_one_batch()
    {
        var store = new TestStore(seed: false);
        for (var i = 0; i < 41; i++)
            store.AddProduct(new Product { Id = $"p{i:00}", StoreId = TestStore.StoreId, Name = $"P{i}", Price = 10m, StockQuantity = 5, Franchise = "MI" });
        for (var i = 0; i < 40; i++) await store.Add("asha", $"p{i:00}", 1);
        var ex = await Assert.ThrowsAsync<BusinessConflictException>(() => store.Add("asha", "p40", 1));
        Assert.Equal(ErrorCodes.CartLineLimit, ex.Code);
    }
}
