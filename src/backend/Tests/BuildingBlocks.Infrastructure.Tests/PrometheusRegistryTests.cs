using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using RetailCloud.BuildingBlocks.Application;

namespace RetailCloud.BuildingBlocks.Infrastructure.Tests;

/// <summary>US-008 / NFR-OBS-002: the Prometheus text of the platform's meters (names and labels are the contract of D11 §4.2).</summary>
public sealed class PrometheusRegistryTests
{
    private static string Lines(string text, string prefix) => string.Join('\n', text.Split('\n').Where(l => l.StartsWith(prefix, StringComparison.Ordinal)));

    [Fact]
    public void Counters_add_up_per_label_set_and_labels_are_sorted_and_escaped()
    {
        using var meter = new Meter("RetailCloud.Test.Counters");
        using var registry = new PrometheusRegistry();
        Counter<long> c = meter.CreateCounter<long>("rc_test_events_total", description: "events");
        c.Add(2, new KeyValuePair<string, object?>("result", "ok"), new KeyValuePair<string, object?>("code", ""));
        c.Add(3, new KeyValuePair<string, object?>("code", ""), new KeyValuePair<string, object?>("result", "ok"));
        c.Add(1, new KeyValuePair<string, object?>("result", "say \"hi\"\\"), new KeyValuePair<string, object?>("code", "x"));
        string text = registry.Render();
        Assert.Contains("# TYPE rc_test_events_total counter", text, StringComparison.Ordinal);
        Assert.Contains("rc_test_events_total{code=\"\",result=\"ok\"} 5", text, StringComparison.Ordinal);
        Assert.Contains("rc_test_events_total{code=\"x\",result=\"say \\\"hi\\\"\\\\\"} 1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_histogram_is_cumulative_with_sum_and_count()
    {
        using var meter = new Meter("RetailCloud.Test.Histograms");
        using var registry = new PrometheusRegistry();
        Histogram<double> h = meter.CreateHistogram<double>("rc_test_duration_seconds", "s");
        foreach (double v in new[] { 0.004, 0.2, 0.2, 3, 50 }) h.Record(v, new KeyValuePair<string, object?>("operation", "finalizeSale"));
        string text = registry.Render();
        Assert.Contains("# TYPE rc_test_duration_seconds histogram", text, StringComparison.Ordinal);
        Assert.Contains("rc_test_duration_seconds_bucket{operation=\"finalizeSale\",le=\"0.005\"} 1", text, StringComparison.Ordinal);
        Assert.Contains("rc_test_duration_seconds_bucket{operation=\"finalizeSale\",le=\"0.25\"} 3", text, StringComparison.Ordinal);
        Assert.Contains("rc_test_duration_seconds_bucket{operation=\"finalizeSale\",le=\"5\"} 4", text, StringComparison.Ordinal);
        Assert.Contains("rc_test_duration_seconds_bucket{operation=\"finalizeSale\",le=\"+Inf\"} 5", text, StringComparison.Ordinal);
        Assert.Contains("rc_test_duration_seconds_count{operation=\"finalizeSale\"} 5", text, StringComparison.Ordinal);
        Assert.Contains("rc_test_duration_seconds_sum{operation=\"finalizeSale\"} 53.4", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_observable_gauge_shows_its_current_value_and_a_series_that_vanished_is_gone()
    {
        using var meter = new Meter("RetailCloud.Test.Gauges");
        using var registry = new PrometheusRegistry();
        IReadOnlyList<(string Producer, long Dead)> rows = [("sales", 2), ("payments", 0)];
        meter.CreateObservableGauge("rc_test_dead", () => rows.Select(r => new Measurement<long>(r.Dead, new KeyValuePair<string, object?>("producer", r.Producer))));
        string first = registry.Render();
        Assert.Contains("rc_test_dead{producer=\"sales\"} 2", first, StringComparison.Ordinal);
        Assert.Contains("rc_test_dead{producer=\"payments\"} 0", first, StringComparison.Ordinal);
        rows = [("sales", 0)];
        string second = registry.Render();
        Assert.Contains("rc_test_dead{producer=\"sales\"} 0", second, StringComparison.Ordinal);
        Assert.DoesNotContain("payments", Lines(second, "rc_test_dead"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_series_of_one_metric_are_capped_and_the_drops_are_counted()
    {
        using var meter = new Meter("RetailCloud.Test.Cap");
        using var registry = new PrometheusRegistry();
        Counter<long> c = meter.CreateCounter<long>("rc_test_cap_total");
        for (int i = 0; i < PrometheusRegistry.MaxSeriesPerMetric + 25; i++) c.Add(1, new KeyValuePair<string, object?>("id", i));
        string text = registry.Render();
        Assert.Equal(PrometheusRegistry.MaxSeriesPerMetric, text.Split('\n').Count(l => l.StartsWith("rc_test_cap_total{", StringComparison.Ordinal)));
        Assert.Contains("rc_metrics_series_dropped_total 25", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_platforms_own_meters_are_exposed()
    {
        using var foreign = new Meter("Other.Library");
        using var registry = new PrometheusRegistry();
        foreign.CreateCounter<long>("foreign_total").Add(1);
        Assert.DoesNotContain("foreign_total", registry.Render(), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_oracle_is_reported_and_one_that_is_clean_again_goes_back_to_zero()
    {
        using var registry = new PrometheusRegistry();
        RcTelemetry.SetOracleViolations(["O-2", "O-3", "O-13"], ["O-13", "O-13"]);
        string text = registry.Render();
        Assert.Contains("rc_oracle_violations{oracle=\"O-13\"} 2", text, StringComparison.Ordinal);
        Assert.Contains("rc_oracle_violations{oracle=\"O-2\"} 0", text, StringComparison.Ordinal);
        RcTelemetry.SetOracleViolations(["O-2", "O-3", "O-13"], []);
        Assert.Contains("rc_oracle_violations{oracle=\"O-13\"} 0", registry.Render(), StringComparison.Ordinal);
    }
}

/// <summary>US-008: the Workers' own /metrics listener answers only the scraper that holds the token.</summary>
public sealed class MetricsServerTests
{
    [Fact]
    public async Task The_workers_listener_answers_with_the_token_and_with_nothing_else()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Observability:MetricsPort"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture), ["Observability:MetricsToken"] = "t0ken",
        }).Build();
        using var registry = new PrometheusRegistry();
        using var server = new MetricsServer(config, registry, Microsoft.Extensions.Logging.Abstractions.NullLogger<MetricsServer>.Instance);
        await server.StartAsync(CancellationToken.None);
        try
        {
            using var http = new HttpClient();
            string url = $"http://127.0.0.1:{port}/metrics";
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    await http.GetAsync(url);
                    break;
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(50);
                }
            }

            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync(url)).StatusCode);
            var ok = new HttpRequestMessage(HttpMethod.Get, url);
            ok.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "t0ken");
            HttpResponseMessage r = await http.SendAsync(ok);
            Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode);
            Assert.Contains("rc_metrics_series_dropped_total", await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }
}
