using IPLStore.Application.Contracts;
using IPLStore.Application.Errors;
using IPLStore.Domain.Entities;
using Xunit;

namespace IPLStore.UnitTests;

public sealed class CatalogServiceTests
{
    private readonly TestStore _store = new();

    private static ProductQuery Query(string? search = null, string? type = null, string? franchise = null, int? size = null, string? token = null, bool inStock = false) =>
        new(search, type, franchise, inStock, size, token);

    [Fact]
    public async Task First_page_matches_walkthrough_with_total_and_next_token()
    {
        var page = await _store.CatalogService().ListAsync(Query(size: 2), default);
        Assert.Equal(["mi-jersey", "csk-cap"], page.Items.Select(p => p.Id));
        Assert.Equal(1999.00m, page.Items[0].Price);
        Assert.Equal(IPLStore.Infrastructure.SeedData.Products(TestStore.StoreId).Count, page.TotalCount);
        Assert.True(page.TotalCount > 2);
        Assert.NotNull(page.ContinuationToken);

        var next = await _store.CatalogService().ListAsync(Query(size: 2, token: page.ContinuationToken), default);
        Assert.Equal(["rcb-flag", "kkr-signed-photo"], next.Items.Select(p => p.Id));
        Assert.Null(next.TotalCount); // count only computed on page 1 (RU cost)
        Assert.NotNull(next.ContinuationToken);
    }

    [Fact]
    public async Task Filters_combine_and_name_search_is_case_insensitive_partial()
    {
        var caps = await _store.CatalogService().ListAsync(Query(type: "Cap", franchise: "chennai super kings"), default);
        var cap = Assert.Single(caps.Items);
        Assert.Equal("CSK Cap", cap.Name);
        Assert.Equal("InStock", cap.StockStatus);

        Assert.Single((await _store.CatalogService().ListAsync(Query(search: "sIGned"), default)).Items);
        Assert.Empty((await _store.CatalogService().ListAsync(Query(type: "cap", franchise: "Mumbai Indians"), default)).Items);
    }

    [Fact]
    public async Task Invalid_filters_are_validation_errors()
    {
        var ex = await Assert.ThrowsAsync<RequestValidationException>(() => _store.CatalogService().ListAsync(Query(type: "mug"), default));
        Assert.Contains("type", ex.Errors.Keys);
        await Assert.ThrowsAsync<RequestValidationException>(() => _store.CatalogService().ListAsync(Query(token: "not-a-token"), default));
    }

    [Fact]
    public async Task Large_catalogue_pages_are_stable_complete_and_capped()
    {
        var store = new TestStore(seed: false);
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        // Many products share a timestamp, so the id tie-breaker is what keeps the order stable.
        for (var i = 0; i < 230; i++)
            store.AddProduct(new Product { Id = $"p-{i:000}", StoreId = TestStore.StoreId, Name = $"Item {i}", Franchise = "MI", Price = 100m, StockQuantity = 1, CreatedAtUtc = t0.AddMinutes(i / 10) });

        var seen = new List<string>();
        string? token = null;
        do
        {
            var page = await store.CatalogService().ListAsync(Query(size: 500, token: token), default);
            Assert.True(page.Items.Count <= 50);
            Assert.Equal(50, page.PageSize);
            seen.AddRange(page.Items.Select(p => p.Id));
            token = page.ContinuationToken;
        } while (token is not null);

        Assert.Equal(230, seen.Count);
        Assert.Equal(230, seen.Distinct().Count());
        Assert.Equal(seen.OrderBy(id => id, StringComparer.Ordinal), seen);
    }

    [Fact]
    public async Task Stale_version_is_rejected_with_412_semantics_and_writes_no_audit()
    {
        var v1 = (await _store.CatalogService().GetAsync("csk-cap", default)).Version;
        await _store.CatalogService().UpdateAsync("csk-cap", new ProductUpdateRequest(549m, 100, "Season price"), v1, "admin", default);

        await Assert.ThrowsAsync<VersionMismatchException>(() =>
            _store.CatalogService().UpdateAsync("csk-cap", new ProductUpdateRequest(599m, 100, "Second edit"), v1, "admin2", default));

        Assert.Equal(549m, (await _store.CatalogService().GetAsync("csk-cap", default)).Price);
        var audit = Assert.Single((await _store.CatalogService().AuditAsync("csk-cap", null, null, default)).Items);
        Assert.Equal(("price", "499.00", "549.00", "Season price", "admin"), (audit.Field, audit.OldValue, audit.NewValue, audit.Reason, audit.ChangedBy));
    }

    [Fact]
    public async Task Concurrent_admin_edits_with_the_same_version_only_one_applies()
    {
        _store.Db.OperationDelay = TimeSpan.FromMilliseconds(2);
        var version = (await _store.CatalogService().GetAsync("csk-cap", default)).Version;
        var results = await Task.WhenAll(new[] { 549m, 599m, 649m }.Select(price => Task.Run(async () =>
        {
            try { await _store.CatalogService().UpdateAsync("csk-cap", new ProductUpdateRequest(price, 100, "Edit"), version, "admin", default); return true; }
            catch (VersionMismatchException) { return false; }
        })));

        Assert.Single(results, r => r);
        Assert.Single((await _store.CatalogService().AuditAsync("csk-cap", null, null, default)).Items);
    }

    [Fact]
    public async Task Missing_version_and_bad_values_are_rejected()
    {
        await Assert.ThrowsAsync<VersionRequiredException>(() => _store.CatalogService().UpdateAsync("csk-cap", new ProductUpdateRequest(549m, 1, "Reason"), null, "admin", default));
        var ex = await Assert.ThrowsAsync<RequestValidationException>(() =>
            _store.CatalogService().UpdateAsync("csk-cap", new ProductUpdateRequest(549.999m, -1, ""), "\"v\"", "admin", default));
        Assert.Equal(["price", "stockQuantity", "reason"], ex.Errors.Keys);
    }

    [Fact]
    public async Task Stock_and_price_change_both_audited_with_reason()
    {
        var v = (await _store.CatalogService().GetAsync("rcb-flag", default)).Version;
        await _store.CatalogService().UpdateAsync("rcb-flag", new ProductUpdateRequest(349m, 150, "Stock count correction"), v, "admin", default);
        var audit = (await _store.CatalogService().AuditAsync("rcb-flag", null, null, default)).Items;
        Assert.Equal(["price", "stockQuantity"], audit.Select(a => a.Field).Order());
        Assert.All(audit, a => Assert.Equal("Stock count correction", a.Reason));
    }
}

public sealed class OrderHistoryTests
{
    [Fact]
    public async Task History_is_newest_first_paged_and_filtered_by_date_range()
    {
        var store = new TestStore();
        await store.SetStock("rcb-flag", 200);
        for (var i = 0; i < 25; i++)
        {
            await store.Add("asha", "rcb-flag", 1);
            await store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest($"order-{i:0000}", null), default);
            store.Clock.Advance(TimeSpan.FromHours(1));
        }
        await store.Add("ravi", "rcb-flag", 1);
        await store.CheckoutService().CheckoutAsync("ravi", new CheckoutRequest("order-ravi-0001", null), default);

        var all = new List<OrderView>();
        string? token = null;
        do
        {
            var page = await store.OrderService().ListAsync("asha", null, null, 10, token, default);
            all.AddRange(page.Items);
            token = page.ContinuationToken;
        } while (token is not null);
        Assert.Equal(25, all.Count); // only Asha's orders
        Assert.Equal(all.OrderByDescending(o => o.CreatedAtUtc), all);
        Assert.Equal("order-0024", all[0].OrderId);

        var start = new DateTimeOffset(2026, 4, 1, 6, 30, 0, TimeSpan.Zero);
        var ranged = await store.OrderService().ListAsync("asha", start.AddHours(5), start.AddHours(9), 50, null, default);
        Assert.Equal(["order-0009", "order-0008", "order-0007", "order-0006", "order-0005"], ranged.Items.Select(o => o.OrderId));
    }

    [Fact]
    public async Task Reversed_date_range_and_other_users_orders_are_rejected()
    {
        var store = new TestStore();
        var now = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<RequestValidationException>(() => store.OrderService().ListAsync("asha", now, now.AddDays(-1), 10, null, default));

        await store.Add("asha", "rcb-flag", 1);
        await store.CheckoutService().CheckoutAsync("asha", new CheckoutRequest("order-asha-0001", null), default);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => store.OrderService().GetAsync("ravi", "order-asha-0001", default));
    }
}
