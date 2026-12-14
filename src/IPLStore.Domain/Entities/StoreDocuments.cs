using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace IPLStore.Domain.Entities;

/// <summary>Fixed-width UTC format so ISO strings sort lexicographically in Cosmos range queries.</summary>
public static class IsoFormat
{
    public const string Pattern = "yyyy-MM-ddTHH:mm:ss.fffffffZ";
    public static string ToQueryValue(DateTimeOffset value) =>
        value.UtcDateTime.ToString(Pattern, System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class FixedUtcConverter : IsoDateTimeConverter
{
    public FixedUtcConverter()
    {
        DateTimeFormat = IsoFormat.Pattern;
        DateTimeStyles = System.Globalization.DateTimeStyles.AdjustToUniversal;
    }
}

/// <summary>Base document. Every document carries the partition key (storeId) and a type discriminator.</summary>
public abstract class StoreDocument
{
    [JsonProperty("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonProperty("storeId")] public string StoreId { get; set; } = "ipl-main";
    [JsonProperty("type")] public string Type { get; set; } = string.Empty;
    [JsonProperty("createdAtUtc"), JsonConverter(typeof(FixedUtcConverter))]
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    [JsonProperty("updatedAtUtc"), JsonConverter(typeof(FixedUtcConverter))]
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Cosmos system property used for optimistic concurrency. Never written back in the body.</summary>
    [JsonProperty("_etag", NullValueHandling = NullValueHandling.Ignore)] public string? ETag { get; set; }
}

public static class ProductTypes
{
    public const string Jersey = "jersey";
    public const string Cap = "cap";
    public const string Flag = "flag";
    public const string SignedPhotograph = "signed photograph";
    public const string Other = "other";
    public static readonly IReadOnlyList<string> All = [Jersey, Cap, Flag, SignedPhotograph, Other];
}

public sealed class Product : StoreDocument
{
    public Product() => Type = "product";
    public string Name { get; set; } = "";
    public string ProductType { get; set; } = ProductTypes.Other;
    public string Franchise { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>INR, tax inclusive, at most two decimal places.</summary>
    public decimal Price { get; set; }
    public int StockQuantity { get; set; }
    public bool IsLimitedEdition { get; set; }
    public bool IsActive { get; set; } = true;

    public Product Clone() => (Product)MemberwiseClone();
}

public sealed class Cart : StoreDocument
{
    public Cart() => Type = "cart";
    public string UserId { get; set; } = "";
    public List<CartLine> Items { get; set; } = [];

    public Cart Clone() => new()
    {
        Id = Id, StoreId = StoreId, UserId = UserId, CreatedAtUtc = CreatedAtUtc, UpdatedAtUtc = UpdatedAtUtc, ETag = ETag,
        Items = Items.Select(i => new CartLine { ProductId = i.ProductId, Quantity = i.Quantity, AddedPrice = i.AddedPrice }).ToList()
    };
}

public sealed class CartLine
{
    public string ProductId { get; set; } = "";
    public int Quantity { get; set; }
    /// <summary>Unit price the shopper saw when the line was added or last changed.</summary>
    public decimal AddedPrice { get; set; }
}

public sealed class Order : StoreDocument
{
    public Order() => Type = "order";
    public string UserId { get; set; } = "";
    /// <summary>The client-generated order id (the document id is scoped by user).</summary>
    public string ClientOrderId { get; set; } = "";
    public List<OrderLine> Items { get; set; } = [];
    public decimal Subtotal { get; set; }
    public decimal ShippingFee { get; set; }
    public decimal Total { get; set; }
    public string Status { get; set; } = "Confirmed";
}

public sealed class OrderLine
{
    public string ProductId { get; set; } = "";
    /// <summary>Snapshot at purchase time. Later catalogue changes never touch it.</summary>
    public string ProductName { get; set; } = "";
    public string Franchise { get; set; } = "";
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal => UnitPrice * Quantity;
}

public sealed class IdempotencyRecord : StoreDocument
{
    public IdempotencyRecord() => Type = "idempotency";
    public string Operation { get; set; } = "";
    public string UserId { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string ResourceId { get; set; } = "";
    /// <summary>Cart snapshot returned for the original request.</summary>
    public Cart? Result { get; set; }
    /// <summary>Cosmos per-item TTL in seconds. The container default TTL must be enabled (-1).</summary>
    [JsonProperty("ttl")] public int Ttl { get; set; } = 60 * 60 * 24;
}

public sealed class AuditRecord : StoreDocument
{
    public AuditRecord() => Type = "audit";
    public string EntityId { get; set; } = "";
    public string Field { get; set; } = "";
    public string OldValue { get; set; } = "";
    public string NewValue { get; set; } = "";
    public string Reason { get; set; } = "";
    public string ChangedBy { get; set; } = "";
}

/// <summary>
/// Written in the catalogue partition in the same transactional batch as the stock deduction.
/// It is (1) the exactly-once guard for stock deduction per client order id, and (2) a transactional outbox:
/// it carries the full order snapshot, so the order document in the user-partitioned orders container can always be
/// (re)created by a retry or by the reconciler if the process dies after the batch commits.
/// </summary>
public sealed class CheckoutRecord : StoreDocument
{
    public CheckoutRecord() => Type = "checkout";
    public string UserId { get; set; } = "";
    public string ClientOrderId { get; set; } = "";
    public Order Order { get; set; } = new();
    /// <summary>Cart ETag observed when checkout started. The cart is cleared only if it is unchanged since then.</summary>
    public string? CartETag { get; set; }
    public string Status { get; set; } = CheckoutStatus.Pending;
    /// <summary>-1 = never expire (container default TTL is on). Set when completed so the catalogue partition stays small.</summary>
    [JsonProperty("ttl")] public int Ttl { get; set; } = -1;

    public static string IdFor(string userId, string clientOrderId) => $"checkout:{userId}:{clientOrderId}";
}

public static class CheckoutStatus
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
}
