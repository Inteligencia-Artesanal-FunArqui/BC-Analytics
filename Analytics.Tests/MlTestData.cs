using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Synthetic;

namespace Analytics.Tests;

/// <summary>Deterministic simulator-backed series for ML tests (seeded; never random).</summary>
internal static class MlTestData
{
    public static readonly DateTime End = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    public static readonly TimeSpan Raw = TimeSpan.FromMinutes(5);

    public static List<SimReading> Readings(int id, EquipmentKind kind, int days, int seed, FaultSpec? fault = null, DateTime? end = null)
    {
        var e = end ?? End;
        return SeriesGenerator.Generate(new SimProfile(id, kind, fault), e.AddDays(-days), e, Raw, seed).ToList();
    }

    public static IEnumerable<SeriesPoint> Points(IEnumerable<SimReading> r, string metric) =>
        r.Where(x => x.Metric == metric).Select(x => new SeriesPoint(x.Timestamp, x.Value));

    public static RegularSeries Temperature(int id, EquipmentKind kind, int days, int seed, FaultSpec? fault = null)
    {
        var r = Readings(id, kind, days, seed, fault);
        return SeriesPrep.Resample(Points(r, "temperature"), End.AddDays(-days), End, SeriesPrep.DefaultStep);
    }
}
