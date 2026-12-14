using IPLStore.Application.Abstractions;
using IPLStore.Application.Contracts;
using IPLStore.Application.Errors;
using IPLStore.Domain.Entities;
using IPLStore.Domain.Rules;
using Microsoft.Extensions.Logging;

namespace IPLStore.Application.Services;

public sealed class CatalogService(ICatalogRepository catalog, TimeProvider clock, ILogger<CatalogService> logger)
{
    public const decimal MaxPrice = 1_000_000m;
    public const int MaxStock = 100_000;

    public async Task<PageView<ProductView>> ListAsync(ProductQuery query, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (query.Search is { Length: > 100 }) errors["search"] = ["search must be at most 100 characters."];
        if (!string.IsNullOrWhiteSpace(query.Type) && !ProductTypes.All.Contains(query.Type.Trim().ToLowerInvariant()))
            errors["type"] = [$"type must be one of: {string.Join(", ", ProductTypes.All)}."];
        if (query.Franchise is { Length: > 100 }) errors["franchise"] = ["franchise must be at most 100 characters."];
        if (query.PageSize is <= 0) errors["pageSize"] = ["pageSize must be positive."];
        if (errors.Count > 0) throw new RequestValidationException(errors);
        Guard.ContinuationToken(query.ContinuationToken);

        var size = StoreRules.ClampPageSize(query.PageSize);
        var filter = new ProductFilter(Normalize(query.Search), Normalize(query.Type)?.ToLowerInvariant(), Normalize(query.Franchise), query.InStockOnly);
        // The total count costs an extra query, so it is computed only for the first page.
        var page = await catalog.QueryProductsAsync(filter, size, query.ContinuationToken, includeTotal: query.ContinuationToken is null, ct);
        return new PageView<ProductView>(page.Items.Select(p => p.ToView()).ToList(), page.ContinuationToken, size, page.TotalCount);
    }

    public async Task<ProductView> GetAsync(string id, CancellationToken ct)
    {
        Guard.ProductId(id);
        var product = await catalog.GetProductAsync(id, ct);
        return product is { IsActive: true } ? product.ToView() : throw new ResourceNotFoundException($"Product '{id}' was not found.");
    }

    /// <summary>Admin price/stock change. Optimistic concurrency: the caller must send the version it read (If-Match).</summary>
    public async Task<ProductView> UpdateAsync(string id, ProductUpdateRequest request, string? ifMatch, string actor, CancellationToken ct)
    {
        Guard.ProductId(id);
        if (string.IsNullOrWhiteSpace(ifMatch)) throw new VersionRequiredException("Send the product version you edited in the If-Match header.");
        var errors = new Dictionary<string, string[]>();
        if (request.Price <= 0 || request.Price > MaxPrice || !StoreRules.IsValidPrice(request.Price))
            errors["price"] = [$"price must be greater than 0, at most {MaxPrice}, with at most two decimal places."];
        if (request.StockQuantity is < 0 or > MaxStock) errors["stockQuantity"] = [$"stockQuantity must be between 0 and {MaxStock}."];
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length is < 3 or > 200)
            errors["reason"] = ["reason must be 3-200 characters (it is recorded in the audit trail)."];
        if (errors.Count > 0) throw new RequestValidationException(errors);

        var current = await catalog.GetProductAsync(id, ct) ?? throw new ResourceNotFoundException($"Product '{id}' was not found.");
        if (!string.Equals(current.ETag, ifMatch, StringComparison.Ordinal))
            throw new VersionMismatchException("The product was changed by someone else. Reload it and apply your change again.");
        if (current.Price == request.Price && current.StockQuantity == request.StockQuantity) return current.ToView();

        var now = clock.GetUtcNow();
        var audits = new List<AuditRecord>();
        if (current.Price != request.Price)
            audits.Add(Audit(current, "price", current.Price.ToString("0.00"), request.Price.ToString("0.00"), request.Reason.Trim(), actor, now));
        if (current.StockQuantity != request.StockQuantity)
            audits.Add(Audit(current, "stockQuantity", current.StockQuantity.ToString(), request.StockQuantity.ToString(), request.Reason.Trim(), actor, now));

        var updated = current.Clone();
        updated.Price = request.Price;
        updated.StockQuantity = request.StockQuantity;
        updated.UpdatedAtUtc = now;
        updated.ETag = null;
        try
        {
            // The read-then-compare above gives a fast, clear error; this conditional write is the actual guarantee.
            var saved = await catalog.UpdateProductAsync(updated, ifMatch, audits, ct);
            logger.LogInformation("Product {ProductId} updated by {Actor}: {Fields}", id, actor, string.Join(",", audits.Select(a => a.Field)));
            return saved.ToView();
        }
        catch (ConcurrencyException)
        {
            throw new VersionMismatchException("The product was changed by someone else. Reload it and apply your change again.");
        }
    }

    public async Task<PageView<AuditView>> AuditAsync(string id, int? pageSize, string? continuationToken, CancellationToken ct)
    {
        Guard.ProductId(id);
        Guard.ContinuationToken(continuationToken);
        var size = StoreRules.ClampPageSize(pageSize);
        var page = await catalog.GetAuditAsync(id, size, continuationToken, ct);
        return new PageView<AuditView>(page.Items.Select(a => a.ToView()).ToList(), page.ContinuationToken, size, null);
    }

    private static AuditRecord Audit(Product p, string field, string oldValue, string newValue, string reason, string actor, DateTimeOffset now) => new()
    {
        StoreId = p.StoreId, EntityId = p.Id, Field = field, OldValue = oldValue, NewValue = newValue,
        Reason = reason, ChangedBy = actor, CreatedAtUtc = now, UpdatedAtUtc = now
    };

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
