using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace IPLStore.Api.Infrastructure;

public static partial class Auth
{
    public const string ShopperPolicy = "shopper";
    public const string CatalogAdminPolicy = "catalog-admin";
    public const string CatalogAdminRole = "catalog.admin";
    public const string DevelopmentScheme = "DevHeaders";

    /// <summary>
    /// "Jwt" (default): bearer tokens from Microsoft Entra ID / Entra External ID, validated against Authority + Audience.
    /// "Development": trusts X-Demo-User / X-Demo-Roles headers so the walkthrough can switch shoppers. Refused outside
    /// Development and Testing, so it can never be switched on in a deployed environment by configuration alone.
    /// </summary>
    public static IServiceCollection AddStoreAuth(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        var mode = config["Auth:Mode"] ?? "Jwt";
        if (string.Equals(mode, "Development", StringComparison.OrdinalIgnoreCase))
        {
            if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
                throw new InvalidOperationException("Auth:Mode=Development is only allowed in the Development and Testing environments.");
            services.AddAuthentication(DevelopmentScheme).AddScheme<AuthenticationSchemeOptions, DevelopmentAuthHandler>(DevelopmentScheme, _ => { });
        }
        else
        {
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
            {
                o.Authority = config["Auth:Jwt:Authority"] ?? throw new InvalidOperationException("Auth:Jwt:Authority is required.");
                o.Audience = config["Auth:Jwt:Audience"] ?? throw new InvalidOperationException("Auth:Jwt:Audience is required.");
                o.MapInboundClaims = false; // keep "sub", "oid", "roles" as issued
                o.TokenValidationParameters.RoleClaimType = "roles";
                o.TokenValidationParameters.NameClaimType = "name";
            });
        }

        services.AddAuthorizationBuilder()
            .AddPolicy(ShopperPolicy, p => p.RequireAuthenticatedUser())
            .AddPolicy(CatalogAdminPolicy, p => p.RequireAuthenticatedUser().RequireRole(CatalogAdminRole));
        return services;
    }

    /// <summary>Stable user id: Entra "oid" (object id), else "sub". Never an email, so it is safe to log and to use in ids.</summary>
    public static string UserId(this ClaimsPrincipal user) =>
        user.FindFirstValue("oid") ?? user.FindFirstValue("sub") ?? throw new InvalidOperationException("Authenticated user has no subject claim.");

    [GeneratedRegex("^[a-z0-9-]{1,40}$")] internal static partial Regex DemoUserPattern();
}

internal sealed class DevelopmentAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var user = Request.Headers["X-Demo-User"].ToString().Trim().ToLowerInvariant();
        if (user.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
        if (!Auth.DemoUserPattern().IsMatch(user)) return Task.FromResult(AuthenticateResult.Fail("Invalid X-Demo-User."));

        var claims = new List<Claim> { new("sub", user), new("name", user) };
        claims.AddRange(Request.Headers["X-Demo-Roles"].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(r => new Claim("roles", r)));
        var identity = new ClaimsIdentity(claims, Auth.DevelopmentScheme, "name", "roles");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Auth.DevelopmentScheme)));
    }
}
