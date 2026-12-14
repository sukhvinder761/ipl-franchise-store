namespace IPLStore.Application.Errors;

/// <summary>Application errors. The API maps each type to one HTTP status and a stable machine-readable code.</summary>
public abstract class StoreException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    public IDictionary<string, object?> Extensions { get; } = new Dictionary<string, object?>();
}

/// <summary>400: input is malformed or outside allowed bounds.</summary>
public sealed class RequestValidationException(IDictionary<string, string[]> errors)
    : StoreException("VALIDATION_FAILED", "One or more fields are invalid.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
    public static RequestValidationException For(string field, string message) => new(new Dictionary<string, string[]> { [field] = [message] });
}

/// <summary>404</summary>
public sealed class ResourceNotFoundException(string message) : StoreException("NOT_FOUND", message);

/// <summary>409: the request is valid but conflicts with current state (stock, price, idempotency key reuse).</summary>
public sealed class BusinessConflictException(string code, string message) : StoreException(code, message);

/// <summary>412: the If-Match version is stale.</summary>
public sealed class VersionMismatchException(string message) : StoreException("VERSION_MISMATCH", message);

/// <summary>428: a conditional request header is required but missing.</summary>
public sealed class VersionRequiredException(string message) : StoreException("VERSION_REQUIRED", message);

public static class ErrorCodes
{
    public const string InsufficientStock = "INSUFFICIENT_STOCK";
    public const string CartLineLimit = "CART_LINE_LIMIT";
    public const string CartEmpty = "CART_EMPTY";
    public const string CheckoutRejected = "CHECKOUT_REJECTED";
    public const string IdempotencyKeyReused = "IDEMPOTENCY_KEY_REUSED";
    public const string ProductUnavailable = "PRODUCT_UNAVAILABLE";
    public const string Contention = "HIGH_CONTENTION";
}
