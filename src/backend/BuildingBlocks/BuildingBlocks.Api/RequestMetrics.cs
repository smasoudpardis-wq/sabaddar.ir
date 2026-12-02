using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using RetailCloud.BuildingBlocks.Application;

namespace RetailCloud.BuildingBlocks.Api;

/// <summary>US-008: maps a request (method and route pattern) to its D07 operationId, the label the SLO alerts are written against (D11 §4.2). Anything else is "other".</summary>
public static partial class OperationCatalog
{
    public const string Other = "other";

    private static readonly Lazy<Dictionary<string, string>> Map = new(Load);

    [GeneratedRegex("\\{[^}]*\\}")]
    private static partial Regex Param();

    private static string Key(string method, string path) => method.ToUpperInvariant() + " " + Param().Replace(path, "{}");

    private static Dictionary<string, string> Load()
    {
        using Stream? s = typeof(OperationCatalog).Assembly.GetManifestResourceStream("D07-operations.json");
        var map = new Dictionary<string, string>();
        if (s is null) return map;
        using JsonDocument doc = JsonDocument.Parse(s);
        foreach (JsonElement op in doc.RootElement.EnumerateArray())
        {
            map[Key(op.GetProperty("method").GetString()!, op.GetProperty("path").GetString()!)] = op.GetProperty("operationId").GetString()!;
        }

        return map;
    }

    public static string Resolve(string method, string? routePattern)
    {
        if (routePattern is null) return Other;
        string path = routePattern.StartsWith("/api/v1", StringComparison.Ordinal) ? routePattern["/api/v1".Length..] : routePattern;
        return Map.Value.GetValueOrDefault(Key(method, path), Other);
    }
}

/// <summary>US-008 / NFR-OBS-002: one duration sample per request (operation and status class), and the finalize counter by result and problem code.</summary>
public sealed class RequestMetricsMiddleware(RequestDelegate next)
{
    public const string ErrorCodeItem = "rc.error_code";

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        long start = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
        }
        finally
        {
            int status = context.Response.StatusCode;
            string operation = OperationCatalog.Resolve(context.Request.Method, (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText);
            if (operation != "other" || status >= 500)
            {
                RcTelemetry.HttpDuration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, RcTelemetry.Tag("operation", operation), RcTelemetry.Tag("status_class", (status / 100) + "xx"));
            }

            if (operation == "finalizeSale")
            {
                string code = context.Items[ErrorCodeItem] as string ?? "";
                RcTelemetry.Finalize.Add(1, RcTelemetry.Tag("result", status < 400 ? "ok" : status < 500 ? "conflict" : "error"), RcTelemetry.Tag("code", code));
            }
        }
    }
}

public static class MetricsEndpoint
{
    /// <summary>
    /// <c>GET /metrics</c>: the Prometheus text. Closed unless <c>Observability:MetricsToken</c> is set (then the scraper sends it as a bearer token); development is open.
    /// It is meant for the internal scrape network only (D11); the token is a second lock, not a reason to publish it.
    /// </summary>
    public static IEndpointRouteBuilder MapRetailCloudMetrics(this IEndpointRouteBuilder app, PrometheusRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/metrics", (HttpContext http) =>
        {
            string? token = http.RequestServices.GetService(typeof(IConfiguration)) is IConfiguration c ? c["Observability:MetricsToken"] : null;
            bool dev = http.RequestServices.GetService(typeof(IHostEnvironment)) is IHostEnvironment { EnvironmentName: "Development" };
            if (string.IsNullOrEmpty(token))
            {
                if (!dev) return Results.NotFound();
            }
            else
            {
                string presented = http.Request.Headers.Authorization.ToString();
                byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(presented)), b = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + token));
                if (!CryptographicOperations.FixedTimeEquals(a, b)) return Results.NotFound();   // not found, not forbidden: the endpoint does not announce itself
            }

            return Results.Text(registry.Render(), "text/plain; version=0.0.4; charset=utf-8");
        }).AllowAnonymous();
        return app;
    }
}
