using System.Collections.ObjectModel;
using System.Net;
using Azure.Identity;
using IPLStore.Infrastructure;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

namespace IPLStore.Infrastructure.Cosmos;

public sealed record CosmosContainers(Container Catalog, Container Carts, Container Orders);

public static class CosmosClientFactory
{
    /// <summary>One CosmosClient per process (it owns connection pools and the session token cache).</summary>
    public static CosmosClient Create(CosmosOptions o, bool isDevelopment)
    {
        var options = new CosmosClientOptions
        {
            ApplicationName = "ipl-store-api",
            // Consistency is set on the account (Session). The client does not override it. See ADR-003.
            RequestTimeout = TimeSpan.FromSeconds(o.RequestTimeoutSeconds),
            // The SDK already retries 429 (honouring x-ms-retry-after) and transient 410/449/503 errors.
            // We bound those retries and do not wrap the SDK in another retry layer (that would multiply attempts).
            MaxRetryAttemptsOnRateLimitedRequests = o.MaxRetryAttemptsOnThrottle,
            MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromSeconds(o.MaxRetryWaitSeconds),
            SerializerOptions = new CosmosSerializationOptions { PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase, IgnoreNullValues = true },
            EnableContentResponseOnWrite = true,
        };
        if (!string.IsNullOrWhiteSpace(o.PreferredRegions))
            options.ApplicationPreferredRegions = o.PreferredRegions.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        var isLocal = Uri.TryCreate(o.Endpoint, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host == "cosmos-emulator");
        if (isLocal)
        {
            // The emulator only supports gateway mode reliably. Direct (TCP) mode is used in Azure for lower latency.
            options.ConnectionMode = ConnectionMode.Gateway;
            options.LimitToEndpoint = true;
        }
        if (o.AllowInsecureEmulatorCertificate)
        {
            if (!isDevelopment || !isLocal) throw new InvalidOperationException("AllowInsecureEmulatorCertificate is only permitted for a local emulator in Development.");
            options.HttpClientFactory = () => new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            });
        }

        if (o.UseManagedIdentity)
        {
            // Data-plane RBAC ("Cosmos DB Built-in Data Contributor"). No key exists in config, Key Vault or logs.
            var credential = string.IsNullOrWhiteSpace(o.ManagedIdentityClientId)
                ? new DefaultAzureCredential()
                : new DefaultAzureCredential(new DefaultAzureCredentialOptions { ManagedIdentityClientId = o.ManagedIdentityClientId });
            return new CosmosClient(o.Endpoint, credential, options);
        }
        if (string.IsNullOrWhiteSpace(o.Key))
            throw new InvalidOperationException("Cosmos:Key is empty. Use managed identity in Azure, or set the emulator key via user-secrets/environment locally.");
        return new CosmosClient(o.Endpoint, o.Key, options);
    }

    public static CosmosContainers Containers(CosmosClient client, CosmosOptions o) => new(
        client.GetContainer(o.Database, o.CatalogContainer),
        client.GetContainer(o.Database, o.CartsContainer),
        client.GetContainer(o.Database, o.OrdersContainer));
}

/// <summary>
/// Creates the database, the three containers (with partition keys, indexing and TTL) and seed data.
/// Local/dev only: with managed identity the data plane cannot create containers, so Azure uses infra/main.bicep.
/// </summary>
public sealed class CosmosInitializer(CosmosClient client, CosmosOptions options, string storeId, ILogger<CosmosInitializer> logger)
{
    public async Task InitializeAsync(CancellationToken ct)
    {
        // The emulator can take a minute or two to start. Retry with backoff rather than crash-looping.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await CreateAsync(ct);
                return;
            }
            catch (Exception ex) when (attempt < 12 && ex is CosmosException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(30, 2 * attempt));
                logger.LogWarning("Cosmos not ready (attempt {Attempt}): {Message}. Retrying in {Delay}s", attempt, ex.Message, delay.TotalSeconds);
                await Task.Delay(delay, ct);
            }
        }
    }

    private async Task CreateAsync(CancellationToken ct)
    {
        var db = (await client.CreateDatabaseIfNotExistsAsync(options.Database, cancellationToken: ct)).Database;
        var throughput = ThroughputProperties.CreateAutoscaleThroughput(1000);

        var catalog = new ContainerProperties(options.CatalogContainer, "/storeId") { DefaultTimeToLive = -1 };
        catalog.IndexingPolicy.CompositeIndexes.Add(Composite(("/createdAtUtc", CompositePathSortOrder.Descending), ("/id", CompositePathSortOrder.Descending)));

        // Carts are only point-read by id: index nothing, which makes every cart write cheaper.
        var carts = new ContainerProperties(options.CartsContainer, "/userId") { DefaultTimeToLive = -1 };
        carts.IndexingPolicy.IncludedPaths.Clear();
        carts.IndexingPolicy.ExcludedPaths.Add(new ExcludedPath { Path = "/*" });

        // Orders: index only what order history filters and sorts on.
        var orders = new ContainerProperties(options.OrdersContainer, "/userId");
        orders.IndexingPolicy.IncludedPaths.Clear();
        orders.IndexingPolicy.IncludedPaths.Add(new IncludedPath { Path = "/type/?" });
        orders.IndexingPolicy.IncludedPaths.Add(new IncludedPath { Path = "/createdAtUtc/?" });
        orders.IndexingPolicy.ExcludedPaths.Add(new ExcludedPath { Path = "/*" });
        orders.IndexingPolicy.CompositeIndexes.Add(Composite(("/createdAtUtc", CompositePathSortOrder.Descending), ("/id", CompositePathSortOrder.Descending)));

        var catalogContainer = (await db.CreateContainerIfNotExistsAsync(catalog, throughput, cancellationToken: ct)).Container;
        await db.CreateContainerIfNotExistsAsync(carts, throughput, cancellationToken: ct);
        await db.CreateContainerIfNotExistsAsync(orders, throughput, cancellationToken: ct);
        logger.LogInformation("Cosmos database {Database} ready", options.Database);

        if (!options.SeedSampleData) return;
        foreach (var product in SeedData.Products(storeId))
        {
            try { await catalogContainer.CreateItemAsync(product, new PartitionKey(storeId), cancellationToken: ct); }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict) { /* already seeded */ }
        }
    }

    private static Collection<CompositePath> Composite(params (string Path, CompositePathSortOrder Order)[] paths) =>
        new(paths.Select(p => new CompositePath { Path = p.Path, Order = p.Order }).ToList());
}
