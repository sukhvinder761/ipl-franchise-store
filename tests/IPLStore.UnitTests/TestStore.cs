using IPLStore.Application.Abstractions;
using IPLStore.Application.Services;
using IPLStore.Domain.Entities;
using IPLStore.Infrastructure;
using IPLStore.Infrastructure.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace IPLStore.UnitTests;

/// <summary>Wires the real application services to the in-memory store (which enforces ETags and atomic batches).</summary>
public sealed class TestStore
{
    public const string StoreId = "ipl-main";
    public InMemoryDatabase Db { get; } = new();
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 4, 1, 6, 30, 0, TimeSpan.Zero));
    public StoreContext Store { get; } = new(StoreId);
    public ICatalogRepository Catalog { get; }
    public ICartRepository Carts { get; }
    public IOrderRepository Orders { get; set; }

    public TestStore(bool seed = true)
    {
        Catalog = new InMemoryCatalogRepository(Db, Store);
        Carts = new InMemoryCartRepository(Db);
        Orders = new InMemoryOrderRepository(Db);
        if (seed)
            foreach (var p in SeedData.Products(StoreId)) AddProduct(p);
    }

    public void AddProduct(Product p) => Db.ExecuteAsync("catalog", StoreId, InMemoryDatabase.Create(p)).GetAwaiter().GetResult();

    public CatalogService CatalogService() => new(Catalog, Clock, NullLogger<CatalogService>.Instance);
    public CartService CartService() => new(Carts, Catalog, Store, Clock, NullLogger<CartService>.Instance);
    public CheckoutService CheckoutService() => new(Catalog, Carts, Orders, Store, Clock, NullLogger<CheckoutService>.Instance);
    public OrderService OrderService() => new(Orders);
    public CheckoutReconciler Reconciler() => new(Catalog, CheckoutService(), Clock, NullLogger<CheckoutReconciler>.Instance);

    public async Task<int> Stock(string productId) => (await Catalog.GetProductAsync(productId, default))!.StockQuantity;

    public async Task SetStock(string productId, int stock, decimal? price = null)
    {
        var p = (await Catalog.GetProductAsync(productId, default))!;
        var etag = p.ETag!;
        p.StockQuantity = stock;
        if (price is { } pr) p.Price = pr;
        await Catalog.UpdateProductAsync(p, etag, [], default);
    }

    public Task Add(string user, string productId, int qty) => CartService().SetQuantityAsync(user, productId, qty, NewKey(), default);

    public static string NewKey() => Guid.NewGuid().ToString("N");
}
