using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Infrastructure;
using OsitoPolar.Analytics.Service.Ml.Synthetic;
using Xunit;
using Xunit.Abstractions;

namespace Analytics.Tests;

public class AnomalyDetectorTests(ITestOutputHelper output)
{
    private static readonly MlNetAnomalyDetector Detector = new();
    private const int Days = 14;

    private static RegularSeries Inject(RegularSeries s, Dictionary<int, float> deltas)
    {
        var v = (float[])s.Values.Clone();
        foreach (var (i, d) in deltas) v[i] += d;
        return s with { Values = v };
    }

    /// <summary>Spike injection indices: deterministic, away from the start (model warm-up) and from each other.</summary>
    private static int[] SpikeIdx(int count, int n) =>
        Enumerable.Range(0, count).Select(k => n / 4 + k * ((n - n / 4 - 20) / count) + 7 * (k % 3)).ToArray();

    [Fact]
    public void InjectedSpikes_AreFound_WithUsefulPrecisionAndRecall()
    {
        int tp = 0, fp = 0, fn = 0;
        foreach (var (kind, seed) in new[] { (EquipmentKind.Freezer, 21), (EquipmentKind.Refrigerator, 22), (EquipmentKind.ColdRoom, 23) })
        {
            var s = MlTestData.Temperature(1, kind, Days, seed);
            var idx = SpikeIdx(8, s.Count);
            var injected = Inject(s, idx.ToDictionary(i => i, _ => 8f));
            var found = Detector.Detect(injected).Where(a => a.Kind == AnomalyKinds.Spike).ToList();
            var truth = idx.Select(i => injected.TimestampAt(i)).ToList();
            var matched = new HashSet<int>();
            foreach (var a in found)
            {
                var hit = truth.FindIndex(t => Math.Abs((a.Ts - t).TotalMinutes) <= 15);
                if (hit >= 0 && matched.Add(hit)) tp++; else if (hit < 0) fp++;
            }
            fn += truth.Count - matched.Count;
        }
        double p = tp / (double)Math.Max(1, tp + fp), r = tp / (double)Math.Max(1, tp + fn);
        output.WriteLine($"spikes: TP={tp} FP={fp} FN={fn} precision={p:F3} recall={r:F3}");
        Assert.True(r >= 0.8, $"recall {r}");
        Assert.True(p >= 0.6, $"precision {p}");
    }

    [Fact]
    public void InjectedLevelShift_IsReportedAsChangePoint_NearTheShift()
    {
        var s = MlTestData.Temperature(1, EquipmentKind.Freezer, Days, 31);
        var at = s.Count * 2 / 3;
        var shifted = Inject(s, Enumerable.Range(at, s.Count - at).ToDictionary(i => i, _ => 4f));
        var cps = Detector.Detect(shifted).Where(a => a.Kind == AnomalyKinds.ChangePoint).ToList();
        output.WriteLine("change points: " + string.Join(", ", cps.Select(c => $"{c.Ts:u} score={c.Score:F2}")));
        Assert.Contains(cps, c => Math.Abs((c.Ts - shifted.TimestampAt(at)).TotalHours) <= 12);
    }

    [Fact]
    public void SlowDrift_IsFlaggedAsDrift_AndHealthyUnitsAreNot()
    {
        var healthyFlags = new[] { 41, 42, 43 }.Select(seed =>
            Detector.Detect(MlTestData.Temperature(seed, EquipmentKind.Freezer, Days, seed)).Any(a => a.Kind == AnomalyKinds.Drift)).ToList();
        Assert.All(healthyFlags, f => Assert.False(f));

        var start = MlTestData.End.AddDays(-Days).AddDays(7);
        foreach (var (kind, seed) in new[] { (EquipmentKind.Freezer, 44), (EquipmentKind.Refrigerator, 45), (EquipmentKind.ColdRoom, 46) })
        {
            var s = MlTestData.Temperature(1, kind, Days, seed, new FaultSpec(start, 0.6));
            var drift = Detector.Detect(s).Where(a => a.Kind == AnomalyKinds.Drift).ToList();
            Assert.Single(drift);
            Assert.InRange((drift[0].Ts - start).TotalDays, -0.5, 3.0);
            Assert.NotEqual(Severities.Info, drift[0].Severity);
        }
    }

    [Fact]
    public void InsufficientSeries_YieldsNoAnomalies() =>
        Assert.Empty(Detector.Detect(RegularSeries.Insufficient(MlTestData.End, SeriesPrep.DefaultStep, "nope")));

    [Fact]
    public void DoorOpenRule_FlagsLongOpenings_IgnoresBlips()
    {
        var t0 = MlTestData.End.AddHours(-6);
        var flags = new List<SeriesPoint>();
        for (var m = 0; m < 360; m += 5)
        {
            var open = (m >= 60 && m < 85) || (m >= 200 && m < 205); // 25 min open, 5 min blip
            flags.Add(new SeriesPoint(t0.AddMinutes(m), open ? 1 : 0));
        }
        var found = DoorOpenRule.Detect(flags, minOpenMinutes: 10);
        var one = Assert.Single(found);
        Assert.Equal(AnomalyKinds.DoorOpen, one.Kind);
        Assert.Equal(t0.AddMinutes(60), one.Ts);
        Assert.True(one.Score >= 25);
        Assert.Equal(Severities.Warning, one.Severity);
    }
}
