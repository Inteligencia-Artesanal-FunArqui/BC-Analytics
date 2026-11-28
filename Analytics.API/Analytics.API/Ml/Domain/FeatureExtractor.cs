namespace OsitoPolar.Analytics.Service.Ml.Domain;

/// <summary>Raw telemetry of one equipment window, one list per metric.</summary>
public sealed record TelemetryWindow(
    IReadOnlyList<SeriesPoint> Temperature, IReadOnlyList<SeriesPoint> Door,
    IReadOnlyList<SeriesPoint> Defrost, IReadOnlyList<SeriesPoint> Energy);

/// <summary>Turns a telemetry window into the risk model's input vector. All trends use real time.</summary>
public static class FeatureExtractor
{
    public static MaintenanceFeatures? Extract(TelemetryWindow w, DateTime from, DateTime to, double optimalMin, double optimalMax, double ageDays)
    {
        var temp = SeriesPrep.Resample(w.Temperature, from, to, SeriesPrep.DefaultStep, maxFillSteps: 8, minPoints: 288);
        if (!temp.Sufficient) return null;

        var values = temp.Values;
        var inRange = values.Count(v => v >= optimalMin && v <= optimalMax) * 100.0 / values.Length;
        var mean = values.Average();
        var std = Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / values.Length);
        var excursion = Math.Max(0, Math.Max(values.Max() - optimalMax, optimalMin - values.Min()));
        var days = Math.Max(1.0, (temp.End - temp.Start).TotalDays);

        var doorOpens = CountRisingEdges(w.Door) / days;
        var defrostAnomalies = LongDefrostRuns(w.Defrost);

        var slope = SeriesPrep.SlopePerHour(temp);
        var recentFrom = Math.Max(0, temp.Count - (int)(TimeSpan.FromHours(48) / temp.Step));
        var recent = SeriesPrep.SlopePerHour(temp, recentFrom);

        return new MaintenanceFeatures(
            (float)inRange, (float)std, (float)excursion, (float)doorOpens, defrostAnomalies,
            (float)slope, (float)recent, (float)EnergyTrendPct(w.Energy, from, to), (float)Math.Max(0, ageDays));
    }

    private static int CountRisingEdges(IReadOnlyList<SeriesPoint> flags)
    {
        var n = 0;
        var prev = false;
        foreach (var p in flags.OrderBy(p => p.Ts))
        {
            var on = p.Value >= 0.5;
            if (on && !prev) n++;
            prev = on;
        }
        return n;
    }

    /// <summary>Defrost runs that last more than 1.5x the median run (stuck / struggling defrost).</summary>
    private static int LongDefrostRuns(IReadOnlyList<SeriesPoint> flags)
    {
        var runs = new List<double>();
        DateTime? start = null;
        DateTime last = default;
        foreach (var p in flags.OrderBy(p => p.Ts))
        {
            if (p.Value >= 0.5) { start ??= p.Ts; last = p.Ts; }
            else if (start is { } s) { runs.Add((last - s).TotalMinutes + 5); start = null; }
        }
        if (runs.Count < 3) return 0;
        var median = runs.OrderBy(r => r).ElementAt(runs.Count / 2);
        return runs.Count(r => r > median * 1.5);
    }

    /// <summary>Mean energy of the last 2 days vs the first 2 days of the window, in percent.</summary>
    private static double EnergyTrendPct(IReadOnlyList<SeriesPoint> energy, DateTime from, DateTime to)
    {
        var early = energy.Where(p => p.Ts >= from && p.Ts < from.AddDays(2)).Select(p => p.Value).ToList();
        var late = energy.Where(p => p.Ts >= to.AddDays(-2) && p.Ts <= to).Select(p => p.Value).ToList();
        if (early.Count < 24 || late.Count < 24) return 0;
        var e = early.Average();
        return e < 1e-6 ? 0 : (late.Average() / e - 1) * 100;
    }
}
