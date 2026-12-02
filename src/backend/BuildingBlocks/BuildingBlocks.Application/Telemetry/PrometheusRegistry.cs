using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace RetailCloud.BuildingBlocks.Application;

/// <summary>
/// US-008: the Prometheus text exposition of every meter whose name starts with <c>RetailCloud</c>. Written here because the official exporter package is
/// pre-release only; it supports what the platform uses: counters, gauges (observable or not) and histograms with fixed second-scale buckets.
/// The number of series per metric is capped (cardinality control, D11 §4.1).
/// </summary>
public sealed class PrometheusRegistry : IDisposable
{
    public static readonly double[] Buckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10];

    public const int MaxSeriesPerMetric = 2000;

    private enum Kind
    {
        Counter,
        Gauge,
        Histogram,
    }

    private sealed class Series
    {
        public double Value;
        public long[] Counts = new long[Buckets.Length + 1];
        public long Count;
        public double Sum;
        public readonly object Lock = new();
    }

    private sealed class Family(Kind kind, string help)
    {
        public Kind Kind { get; } = kind;

        public string Help { get; } = help;

        public ConcurrentDictionary<string, Series> Series { get; } = new();
    }

    private readonly ConcurrentDictionary<string, Family> _families = new();
    private readonly MeterListener _listener = new();
    private long _dropped;
    private readonly object _render = new();

    public PrometheusRegistry()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name.StartsWith(RcTelemetry.MeterPrefix, StringComparison.Ordinal)) listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Record(i, v, tags));
        _listener.SetMeasurementEventCallback<int>((i, v, tags, _) => Record(i, v, tags));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Record(i, v, tags));
        _listener.Start();
    }

    private static Kind KindOf(Instrument i) => i switch
    {
        _ when i.GetType().Name.StartsWith("Histogram", StringComparison.Ordinal) => Kind.Histogram,
        _ when i.GetType().Name.StartsWith("Counter", StringComparison.Ordinal) => Kind.Counter,
        _ when i.GetType().Name.StartsWith("UpDownCounter", StringComparison.Ordinal) => Kind.Gauge,
        _ => Kind.Gauge,   // observable gauges and observable counters report their current (cumulative) value: exposed as it is
    };

    private static string Label(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length == 0) return "";
        var pairs = new List<(string K, string V)>(tags.Length);
        foreach (KeyValuePair<string, object?> t in tags) pairs.Add((Sanitize(t.Key), Convert.ToString(t.Value, CultureInfo.InvariantCulture) ?? ""));
        pairs.Sort((a, b) => string.CompareOrdinal(a.K, b.K));
        var sb = new StringBuilder();
        foreach ((string k, string v) in pairs)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append(k).Append("=\"").Append(v.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)).Append('"');
        }

        return sb.ToString();
    }

    private static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name) sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        return sb.ToString();
    }

    private void Record<T>(Instrument instrument, T measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        where T : struct
    {
        double value = Convert.ToDouble(measurement, CultureInfo.InvariantCulture);
        Kind kind = KindOf(instrument);
        Family family = _families.GetOrAdd(Sanitize(instrument.Name), _ => new Family(kind, instrument.Description ?? ""));
        string label = Label(tags);
        if (!family.Series.TryGetValue(label, out Series? series))
        {
            if (family.Series.Count >= MaxSeriesPerMetric)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            series = family.Series.GetOrAdd(label, _ => new Series());
        }

        lock (series.Lock)
        {
            switch (family.Kind)
            {
                case Kind.Counter:
                    series.Value += value;
                    break;
                case Kind.Gauge:
                    series.Value = value;
                    break;
                default:
                    int slot = Array.FindIndex(Buckets, b => value <= b);
                    series.Counts[slot < 0 ? Buckets.Length : slot]++;
                    series.Count++;
                    series.Sum += value;
                    break;
            }
        }
    }

    /// <summary>The exposition text of every metric now: observable instruments are read first, gauges that vanished are dropped.</summary>
    public string Render()
    {
        lock (_render) return RenderLocked();
    }

    private string RenderLocked()
    {
        foreach (Family f in _families.Values.Where(f => f.Kind == Kind.Gauge)) f.Series.Clear();
        _listener.RecordObservableInstruments();
        var sb = new StringBuilder();
        foreach ((string name, Family family) in _families.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (family.Help.Length > 0) sb.Append("# HELP ").Append(name).Append(' ').Append(family.Help.Replace("\n", " ", StringComparison.Ordinal)).Append('\n');
            sb.Append("# TYPE ").Append(name).Append(' ').Append(family.Kind switch { Kind.Counter => "counter", Kind.Histogram => "histogram", _ => "gauge" }).Append('\n');
            foreach ((string label, Series s) in family.Series.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                lock (s.Lock)
                {
                    if (family.Kind != Kind.Histogram)
                    {
                        sb.Append(name).Append(label.Length > 0 ? "{" + label + "}" : "").Append(' ').Append(s.Value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
                        continue;
                    }

                    string lead = label.Length > 0 ? label + "," : "";
                    long cumulative = 0;
                    for (int i = 0; i < Buckets.Length; i++)
                    {
                        cumulative += s.Counts[i];
                        sb.Append(name).Append("_bucket{").Append(lead).Append("le=\"").Append(Buckets[i].ToString("R", CultureInfo.InvariantCulture)).Append("\"} ").Append(cumulative.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    }

                    sb.Append(name).Append("_bucket{").Append(lead).Append("le=\"+Inf\"} ").Append(s.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    string suffix = label.Length > 0 ? "{" + label + "}" : "";
                    sb.Append(name).Append("_sum").Append(suffix).Append(' ').Append(s.Sum.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
                    sb.Append(name).Append("_count").Append(suffix).Append(' ').Append(s.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
            }
        }

        sb.Append("# TYPE rc_metrics_series_dropped_total counter\nrc_metrics_series_dropped_total ").Append(Interlocked.Read(ref _dropped).ToString(CultureInfo.InvariantCulture)).Append('\n');
        return sb.ToString();
    }

    public void Dispose() => _listener.Dispose();
}
