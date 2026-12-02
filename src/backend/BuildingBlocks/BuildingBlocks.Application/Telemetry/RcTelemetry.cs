using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace RetailCloud.BuildingBlocks.Application;

/// <summary>
/// US-008 / NFR-OBS-001..002: the platform's own metric and trace sources, named as D11 §4.2 fixes them (the names are a contract with the alert rules).
/// Everything here is plain System.Diagnostics, so any host can use it without a package.
/// </summary>
public static class RcTelemetry
{
    public const string MeterPrefix = "RetailCloud";

    public static readonly ActivitySource Source = new("RetailCloud");

    public static readonly Meter Meter = new("RetailCloud.Api");

    /// <summary>One sample per request: the D07 operation and the status class (never a tenant or a path with ids).</summary>
    public static readonly Histogram<double> HttpDuration = Meter.CreateHistogram<double>("rc_http_server_duration_seconds", "s", "Server-side duration of API requests");

    /// <summary>Every finalize: result ok, conflict (a 409 the cashier can resolve) or error, and the problem code.</summary>
    public static readonly Counter<long> Finalize = Meter.CreateCounter<long>("rc_finalize_total", description: "Sale finalizations by result and problem code");

    public static readonly Counter<long> OtpSent = Meter.CreateCounter<long>("rc_otp_sent_total", description: "Customer OTP requests by purpose and result");

    public static readonly Counter<long> RlsDenied = Meter.CreateCounter<long>("rc_db_rls_denied_total", description: "Statements the database refused for the application role (SQLSTATE 42501)");

    public static readonly Counter<long> CustomerLookupFailed = Meter.CreateCounter<long>("rc_customer_lookup_failed_total", description: "Customer lookups at the counter that found no member");

    private static IReadOnlyDictionary<string, long> _oracleViolations = new Dictionary<string, long>();

    static RcTelemetry()
    {
        Meter.CreateObservableGauge("rc_oracle_violations", () => _oracleViolations.Select(o => new Measurement<long>(o.Value, new KeyValuePair<string, object?>("oracle", o.Key))),
            description: "Findings of the last consistency-oracle run per oracle (any value above 0 is a Sev-1)");
    }

    /// <summary>The result of the latest oracle run replaces the previous one: an oracle that is clean again goes back to 0.</summary>
    public static void SetOracleViolations(IEnumerable<string> oraclesRun, IEnumerable<string> findings)
    {
        var counts = oraclesRun.Distinct().ToDictionary(o => o, _ => 0L);
        foreach (string f in findings) counts[f] = counts.GetValueOrDefault(f) + 1;
        _oracleViolations = counts;
    }

    public static KeyValuePair<string, object?> Tag(string key, string? value) => new(key, value ?? "");
}
