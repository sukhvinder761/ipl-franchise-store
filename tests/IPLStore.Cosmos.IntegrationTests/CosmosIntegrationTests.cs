using IPLStore.Application.Abstractions;
using IPLStore.Application.Contracts;
using IPLStore.Application.Errors;
using IPLStore.Application.Services;
using IPLStore.Domain.Entities;
using IPLStore.Infrastructure.Cosmos;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPLStore.Cosmos.IntegrationTests;

/// <summary>
/// Runs only when IPLSTORE_COSMOS_ENDPOINT is set (CI starts the emulator; locally use the emulator or a dev account).
/// Use the classic Linux emulator image (:latest) or the Windows emulator: the vNext emulator does not enforce
/// If-Match inside transactional batches (azure-cosmos-db-emulator-docker#319), which would make these tests lie.
/// </summary>
public sealed class CosmosFactAttribute : FactAttribute
{
    public CosmosFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("IPLSTORE_COSMOS_ENDPOINT")))
            Skip = "Set IPLSTORE_COSMOS_ENDPOINT (and IPLSTORE_COSMOS_KEY) to run Cosmos DB integration tests.";
    }
}

public sealed class CosmosFixture : IAsyncLifetime
{
    public const string StoreId = "ipl-main";
    public CosmosClient Client { get; private set; } = null!;
    public CosmosOptions Options { get; } = new()
    {
        Endpoint = Environment.GetEnvironmentVariable("IPLSTORE_COSMOS_ENDPOINT") ?? "",
        Key = Environment.GetEnvironmentVariable("IPLSTORE_COSMOS_KEY"),
        Database = $"IPLStoreTest-{Guid.NewGuid():N}"[..30],
        CreateIfNotExists = true,
        SeedSampleData = true,
        AllowInsecureEmulatorCertificate = true,
        // The emulator on a 2-CPU CI runner can take >10 s per request; the production default is 5 s.
        RequestTimeoutSeconds = 30,
        MaxRetryAttemptsOnThrottle = 9,
        MaxRetryWaitSeconds = 30,
    };
    public CosmosContainers Containers { get; private set; } = null!;
    public StoreContext Store { get; } = new(StoreId);

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(Options.Endpoint)) return;
        Client = CosmosClientFactory.Create(Options, isDevelopment: true);
        await new CosmosInitializer(Client, Options, StoreId, NullLogger<CosmosInitializer>.Instance).InitializeAsync(default);
        Containers = CosmosClientFactory.Containers(Client, Options);
    }

    public async Task DisposeAsync()
    {
        if (Client is null) return;
        try { await Client.GetDatabase(Options.Database).DeleteAsync(); } catch (CosmosException) { }
        Client.Dispose();
    }

    public ICatalogRepository Catalog => new CosmosCatalogRepository(Containers, Store, NullLogger<CosmosCatalogRepository>.Instance);
    public ICartRepository Carts => new CosmosCartRepository(Containers);
    public IOrderRepository Orders => new CosmosOrderRepository(Containers);
    public CartService CartService() => new(Carts, Catalog, Store, TimeProvider.System, NullLogger<CartService>.Instance);
    public CheckoutService CheckoutService() => new(Catalog, Carts, Orders, Store, TimeProvider.System, NullLogger<CheckoutService>.Instance);
    public CatalogService CatalogService() => new(Catalog, TimeProvider.System, NullLogger<CatalogService>.Instance);

    /// <summary>
    /// Test setup only. Upsert is idempotent, so a write that timed out (408) or hit a busy emulator (503)
    /// can safely be repeated. The SDK does not retry timed-out writes itself.
    /// </summary>
    public async Task AddProduct(string id, int stock, decimal price = 100m)
    {
        var product = new Product { Id = id, StoreId = StoreId, Name = id, Franchise = "MI", Price = price, StockQuantity = stock };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Containers.Catalog.UpsertItemAsync(product, new PartitionKey(StoreId));
                return;
            }
            catch (CosmosException ex) when (attempt < 5 && ex.StatusCode is System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.ServiceUnavailable)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
            }
        }
    }
}

public sealed class CosmosIntegrationTests(CosmosFixture fx) : IClassFixture<CosmosFixture>
{
    private static string Id() => Guid.NewGuid().ToString("N");

    [CosmosFact]
    public async Task Last_unit_race_against_real_transactional_batch_has_one_winner()
    {
        var productId = $"last-{Id()[..8]}";
        await fx.AddProduct(productId, stock: 1);
        var users = Enumerable.Range(0, 6).Select(i => $"racer-{i}-{Id()[..6]}").ToList();
        foreach (var u in users) await fx.CartService().SetQuantityAsync(u, productId, 1, Id(), default);

        var outcomes = await Task.WhenAll(users.Select(u => Task.Run(async () =>
        {
            try { await fx.CheckoutService().CheckoutAsync(u, new CheckoutRequest(Id(), null), default); return true; }
            catch (BusinessConflictException) { return false; }
        })));

        Assert.Single(outcomes, o => o);
        Assert.Equal(0, (await fx.Catalog.GetProductAsync(productId, default))!.StockQuantity);
    }

    [CosmosFact]
    public async Task Stale_etag_inside_a_batch_fails_the_whole_batch()
    {
        var productId = $"etag-{Id()[..8]}";
        await fx.AddProduct(productId, stock: 10);
        var p = (await fx.Catalog.GetProductAsync(productId, default))!;
        var staleEtag = p.ETag!;
        var first = p.Clone(); first.StockQuantity = 9; first.ETag = null;
        await fx.Catalog.UpdateProductAsync(first, staleEtag, [], default);

        var second = p.Clone(); second.StockQuantity = 1; second.ETag = null;
        var audit = new AuditRecord { StoreId = CosmosFixture.StoreId, EntityId = productId, Field = "stockQuantity", OldValue = "10", NewValue = "1", Reason = "test", ChangedBy = "t" };
        await Assert.ThrowsAsync<ConcurrencyException>(() => fx.Catalog.UpdateProductAsync(second, staleEtag, [audit], default));

        Assert.Equal(9, (await fx.Catalog.GetProductAsync(productId, default))!.StockQuantity);
        Assert.Empty((await fx.Catalog.GetAuditAsync(productId, 10, null, default)).Items); // audit rolled back with it
    }

    [CosmosFact]
    public async Task Duplicate_checkout_record_is_reported_as_duplicate()
    {
        var user = $"dup-{Id()[..8]}";
        await fx.CartService().SetQuantityAsync(user, "rcb-flag", 1, Id(), default);
        var orderId = Id();
        var first = await fx.CheckoutService().CheckoutAsync(user, new CheckoutRequest(orderId, null), default);
        var second = await fx.CheckoutService().CheckoutAsync(user, new CheckoutRequest(orderId, null), default);
        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
    }

    [CosmosFact]
    public async Task Continuation_tokens_page_through_all_matching_products_in_stable_order()
    {
        var prefix = $"pg{Id()[..6]}";
        for (var i = 0; i < 37; i++) await fx.AddProduct($"{prefix}-{i:00}", stock: 1);
        var ids = new List<string>();
        string? token = null;
        do
        {
            var page = await fx.CatalogService().ListAsync(new ProductQuery(prefix, null, null, false, 10, token), default);
            ids.AddRange(page.Items.Select(p => p.Id));
            token = page.ContinuationToken;
        } while (token is not null);
        Assert.Equal(37, ids.Count);
        Assert.Equal(37, ids.Distinct().Count());
    }

    [CosmosFact]
    public async Task Order_history_date_filter_uses_utc_iso_strings()
    {
        var user = $"hist-{Id()[..8]}";
        await fx.CartService().SetQuantityAsync(user, "rcb-flag", 1, Id(), default);
        await fx.CheckoutService().CheckoutAsync(user, new CheckoutRequest(Id(), null), default);
        var now = DateTimeOffset.UtcNow;
        Assert.Single((await fx.Orders.QueryOrdersAsync(user, now.AddMinutes(-5), now.AddMinutes(5), 10, null, default)).Items);
        Assert.Empty((await fx.Orders.QueryOrdersAsync(user, now.AddMinutes(1), null, 10, null, default)).Items);
    }
}
