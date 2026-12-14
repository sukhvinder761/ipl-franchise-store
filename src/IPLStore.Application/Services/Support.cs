using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using IPLStore.Application.Contracts;
using IPLStore.Application.Errors;
using IPLStore.Domain.Entities;
using IPLStore.Domain.Rules;

namespace IPLStore.Application.Services;

/// <summary>Custom metrics and spans. Exported by OpenTelemetry (Azure Monitor or OTLP) when configured in the API.</summary>
public static class StoreTelemetry
{
    public const string Name = "IPLStore";
    public static readonly ActivitySource ActivitySource = new(Name);
    public static readonly Meter Meter = new(Name);
    public static readonly Counter<long> CheckoutsCommitted = Meter.CreateCounter<long>("store.checkout.committed");
    public static readonly Counter<long> CheckoutsRejected = Meter.CreateCounter<long>("store.checkout.rejected");
    public static readonly Counter<long> ConcurrencyRetries = Meter.CreateCounter<long>("store.concurrency.retries");
    public static readonly Counter<long> IdempotentReplays = Meter.CreateCounter<long>("store.idempotent.replays");

    /// <summary>Cosmos DB request units per storage operation. The basis for cost and capacity estimates (DESIGN.md §6).</summary>
    public static readonly Histogram<double> RequestCharge = Meter.CreateHistogram<double>("store.cosmos.request_charge", unit: "RU");

    public static void RecordCharge(string operation, double requestUnits) =>
        RequestCharge.Record(requestUnits, new KeyValuePair<string, object?>("operation", operation));
}

internal static partial class Guard
{
    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")] private static partial Regex ClientIdPattern();

    /// <summary>Client-generated ids (request ids, order ids) become part of document ids, so the alphabet is restricted.</summary>
    public static void ClientId(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || !ClientIdPattern().IsMatch(value))
            throw RequestValidationException.For(field, $"{field} must be 8-64 characters of letters, digits, '-' or '_' (a UUID is recommended).");
    }

    public static void ProductId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100 || value.Contains('/') || value.Contains('\\') || value.Contains('#') || value.Contains('?'))
            throw RequestValidationException.For("productId", "productId is invalid.");
    }

    public static void ContinuationToken(string? token)
    {
        if (token is { Length: > 4096 }) throw RequestValidationException.For("continuationToken", "continuationToken is too long.");
    }

    public static async Task Backoff(int attempt, CancellationToken ct)
    {
        StoreTelemetry.ConcurrencyRetries.Add(1);
        // Jittered linear backoff: spreads competing writers on a hot item instead of retrying in lockstep.
        await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(10, 50) * (attempt + 1)), ct);
    }

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal static class Mapping
{
    public static ProductView ToView(this Product p) => new(
        p.Id, p.Name, p.ProductType, p.Franchise, p.Description, p.Price, p.StockQuantity,
        p.IsLimitedEdition, p.ETag ?? "", StoreRules.StockStatus(p.StockQuantity));

    public static OrderView ToView(this Order o) => new(
        o.Id, o.CreatedAtUtc, o.Status,
        o.Items.Select(i => new OrderLineView(i.ProductId, i.ProductName, i.Franchise, i.UnitPrice, i.Quantity, i.LineTotal)).ToList(),
        o.Subtotal, o.ShippingFee, o.Total);

    public static AuditView ToView(this AuditRecord a) => new(a.Field, a.OldValue, a.NewValue, a.Reason, a.ChangedBy, a.CreatedAtUtc);
}
