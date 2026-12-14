using System.Text;
using IPLStore.Application.Abstractions;
using IPLStore.Domain.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace IPLStore.Infrastructure.InMemory;

/// <summary>
/// Test/demo double that reproduces the Cosmos semantics the design relies on: per-document ETags, conditional
/// replace (412), create conflicts (409) and all-or-nothing batches within one partition. Documents are stored as
/// JSON so callers never share mutable references. Not for production (refused at startup).
/// </summary>
public sealed class InMemoryDatabase
{
    private static readonly JsonSerializerSettings Json = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, (string Json, string ETag)> _docs = new();

    /// <summary>Optional artificial latency per operation. Tests use it to widen race windows.</summary>
    public TimeSpan OperationDelay { get; set; }

    public sealed record Op(string Kind, StoreDocument Doc, string? IfMatch = null);
    public static Op Create(StoreDocument doc) => new("create", doc);
    public static Op Replace(StoreDocument doc, string ifMatch) => new("replace", doc, ifMatch);
    public static Op Upsert(StoreDocument doc) => new("upsert", doc);

    public async Task<T?> ReadAsync<T>(string container, string pk, string id) where T : StoreDocument
    {
        await Pause();
        lock (_gate) return _docs.TryGetValue(Key(container, pk, id), out var e) ? Materialize<T>(e) : null;
    }

    public async Task<List<T>> ScanAsync<T>(string container, string pk, string type) where T : StoreDocument
    {
        await Pause();
        var prefix = $"{container}|{pk}|";
        lock (_gate)
            return _docs.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(kv => Materialize<T>(kv.Value)).Where(d => d.Type == type).ToList();
    }

    /// <summary>Validates every operation first, then applies all of them: a failed batch changes nothing.</summary>
    public async Task<List<string>> ExecuteAsync(string container, string pk, params Op[] ops)
    {
        await Pause();
        lock (_gate)
        {
            foreach (var op in ops)
            {
                var exists = _docs.TryGetValue(Key(container, pk, op.Doc.Id), out var current);
                if (op.Kind == "create" && exists) throw new DuplicateException($"'{op.Doc.Id}' already exists.");
                if (op.Kind == "replace" && (!exists || current.ETag != op.IfMatch)) throw new ConcurrencyException($"'{op.Doc.Id}' was modified.");
            }
            var etags = new List<string>();
            foreach (var op in ops)
            {
                var etag = $"\"{Guid.NewGuid():N}\"";
                var copy = JsonConvert.SerializeObject(op.Doc, Json);
                _docs[Key(container, pk, op.Doc.Id)] = (copy, etag);
                etags.Add(etag);
            }
            return etags;
        }
    }

    public void Clear() { lock (_gate) _docs.Clear(); }

    private static T Materialize<T>((string Json, string ETag) e) where T : StoreDocument
    {
        var doc = JsonConvert.DeserializeObject<T>(e.Json, Json)!;
        doc.ETag = e.ETag;
        return doc;
    }

    private Task Pause() => OperationDelay > TimeSpan.Zero ? Task.Delay(OperationDelay) : Task.Yield().AsTask();
    private static string Key(string container, string pk, string id) => $"{container}|{pk}|{id}";
}

internal static class YieldExtensions
{
    public static async Task AsTask(this System.Runtime.CompilerServices.YieldAwaitable awaitable) => await awaitable;
}

/// <summary>Offset tokens are fine for an in-memory double; the Cosmos implementation uses native continuation tokens.</summary>
internal static class OffsetToken
{
    public static int Decode(string? token)
    {
        if (token is null) return 0;
        try { return int.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(token))); }
        catch (FormatException) { throw Application.Errors.RequestValidationException.For("continuationToken", "continuationToken is invalid."); }
    }

    public static Page<T> Slice<T>(IReadOnlyList<T> ordered, int pageSize, string? token, int? total = null)
    {
        var offset = Decode(token);
        var items = ordered.Skip(offset).Take(pageSize).ToList();
        var next = offset + items.Count < ordered.Count ? Convert.ToBase64String(Encoding.UTF8.GetBytes((offset + items.Count).ToString())) : null;
        return new Page<T>(items, next, total);
    }
}

public sealed class InMemoryCatalogRepository(InMemoryDatabase db, StoreContext store) : ICatalogRepository
{
    private const string C = "catalog";
    private string Pk => store.StoreId;

    public async Task<Page<Product>> QueryProductsAsync(ProductFilter f, int pageSize, string? token, bool includeTotal, CancellationToken ct)
    {
        var all = (await db.ScanAsync<Product>(C, Pk, "product"))
            .Where(p => p.IsActive)
            .Where(p => f.Search is null || p.Name.Contains(f.Search, StringComparison.OrdinalIgnoreCase))
            .Where(p => f.ProductType is null || p.ProductType == f.ProductType)
            .Where(p => f.Franchise is null || string.Equals(p.Franchise, f.Franchise, StringComparison.OrdinalIgnoreCase))
            .Where(p => !f.InStockOnly || p.StockQuantity > 0)
            .OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        return OffsetToken.Slice(all, pageSize, token, includeTotal ? all.Count : null);
    }

    public Task<Product?> GetProductAsync(string id, CancellationToken ct) => db.ReadAsync<Product>(C, Pk, id);

    public async Task<IReadOnlyList<Product>> GetProductsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var result = new List<Product>();
        foreach (var id in ids.Distinct())
            if (await db.ReadAsync<Product>(C, Pk, id) is { } p) result.Add(p);
        return result;
    }

    public async Task<Product> UpdateProductAsync(Product updated, string expectedETag, IReadOnlyList<AuditRecord> audits, CancellationToken ct)
    {
        var etags = await db.ExecuteAsync(C, Pk, [InMemoryDatabase.Replace(updated, expectedETag), .. audits.Select(InMemoryDatabase.Create)]);
        var saved = updated.Clone();
        saved.ETag = etags[0];
        return saved;
    }

    public async Task<Page<AuditRecord>> GetAuditAsync(string productId, int pageSize, string? token, CancellationToken ct)
    {
        var all = (await db.ScanAsync<AuditRecord>(C, Pk, "audit")).Where(a => a.EntityId == productId)
            .OrderByDescending(a => a.CreatedAtUtc).ThenByDescending(a => a.Id, StringComparer.Ordinal).ToList();
        return OffsetToken.Slice(all, pageSize, token);
    }

    public Task CommitCheckoutAsync(CheckoutRecord record, IReadOnlyList<StockChange> changes, CancellationToken ct) =>
        db.ExecuteAsync(C, Pk, [InMemoryDatabase.Create(record),
            .. changes.SelectMany(c => new[] { InMemoryDatabase.Replace(c.Updated, c.ExpectedETag), InMemoryDatabase.Create(c.Audit) })]);

    public Task<CheckoutRecord?> GetCheckoutRecordAsync(string userId, string clientOrderId, CancellationToken ct) =>
        db.ReadAsync<CheckoutRecord>(C, Pk, CheckoutRecord.IdFor(userId, clientOrderId));

    public async Task<IReadOnlyList<CheckoutRecord>> GetPendingCheckoutsAsync(DateTimeOffset createdBefore, int max, CancellationToken ct) =>
        (await db.ScanAsync<CheckoutRecord>(C, Pk, "checkout")).Where(r => r.Status == CheckoutStatus.Pending && r.CreatedAtUtc < createdBefore).Take(max).ToList();

    public async Task MarkCheckoutCompletedAsync(CheckoutRecord record, CancellationToken ct)
    {
        var current = await db.ReadAsync<CheckoutRecord>(C, Pk, record.Id);
        if (current is null) return;
        current.Status = CheckoutStatus.Completed;
        current.Ttl = (int)Application.Services.CheckoutService.CompletedRecordRetention.TotalSeconds;
        await db.ExecuteAsync(C, Pk, InMemoryDatabase.Upsert(current));
    }
}

public sealed class InMemoryCartRepository(InMemoryDatabase db) : ICartRepository
{
    private const string C = "carts";

    public Task<Cart?> GetCartAsync(string userId, CancellationToken ct) => db.ReadAsync<Cart>(C, userId, "cart");

    public Task<IdempotencyRecord?> GetIdempotencyAsync(string userId, string recordId, CancellationToken ct) => db.ReadAsync<IdempotencyRecord>(C, userId, recordId);

    public async Task<Cart> SaveCartAsync(Cart cart, string? expectedETag, IdempotencyRecord? idempotency, CancellationToken ct)
    {
        var saved = cart.Clone();
        saved.ETag = null;
        var ops = new List<InMemoryDatabase.Op> { expectedETag is null ? InMemoryDatabase.Create(saved) : InMemoryDatabase.Replace(saved, expectedETag) };
        if (idempotency is not null) ops.Add(InMemoryDatabase.Create(idempotency));
        var etags = await db.ExecuteAsync(C, cart.UserId, [.. ops]);
        saved.ETag = etags[0];
        return saved;
    }
}

public sealed class InMemoryOrderRepository(InMemoryDatabase db) : IOrderRepository
{
    private const string C = "orders";

    public Task<Order?> GetOrderAsync(string userId, string orderId, CancellationToken ct) => db.ReadAsync<Order>(C, userId, orderId);

    public async Task<Order> CreateOrderAsync(Order order, CancellationToken ct)
    {
        try { await db.ExecuteAsync(C, order.UserId, InMemoryDatabase.Create(order)); return order; }
        catch (DuplicateException) { return (await db.ReadAsync<Order>(C, order.UserId, order.Id))!; }
    }

    public async Task<Page<Order>> QueryOrdersAsync(string userId, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int pageSize, string? token, CancellationToken ct)
    {
        var all = (await db.ScanAsync<Order>(C, userId, "order"))
            .Where(o => fromUtc is null || o.CreatedAtUtc >= fromUtc)
            .Where(o => toUtc is null || o.CreatedAtUtc <= toUtc)
            .OrderByDescending(o => o.CreatedAtUtc).ThenByDescending(o => o.Id, StringComparer.Ordinal).ToList();
        return OffsetToken.Slice(all, pageSize, token);
    }
}
