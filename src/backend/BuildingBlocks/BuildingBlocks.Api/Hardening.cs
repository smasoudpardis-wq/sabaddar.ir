using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace RetailCloud.BuildingBlocks.Api;

/// <summary>
/// US-181 (NFR-SEC-004, NFR-SEC-007, NFR-SEC-008, TM-015): what every API response carries, who may call it from a browser, how much one caller may ask for
/// and how large a body may be. The API is reached by the BFFs server-side, so the defaults are the strict ones: no CORS, no framing, no caching.
/// </summary>
public static class Hardening
{
    /// <summary>One JSON body is at most 1 MiB (TM-015); the settlement import, which carries a CSV file inside its JSON, is given twice that.</summary>
    public const long MaxBodyBytes = 1_048_576;

    public const string CorsPolicy = "allowlist";

    public const long MaxImportBodyBytes = 2 * 1_048_576;

    public static string[] AllowedOrigins(IConfiguration configuration) =>
        (configuration["Cors:AllowedOrigins"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static int Setting(IConfiguration c, string key, int fallback) =>
        int.TryParse(c[key], NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v > 0 ? v : fallback;

    /// <summary>
    /// A ceiling on everything one caller can send, on top of the named limits of the guessable secrets: per signed-in user, per store (the tenant header) and per
    /// address, each a minute long. Health checks are exempt. The numbers are for abuse, not for normal use; they are settings so a load test or a big store can raise them.
    /// </summary>
    public static PartitionedRateLimiter<HttpContext> GlobalLimiter(IConfiguration configuration)
    {
        int perUser = Setting(configuration, "RateLimit:UserPerMinute", 1200), perTenant = Setting(configuration, "RateLimit:TenantPerMinute", 6000),
            perIp = Setting(configuration, "RateLimit:IpPerMinute", 3000);
        static FixedWindowRateLimiterOptions Window(int permits) => new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };
        static bool Exempt(HttpContext h) => h.Request.Path.StartsWithSegments("/health", StringComparison.Ordinal);
        return PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(h => Exempt(h) || h.User.FindFirst("sub")?.Value is not { Length: > 0 } sub
                ? RateLimitPartition.GetNoLimiter("-")
                : RateLimitPartition.GetFixedWindowLimiter("u|" + h.User.FindFirst("iss")?.Value + "|" + sub, _ => Window(perUser))),
            PartitionedRateLimiter.Create<HttpContext, string>(h => Exempt(h) || !h.Request.Headers.TryGetValue(RequestContextMiddleware.TenantHeader, out var tenant) || tenant.Count == 0
                ? RateLimitPartition.GetNoLimiter("-")
                : RateLimitPartition.GetFixedWindowLimiter("t|" + tenant[0], _ => Window(perTenant))),
            PartitionedRateLimiter.Create<HttpContext, string>(h => Exempt(h)
                ? RateLimitPartition.GetNoLimiter("-")
                : RateLimitPartition.GetFixedWindowLimiter("ip|" + ClientAddress.Of(h), _ => Window(perIp))));
    }
}

public sealed class SecurityHeadersMiddleware(RequestDelegate next, IHostEnvironment environment)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        // the body cap is set before anything reads the body; a longer body is refused by the server itself (413)
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = context.Request.Path.Value?.EndsWith("/settlements/imports", StringComparison.Ordinal) == true ? Hardening.MaxImportBodyBytes : Hardening.MaxBodyBytes;
        }

        context.Response.OnStarting(() =>
        {
            IHeaderDictionary h = context.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["X-Frame-Options"] = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";   // an API returns data, never a page
            h["Cross-Origin-Resource-Policy"] = "same-site";
            if (!h.ContainsKey("Cache-Control")) h["Cache-Control"] = "no-store";           // TM-003: nothing of a store or a customer is kept by a cache
            if (!environment.IsDevelopment()) h["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";   // NFR-SEC-004
            return Task.CompletedTask;
        });
        return next(context);
    }
}
