namespace IPLStore.Infrastructure.Cosmos;

public sealed class CosmosOptions
{
    public const string Section = "Cosmos";
    public string Endpoint { get; set; } = "https://localhost:8081";
    /// <summary>Only for the local emulator. In Azure leave empty and use managed identity (no secret to leak or rotate).</summary>
    public string? Key { get; set; }
    public bool UseManagedIdentity { get; set; }
    /// <summary>Client id of a user-assigned managed identity. Empty = system-assigned / developer credential.</summary>
    public string? ManagedIdentityClientId { get; set; }
    public string Database { get; set; } = "IPLStore";
    public string CatalogContainer { get; set; } = "catalog";
    public string CartsContainer { get; set; } = "carts";
    public string OrdersContainer { get; set; } = "orders";
    /// <summary>Local/dev only. In Azure, the database and containers are provisioned by Bicep (infra/main.bicep).</summary>
    public bool CreateIfNotExists { get; set; }
    public bool SeedSampleData { get; set; }
    /// <summary>Local emulator uses a self-signed certificate. Refused outside Development.</summary>
    public bool AllowInsecureEmulatorCertificate { get; set; }
    public int RequestTimeoutSeconds { get; set; } = 5;
    public int MaxRetryAttemptsOnThrottle { get; set; } = 5;
    public int MaxRetryWaitSeconds { get; set; } = 10;
    /// <summary>Preferred read regions, nearest first, for multi-region accounts (e.g. "Central India,South India").</summary>
    public string? PreferredRegions { get; set; }
}

public sealed class StorageOptions
{
    public const string Section = "Storage";
    /// <summary>"Cosmos" (default) or "InMemory" (tests and quick demos; refused in Production).</summary>
    public string Provider { get; set; } = "Cosmos";
    public string StoreId { get; set; } = "ipl-main";
}
