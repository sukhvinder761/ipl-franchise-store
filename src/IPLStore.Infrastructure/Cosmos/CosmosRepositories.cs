using System.Net;
using System.Text;
using IPLStore.Application.Abstractions;
using IPLStore.Application.Errors;
using IPLStore.Application.Services;
using IPLStore.Domain.Entities;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

namespace IPLStore.Infrastructure.Cosmos;

/// <summary>
/// Translates Cosmos status codes into the application's storage-neutral exceptions, and records the request
/// charge (RU) of every operation as the <c>store.cosmos.request_charge</c> metric, tagged by operation.
/// </summary>
internal static class CosmosErrors
{
    public static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (CosmosException ex) { throw Translate(ex.StatusCode, ex.RetryAfter, ex); }
    }

    public static Exception Translate(HttpStatusCode status, TimeSpan? retryAfter = null, Exception? inner = null) => status switch
    {
        HttpStatusCode.PreconditionFailed => new ConcurrencyException("The document was modified concurrently."),
        HttpStatusCode.Conflict => new DuplicateException("A document with this id already exists."),
        // Reached only after the SDK exhausted its own retries.
        HttpStatusCode.TooManyRequests => new DependencyUnavailableException("The database is throttling requests.", retryAfter ?? TimeSpan.FromSeconds(1), inner),
        HttpStatusCode.ServiceUnavailable or HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout =>
            new DependencyUnavailableException("The database is temporarily unavailable.", TimeSpan.FromSeconds(2), inner),
        HttpStatusCode.BadRequest when inner?.Message.Contains("continuation", StringComparison.OrdinalIgnoreCase) == true =>
            RequestValidationException.For("continuationToken", "continuationToken is invalid or does not match this query."),
        _ => new InvalidOperationException($"Unexpected Cosmos DB status {(int)status}.", inner)
    };

    public static void ThrowIfFailed(TransactionalBatchResponse response)
    {
        if (response.IsSuccessStatusCode) return;
        // The batch status is the status of the operation that failed; the others report 424 (FailedDependency).
        throw Translate(response.StatusCode, response.RetryAfter);
    }

    /// <summary>
    /// Reads up to pageSize items. Cosmos may return short pages, so keep reading from the continuation token
    /// until the page is full or results run out. The returned token always resumes exactly after the last item.
    /// </summary>
    public static async Task<(List<T> Items, string? Token, double Charge)> ReadPage<T>(string operation, Container container, QueryDefinition query, PartitionKey pk, int pageSize, string? token, CancellationToken ct)
    {
        var items = new List<T>(pageSize);
        double charge = 0;
        do
        {
            using var iterator = container.GetItemQueryIterator<T>(query, token, new QueryRequestOptions { PartitionKey = pk, MaxItemCount = pageSize - items.Count });
            if (!iterator.HasMoreResults) { token = null; break; }
            var page = await iterator.ReadNextAsync(ct);
            charge += page.RequestCharge;
            items.AddRange(page);
            token = page.ContinuationToken;
        } while (items.Count < pageSize && token is not null);
        StoreTelemetry.RecordCharge(operation, charge);
        return (items, token, charge);
    }

    public static async Task<T?> ReadOrNull<T>(string operation, Container container, string id, PartitionKey pk, CancellationToken ct) where T : StoreDocument
    {
        try
        {
            var response = await container.ReadItemAsync<T>(id, pk, cancellationToken: ct);
            StoreTelemetry.RecordCharge(operation, response.RequestCharge);
            response.Resource.ETag = response.ETag;
            return response.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            StoreTelemetry.RecordCharge(operation, ex.RequestCharge);
            return null;
        }
    }
}

public sealed class CosmosCatalogRepository(CosmosContainers containers, StoreContext store, ILogger<CosmosCatalogRepository> logger) : ICatalogRepository
{
    private Container C => containers.Catalog;
    private PartitionKey Pk => new(store.StoreId);

    public Task<Page<Product>> QueryProductsAsync(ProductFilter filter, int pageSize, string? continuationToken, bool includeTotal, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        // Single-partition query (storeId), fully parameterised. CONTAINS(..., true) is case-insensitive.
        var where = new StringBuilder("c.type = 'product' AND c.isActive = true");
        var parameters = new List<(string, object)>();
        if (filter.Search is not null) { where.Append(" AND CONTAINS(c.name, @search, true)"); parameters.Add(("@search", filter.Search)); }
        if (filter.ProductType is not null) { where.Append(" AND c.productType = @type"); parameters.Add(("@type", filter.ProductType)); }
        if (filter.Franchise is not null) { where.Append(" AND STRINGEQUALS(c.franchise, @franchise, true)"); parameters.Add(("@franchise", filter.Franchise)); }
        if (filter.InStockOnly) where.Append(" AND c.stockQuantity > 0");

        var query = Build($"SELECT * FROM c WHERE {where} ORDER BY c.createdAtUtc ASC, c.id ASC", parameters);
        var (items, token, charge) = await CosmosErrors.ReadPage<Product>("product.query", C, query, Pk, pageSize, continuationToken, ct);
        int? total = null;
        if (includeTotal)
        {
            using var countIterator = C.GetItemQueryIterator<int>(Build($"SELECT VALUE COUNT(1) FROM c WHERE {where}", parameters), requestOptions: new QueryRequestOptions { PartitionKey = Pk });
            var countPage = await countIterator.ReadNextAsync(ct);
            StoreTelemetry.RecordCharge("product.count", countPage.RequestCharge);
            charge += countPage.RequestCharge;
            total = countPage.FirstOrDefault();
        }
        logger.LogDebug("Product query returned {Count} items for {RequestCharge} RU", items.Count, charge);
        return new Page<Product>(items, token, total);
    });

    public Task<Product?> GetProductAsync(string id, CancellationToken ct) => CosmosErrors.Run(() => CosmosErrors.ReadOrNull<Product>("product.read", C, id, Pk, ct));

    public Task<IReadOnlyList<Product>> GetProductsAsync(IReadOnlyCollection<string> ids, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        if (ids.Count == 0) return (IReadOnlyList<Product>)[];
        // ReadMany = parallel point reads: cheaper and faster than an IN query.
        var response = await C.ReadManyItemsAsync<Product>(ids.Distinct().Select(id => (id, Pk)).ToList(), cancellationToken: ct);
        StoreTelemetry.RecordCharge("product.read_many", response.RequestCharge);
        return (IReadOnlyList<Product>)response.Resource.ToList();
    });

    public Task<Product> UpdateProductAsync(Product updated, string expectedETag, IReadOnlyList<AuditRecord> audits, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        var batch = C.CreateTransactionalBatch(Pk)
            .ReplaceItem(updated.Id, updated, new TransactionalBatchItemRequestOptions { IfMatchEtag = expectedETag });
        foreach (var audit in audits) batch.CreateItem(audit);
        using var response = await batch.ExecuteAsync(ct);
        StoreTelemetry.RecordCharge("product.update_batch", response.RequestCharge);
        CosmosErrors.ThrowIfFailed(response);
        var result = response.GetOperationResultAtIndex<Product>(0);
        result.Resource.ETag = result.ETag;
        return result.Resource;
    });

    public Task<Page<AuditRecord>> GetAuditAsync(string productId, int pageSize, string? continuationToken, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        var query = new QueryDefinition("SELECT * FROM c WHERE c.type = 'audit' AND c.entityId = @id ORDER BY c.createdAtUtc DESC, c.id DESC").WithParameter("@id", productId);
        var (items, token, _) = await CosmosErrors.ReadPage<AuditRecord>("audit.query", C, query, Pk, pageSize, continuationToken, ct);
        return new Page<AuditRecord>(items, token);
    });

    public Task CommitCheckoutAsync(CheckoutRecord record, IReadOnlyList<StockChange> changes, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        // One logical partition, one atomic batch: 1 record + N conditional replaces + N audits (<= 81 of the 100-op limit).
        var batch = C.CreateTransactionalBatch(Pk).CreateItem(record);
        foreach (var change in changes)
        {
            batch.ReplaceItem(change.Updated.Id, change.Updated, new TransactionalBatchItemRequestOptions { IfMatchEtag = change.ExpectedETag });
            batch.CreateItem(change.Audit);
        }
        using var response = await batch.ExecuteAsync(ct);
        StoreTelemetry.RecordCharge("checkout.batch", response.RequestCharge);
        logger.LogInformation("Checkout batch {OrderId}: status {Status}, {RequestCharge} RU", record.ClientOrderId, (int)response.StatusCode, response.RequestCharge);
        CosmosErrors.ThrowIfFailed(response);
        return true;
    });

    public Task<CheckoutRecord?> GetCheckoutRecordAsync(string userId, string clientOrderId, CancellationToken ct) =>
        CosmosErrors.Run(() => CosmosErrors.ReadOrNull<CheckoutRecord>("checkout.record_read", C, CheckoutRecord.IdFor(userId, clientOrderId), Pk, ct));

    public Task<IReadOnlyList<CheckoutRecord>> GetPendingCheckoutsAsync(DateTimeOffset createdBefore, int max, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        var query = new QueryDefinition("SELECT * FROM c WHERE c.type = 'checkout' AND c.status = @status AND c.createdAtUtc < @before")
            .WithParameter("@status", CheckoutStatus.Pending).WithParameter("@before", IsoFormat.ToQueryValue(createdBefore));
        var (items, _, _) = await CosmosErrors.ReadPage<CheckoutRecord>("checkout.pending_query", C, query, Pk, max, null, ct);
        return (IReadOnlyList<CheckoutRecord>)items;
    });

    public Task MarkCheckoutCompletedAsync(CheckoutRecord record, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        // Patch = partial update, cheaper than a full replace. TTL keeps the catalogue partition from growing without bound.
        var response = await C.PatchItemAsync<CheckoutRecord>(record.Id, Pk,
            [PatchOperation.Set("/status", CheckoutStatus.Completed), PatchOperation.Set("/ttl", (int)CheckoutService.CompletedRecordRetention.TotalSeconds)],
            cancellationToken: ct);
        StoreTelemetry.RecordCharge("checkout.record_complete", response.RequestCharge);
        return true;
    });

    private static QueryDefinition Build(string sql, List<(string Name, object Value)> parameters) =>
        parameters.Aggregate(new QueryDefinition(sql), (q, p) => q.WithParameter(p.Name, p.Value));
}

public sealed class CosmosCartRepository(CosmosContainers containers) : ICartRepository
{
    private Container C => containers.Carts;

    public Task<Cart?> GetCartAsync(string userId, CancellationToken ct) => CosmosErrors.Run(() => CosmosErrors.ReadOrNull<Cart>("cart.read", C, "cart", new PartitionKey(userId), ct));

    public Task<IdempotencyRecord?> GetIdempotencyAsync(string userId, string recordId, CancellationToken ct) =>
        CosmosErrors.Run(() => CosmosErrors.ReadOrNull<IdempotencyRecord>("cart.idempotency_read", C, recordId, new PartitionKey(userId), ct));

    public Task<Cart> SaveCartAsync(Cart cart, string? expectedETag, IdempotencyRecord? idempotency, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        cart.ETag = null; // system property: sent as If-Match, never in the body
        var batch = C.CreateTransactionalBatch(new PartitionKey(cart.UserId));
        batch = expectedETag is null
            ? batch.CreateItem(cart)
            : batch.ReplaceItem(cart.Id, cart, new TransactionalBatchItemRequestOptions { IfMatchEtag = expectedETag });
        if (idempotency is not null) batch.CreateItem(idempotency);
        using var response = await batch.ExecuteAsync(ct);
        StoreTelemetry.RecordCharge("cart.save_batch", response.RequestCharge);
        CosmosErrors.ThrowIfFailed(response);
        var result = response.GetOperationResultAtIndex<Cart>(0);
        result.Resource.ETag = result.ETag;
        return result.Resource;
    });
}

public sealed class CosmosOrderRepository(CosmosContainers containers) : IOrderRepository
{
    private Container C => containers.Orders;

    public Task<Order?> GetOrderAsync(string userId, string orderId, CancellationToken ct) =>
        CosmosErrors.Run(() => CosmosErrors.ReadOrNull<Order>("order.read", C, orderId, new PartitionKey(userId), ct));

    public Task<Order> CreateOrderAsync(Order order, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        try
        {
            var response = await C.CreateItemAsync(order, new PartitionKey(order.UserId), cancellationToken: ct);
            StoreTelemetry.RecordCharge("order.create", response.RequestCharge);
            return response.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var existing = await C.ReadItemAsync<Order>(order.Id, new PartitionKey(order.UserId), cancellationToken: ct);
            StoreTelemetry.RecordCharge("order.create", ex.RequestCharge + existing.RequestCharge);
            return existing.Resource;
        }
    });

    public Task<Page<Order>> QueryOrdersAsync(string userId, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int pageSize, string? continuationToken, CancellationToken ct) => CosmosErrors.Run(async () =>
    {
        // Partition = userId, so order history never fans out across partitions regardless of total order volume.
        var sql = new StringBuilder("SELECT * FROM c WHERE c.type = 'order'");
        if (fromUtc.HasValue) sql.Append(" AND c.createdAtUtc >= @from");
        if (toUtc.HasValue) sql.Append(" AND c.createdAtUtc <= @to");
        sql.Append(" ORDER BY c.createdAtUtc DESC, c.id DESC");
        var query = new QueryDefinition(sql.ToString());
        if (fromUtc.HasValue) query = query.WithParameter("@from", IsoFormat.ToQueryValue(fromUtc.Value));
        if (toUtc.HasValue) query = query.WithParameter("@to", IsoFormat.ToQueryValue(toUtc.Value));
        var (items, token, _) = await CosmosErrors.ReadPage<Order>("order.query", C, query, new PartitionKey(userId), pageSize, continuationToken, ct);
        return new Page<Order>(items, token);
    });
}
