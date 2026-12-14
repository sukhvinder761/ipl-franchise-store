using IPLStore.Domain.Entities;

namespace IPLStore.Application.Abstractions;

public sealed record Page<T>(IReadOnlyList<T> Items, string? ContinuationToken, int? TotalCount = null);

public sealed record ProductFilter(string? Search, string? ProductType, string? Franchise, bool InStockOnly);

/// <summary>Thrown by repositories when a conditional write fails (stale ETag). Maps to Cosmos 412.</summary>
public sealed class ConcurrencyException(string message) : Exception(message);

/// <summary>Thrown by repositories when a create hits an existing id. Maps to Cosmos 409.</summary>
public sealed class DuplicateException(string message) : Exception(message);

/// <summary>Thrown when the database is throttling or unreachable after the SDK's own retries.</summary>
public sealed class DependencyUnavailableException(string message, TimeSpan? retryAfter = null, Exception? inner = null) : Exception(message, inner)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Stock decrement for one product, conditional on the ETag read during validation.</summary>
public sealed record StockChange(Product Updated, string ExpectedETag, AuditRecord Audit);

/// <summary>Catalogue container, partitioned by /storeId. Products, stock, audit and checkout records live together
/// so a whole checkout's stock deduction commits in one transactional batch.</summary>
public interface ICatalogRepository
{
    Task<Page<Product>> QueryProductsAsync(ProductFilter filter, int pageSize, string? continuationToken, bool includeTotal, CancellationToken ct);
    Task<Product?> GetProductAsync(string id, CancellationToken ct);
    Task<IReadOnlyList<Product>> GetProductsAsync(IReadOnlyCollection<string> ids, CancellationToken ct);
    /// <summary>Replaces the product if its ETag still matches and writes the audit records atomically.</summary>
    Task<Product> UpdateProductAsync(Product updated, string expectedETag, IReadOnlyList<AuditRecord> audits, CancellationToken ct);
    Task<Page<AuditRecord>> GetAuditAsync(string productId, int pageSize, string? continuationToken, CancellationToken ct);

    /// <summary>Atomically: create the checkout record (idempotency guard) and apply every conditional stock change.
    /// Throws <see cref="DuplicateException"/> if the record exists and <see cref="ConcurrencyException"/> if any ETag is stale.</summary>
    Task CommitCheckoutAsync(CheckoutRecord record, IReadOnlyList<StockChange> changes, CancellationToken ct);
    Task<CheckoutRecord?> GetCheckoutRecordAsync(string userId, string clientOrderId, CancellationToken ct);
    Task<IReadOnlyList<CheckoutRecord>> GetPendingCheckoutsAsync(DateTimeOffset createdBefore, int max, CancellationToken ct);
    Task MarkCheckoutCompletedAsync(CheckoutRecord record, CancellationToken ct);
}

/// <summary>Cart container, partitioned by /userId. Cart and its idempotency records share a partition.</summary>
public interface ICartRepository
{
    Task<Cart?> GetCartAsync(string userId, CancellationToken ct);
    Task<IdempotencyRecord?> GetIdempotencyAsync(string userId, string recordId, CancellationToken ct);
    /// <summary>Writes the cart (create when expectedETag is null, else conditional replace) and the idempotency record atomically.</summary>
    Task<Cart> SaveCartAsync(Cart cart, string? expectedETag, IdempotencyRecord? idempotency, CancellationToken ct);
}

/// <summary>Orders container, partitioned by /userId so order history is a single-partition query.</summary>
public interface IOrderRepository
{
    Task<Order?> GetOrderAsync(string userId, string orderId, CancellationToken ct);
    /// <summary>Idempotent create. Returns the stored order if one already exists with the same id.</summary>
    Task<Order> CreateOrderAsync(Order order, CancellationToken ct);
    Task<Page<Order>> QueryOrdersAsync(string userId, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int pageSize, string? continuationToken, CancellationToken ct);
}

/// <summary>The store (future: franchise tenant) the request runs against. Today it comes from configuration;
/// in the multi-tenant design it is resolved from a validated token claim, never from client input.</summary>
public sealed record StoreContext(string StoreId);
