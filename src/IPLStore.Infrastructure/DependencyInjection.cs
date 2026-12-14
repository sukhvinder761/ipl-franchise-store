using IPLStore.Application.Abstractions;
using IPLStore.Application.Services;
using IPLStore.Infrastructure.Cosmos;
using IPLStore.Infrastructure.InMemory;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPLStore.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddStoreInfrastructure(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        var storage = config.GetSection(StorageOptions.Section).Get<StorageOptions>() ?? new StorageOptions();
        services.AddSingleton(new StoreContext(storage.StoreId));
        services.AddSingleton(TimeProvider.System);

        // Application services are stateless; scoped keeps them aligned with the request.
        services.AddScoped<CatalogService>();
        services.AddScoped<CartService>();
        services.AddScoped<CheckoutService>();
        services.AddScoped<OrderService>();
        services.AddScoped<CheckoutReconciler>();
        services.AddHostedService<CheckoutReconcilerWorker>();

        if (string.Equals(storage.Provider, "InMemory", StringComparison.OrdinalIgnoreCase))
        {
            if (env.IsProduction()) throw new InvalidOperationException("The InMemory storage provider is not allowed in Production.");
            services.AddSingleton(sp =>
            {
                var db = new InMemoryDatabase();
                foreach (var p in SeedData.Products(storage.StoreId)) db.ExecuteAsync("catalog", storage.StoreId, InMemoryDatabase.Create(p)).GetAwaiter().GetResult();
                return db;
            });
            services.AddSingleton<ICatalogRepository, InMemoryCatalogRepository>();
            services.AddSingleton<ICartRepository, InMemoryCartRepository>();
            services.AddSingleton<IOrderRepository, InMemoryOrderRepository>();
            services.AddHealthChecks().AddCheck("storage", () => HealthCheckResult.Healthy("in-memory"), tags: ["ready"]);
            return services;
        }

        services.Configure<CosmosOptions>(config.GetSection(CosmosOptions.Section));
        services.AddSingleton(sp => CosmosClientFactory.Create(sp.GetRequiredService<IOptions<CosmosOptions>>().Value, env.IsDevelopment()));
        services.AddSingleton(sp => CosmosClientFactory.Containers(sp.GetRequiredService<CosmosClient>(), sp.GetRequiredService<IOptions<CosmosOptions>>().Value));
        services.AddSingleton<ICatalogRepository, CosmosCatalogRepository>();
        services.AddSingleton<ICartRepository, CosmosCartRepository>();
        services.AddSingleton<IOrderRepository, CosmosOrderRepository>();
        services.AddHostedService<CosmosInitializerHostedService>();
        services.AddHealthChecks().AddCheck<CosmosHealthCheck>("cosmos", tags: ["ready"]);
        return services;
    }
}

/// <summary>Runs before the server accepts traffic (hosted services start before Kestrel), so no request sees an uninitialised store.</summary>
internal sealed class CosmosInitializerHostedService(CosmosClient client, IOptions<CosmosOptions> options, StoreContext store, ILogger<CosmosInitializer> logger) : IHostedService
{
    public Task StartAsync(CancellationToken ct) =>
        options.Value.CreateIfNotExists ? new CosmosInitializer(client, options.Value, store.StoreId, logger).InitializeAsync(ct) : Task.CompletedTask;
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Readiness: a cheap metadata read on the catalogue container, bounded to 2 seconds.</summary>
internal sealed class CosmosHealthCheck(CosmosContainers containers) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await containers.Catalog.ReadContainerAsync(cancellationToken: timeout.Token);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Cosmos DB is unreachable.", ex);
        }
    }
}

/// <summary>Periodically completes checkouts left Pending by a crash. Idempotent, so running on every replica is safe.</summary>
internal sealed class CheckoutReconcilerWorker(IServiceScopeFactory scopes, ILogger<CheckoutReconcilerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<CheckoutReconciler>().RunOnceAsync(TimeSpan.FromMinutes(1), stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Checkout reconciliation pass failed; will retry");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown: the host cancelled the worker.
        }
    }
}
