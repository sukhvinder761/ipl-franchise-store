namespace IPLStore.Application.Contracts;

// Request and response contracts (v1). Documents are never returned directly: the API contract can evolve
// independently of the storage model, and internal fields (storeId, _etag naming) stay private.

public sealed record ProductQuery(string? Search, string? Type, string? Franchise, bool InStockOnly, int? PageSize, string? ContinuationToken);

public sealed record SetCartItemRequest(int Quantity);

/// <param name="OrderId">Client-generated id. Retrying with the same id returns the same order.</param>
/// <param name="ExpectedTotal">The total the shopper saw and accepted. Required when any price changed since it was added.</param>
public sealed record CheckoutRequest(string OrderId, decimal? ExpectedTotal);

public sealed record ProductUpdateRequest(decimal Price, int StockQuantity, string Reason);

public sealed record ProductView(
    string Id, string Name, string Type, string Franchise, string Description,
    decimal Price, int StockQuantity, bool IsLimitedEdition, string Version,
    // Added in v1.1. Optional and additive: existing clients ignore it (see DESIGN.md, API evolution).
    string? StockStatus);

public sealed record PageView<T>(IReadOnlyList<T> Items, string? ContinuationToken, int PageSize, int? TotalCount);

public sealed record CartLineView(
    string ProductId, string Name, string Franchise, int Quantity,
    decimal AddedPrice, decimal CurrentPrice, decimal LineTotal,
    bool PriceChanged, int AvailableStock, string? Issue);

public sealed record CartView(
    IReadOnlyList<CartLineView> Lines, decimal Subtotal, decimal Shipping, decimal Total,
    bool RequiresPriceAcceptance, bool CanCheckout);

public sealed record OrderLineView(string ProductId, string ProductName, string Franchise, decimal UnitPrice, int Quantity, decimal LineTotal);

public sealed record OrderView(string OrderId, DateTimeOffset CreatedAtUtc, string Status,
    IReadOnlyList<OrderLineView> Lines, decimal Subtotal, decimal Shipping, decimal Total);

public sealed record AuditView(string Field, string OldValue, string NewValue, string Reason, string ChangedBy, DateTimeOffset ChangedAtUtc);

/// <summary>Per-line reason returned in a rejected checkout so the UI can point at the failing lines.</summary>
public sealed record CheckoutLineProblem(string ProductId, string Name, string Reason, int Requested, int Available, decimal? AddedPrice, decimal? CurrentPrice);

public static class LineIssues
{
    public const string OutOfStock = "OUT_OF_STOCK";
    public const string InsufficientStock = "INSUFFICIENT_STOCK";
    public const string Unavailable = "UNAVAILABLE";
    public const string PriceChanged = "PRICE_CHANGED";
}

/// <summary>Result wrapper so the API can tell a fresh write from an idempotent replay (201 vs 200, Idempotent-Replayed header).</summary>
public sealed record Outcome<T>(T Value, bool Replayed);
