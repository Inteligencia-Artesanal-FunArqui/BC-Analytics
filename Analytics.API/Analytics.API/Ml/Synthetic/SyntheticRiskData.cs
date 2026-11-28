using OsitoPolar.Analytics.Service.Ml.Domain;

namespace OsitoPolar.Analytics.Service.Ml.Synthetic;

public sealed record RiskSample(MaintenanceFeatures Features, bool Label);

/// <summary>
/// Labelled training data from the deterministic simulator with fault injection.
/// NOT real data: label = "a failure (drift reaching +3 degC) occurs within the next 7 days" for units whose degradation
/// has already started. Replace/augment with real work-order labels as they accumulate.
/// </summary>
public static class SyntheticRiskData
{
    public const int LabelWindowDays = 7;
    private const int HistoryDays = 7, TotalDays = 35;
    private const double FailureRiseDegC = 3.0;
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Even units are healthy, odd units degrade. Deterministic for a (units, seedBase) pair.</summary>
    public static List<RiskSample> Generate(int units, int seedBase)
    {
        var samples = new List<RiskSample>();
        for (var u = 0; u < units; u++)
        {
            var rnd = new Random(unchecked(seedBase * 7919 + u));
            var kind = (EquipmentKind)(u % 3);
            var setpoint = SeriesGenerator.Setpoint(kind);
            var age = 100 + rnd.NextDouble() * 2400;
            var faulty = u % 2 == 1;
            var drift = 0.25 + rnd.NextDouble() * 0.75;
            var startDay = 8 + rnd.NextDouble() * 14;
            var failureDay = startDay + FailureRiseDegC / drift;
            FaultSpec? fault = faulty ? new FaultSpec(Origin.AddDays(startDay), drift) : null;

            var all = SeriesGenerator.Generate(new SimProfile(1000 + u, kind, fault), Origin, Origin.AddDays(TotalDays),
                TimeSpan.FromMinutes(5), seedBase + u).ToList();
            var byMetric = all.GroupBy(r => r.Metric).ToDictionary(g => g.Key,
                g => g.Select(r => new SeriesPoint(r.Timestamp, r.Value)).ToList());

            for (var t = HistoryDays; t <= TotalDays; t += 2)
            {
                if (faulty && t >= failureDay) break;                      // already failed
                var label = faulty && failureDay - t <= LabelWindowDays;
                if (label && t < startDay) continue;                       // failure imminent but no symptom yet: unlearnable, drop
                var to = Origin.AddDays(t);
                var from = to.AddDays(-HistoryDays);
                var w = new TelemetryWindow(Slice(byMetric["temperature"], from, to), Slice(byMetric["door_open"], from, to),
                    Slice(byMetric["defrost"], from, to), Slice(byMetric["energy"], from, to));
                var f = FeatureExtractor.Extract(w, from, to, setpoint - 3, setpoint + 3, age);
                if (f != null) samples.Add(new RiskSample(f, label));
            }
        }
        return samples;
    }

    private static List<SeriesPoint> Slice(List<SeriesPoint> pts, DateTime from, DateTime to) =>
        pts.Where(p => p.Ts >= from && p.Ts <= to).ToList();
}
