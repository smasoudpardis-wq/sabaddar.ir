using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RetailCloud.BuildingBlocks.Application;

namespace RetailCloud.BuildingBlocks.Infrastructure;

public static class TelemetrySetup
{
    /// <summary>
    /// US-008 / NFR-OBS-001: OpenTelemetry traces from the request to the database (platform sources, outgoing HTTP, Npgsql), exported over OTLP when
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set (the Collector then does tail sampling: every error and finalize, 10 % of the rest — D11 §4.1).
    /// <c>Observability:TraceSampleRatio</c> thins traces at the source (default 1). Logs leave the process only with <c>Observability:ExportLogs=true</c> (they pass the PII scrubber first).
    /// </summary>
    public static IServiceCollection AddRetailCloudTelemetry(this IServiceCollection services, IConfiguration configuration, string serviceName, Action<TracerProviderBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        bool export = !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        double ratio = double.TryParse(configuration["Observability:TraceSampleRatio"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double r) ? Math.Clamp(r, 0, 1) : 1;
        services.AddOpenTelemetry()
            .ConfigureResource(res => res.AddService(serviceName, serviceVersion: typeof(TelemetrySetup).Assembly.GetName().Version?.ToString()))
            .WithTracing(t =>
            {
                t.AddSource(RcTelemetry.Source.Name, "Npgsql").AddHttpClientInstrumentation();
                t.SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(ratio)));
                configure?.Invoke(t);
                if (export) t.AddOtlpExporter();
            });
        if (export && string.Equals(configuration["Observability:ExportLogs"], "true", StringComparison.OrdinalIgnoreCase))
        {
            services.AddLogging(b => b.AddOpenTelemetry(o =>
            {
                o.IncludeFormattedMessage = true;
                o.AddOtlpExporter();
            }));
        }

        return services;
    }
}

/// <summary>
/// US-008: the Workers have no web server, so they expose <c>/metrics</c> through a small listener on <c>Observability:MetricsPort</c> (off when unset),
/// guarded by <c>Observability:MetricsToken</c> like the API's endpoint. Internal scrape network only (D11).
/// </summary>
public sealed partial class MetricsServer(IConfiguration configuration, PrometheusRegistry registry, ILogger<MetricsServer> logger) : BackgroundService
{
    [LoggerMessage(EventId = 5300, Level = LogLevel.Warning, Message = "metrics listener could not start on port {Port}")]
    private static partial void LogListenFailed(ILogger logger, Exception e, int port);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!int.TryParse(configuration["Observability:MetricsPort"], out int port) || port is < 1 or > 65535) return;
        string? token = configuration["Observability:MetricsToken"];
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://*:{port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException e)
        {
            LogListenFailed(logger, e, port);
            return;
        }

        using CancellationTokenRegistration stop = stoppingToken.Register(listener.Stop);
        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync();
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested || !listener.IsListening)
            {
                return;
            }

            bool ok = ctx.Request.Url?.AbsolutePath == "/metrics" && (string.IsNullOrEmpty(token) ||
                      CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(ctx.Request.Headers["Authorization"] ?? "")), SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + token))));
            byte[] body = ok ? Encoding.UTF8.GetBytes(registry.Render()) : [];
            ctx.Response.StatusCode = ok ? 200 : 404;
            ctx.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
            ctx.Response.ContentLength64 = body.Length;
            await ctx.Response.OutputStream.WriteAsync(body, stoppingToken);
            ctx.Response.Close();
        }
    }
}
