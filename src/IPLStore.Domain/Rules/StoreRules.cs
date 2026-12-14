namespace IPLStore.Domain.Rules;

/// <summary>Pure business rules. No I/O, so they are cheap to unit test at their boundaries.</summary>
public static class StoreRules
{
    public const int MinLineQuantity = 1;
    public const int MaxLineQuantity = 10;
    /// <summary>A checkout batch holds 2 operations per line plus order and cart. Cosmos allows 100 per batch.</summary>
    public const int MaxCartLines = 40;
    public const int MaxPageSize = 50;
    public const int DefaultPageSize = 12;

    public static bool IsValidPrice(decimal price) => price >= 0 && decimal.Round(price, 2) == price;

    public static int ClampPageSize(int? requested) =>
        requested is null or <= 0 ? DefaultPageSize : Math.Min(requested.Value, MaxPageSize);

    public static string StockStatus(int stock) => stock switch { <= 0 => "OutOfStock", <= 5 => "LowStock", _ => "InStock" };

    /// <summary>Assumption: free shipping from INR 999.00, otherwise a flat INR 99.00. Empty cart ships nothing.</summary>
    public static decimal Shipping(decimal subtotal) => subtotal <= 0 ? 0m : subtotal >= 999m ? 0m : 99m;
}
