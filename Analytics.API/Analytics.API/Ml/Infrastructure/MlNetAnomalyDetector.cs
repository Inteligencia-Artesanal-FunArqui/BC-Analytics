using Microsoft.ML;
using Microsoft.ML.TimeSeries;
using Microsoft.ML.Transforms.TimeSeries;
using OsitoPolar.Analytics.Service.Ml.Domain;

namespace OsitoPolar.Analytics.Service.Ml.Infrastructure;

public record AnomalyOptions
{
    public int MinPoints { get; init; } = 288;
    /// <summary>SR-CNN spike sensitivity (0-100) and score threshold.</summary>
    public double SpikeSensitivity { get; init; } = 90;
    public double SpikeThreshold { get; init; } = 0.35;
    /// <summary>Spike must deviate this many degC from the expected value to be reported.</summary>
    public double MinSpikeDeviation { get; init; } = 2.5;
    public int PeriodSteps { get; init; } = 96;
    /// <summary>Drift: rise of the 24h mean above the baseline (degC) and minimum slope (degC/day).</summary>
    public double DriftMinRise { get; init; } = 1.0;
    public double DriftMinSlopePerDay { get; init; } = 0.25;
}

/// <summary>
/// Temperature anomalies on a regular grid:
/// spike = ML.NET SR-CNN (spectral residual) deviation from expected; change_point = ML.NET SSA change-point detector on
/// hourly means; drift = slope of the 24 h moving mean against a baseline (ramp the first two methods are blind to).
/// </summary>
public sealed class MlNetAnomalyDetector(AnomalyOptions? options = null) : IAnomalyDetector
{
    private readonly AnomalyOptions _o = options ?? new AnomalyOptions();

    private sealed class Input { public float Value { get; set; } }
    private sealed class InputD { public double Value { get; set; } }

    public IReadOnlyList<DetectedAnomaly> Detect(RegularSeries series)
    {
        if (!series.Sufficient || series.Count < _o.MinPoints) return [];
        var result = new List<DetectedAnomaly>();
        result.AddRange(Spikes(series));
        result.AddRange(ChangePoints(series));
        result.AddRange(Drift(series));
        return result.OrderBy(a => a.Ts).ThenBy(a => a.Kind, StringComparer.Ordinal).ToList();
    }

    private List<DetectedAnomaly> Spikes(RegularSeries s)
    {
        var ml = new MLContext(seed: 1);
        var data = ml.Data.LoadFromEnumerable(s.Values.Select(v => new InputD { Value = v }));
        var options = new SrCnnEntireAnomalyDetectorOptions
        {
            Threshold = _o.SpikeThreshold,
            Sensitivity = _o.SpikeSensitivity,
            DetectMode = SrCnnDetectMode.AnomalyAndExpectedValue,
            BatchSize = -1, // whole series in one batch: a trailing short batch is silently not scored
            Period = _o.PeriodSteps
        };
        var scored = ml.AnomalyDetection.DetectEntireAnomalyBySrCnn(data, "Out", nameof(InputD.Value), options);
        var rows = ml.Data.CreateEnumerable<SrOut>(scored, reuseRowObject: false).ToList();

        var list = new List<DetectedAnomaly>();
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i].Out;
            if (r is not { Length: >= 4 } || r[0] < 0.5) continue;
            var dev = Math.Abs(s.Values[i] - r[3]);
            if (dev < _o.MinSpikeDeviation) continue;
            var sev = dev >= 6 ? Severities.Critical : dev >= 4 ? Severities.Warning : Severities.Info;
            list.Add(new DetectedAnomaly(s.TimestampAt(i), AnomalyKinds.Spike, Math.Round(dev, 3), sev));
        }
        return Merge(list, TimeSpan.FromMinutes(45));
    }

    private sealed class SrOut { [Microsoft.ML.Data.VectorType] public double[] Out { get; set; } = []; }
    private sealed class CpOut { [Microsoft.ML.Data.VectorType(4)] public double[] Out { get; set; } = []; }

    private List<DetectedAnomaly> ChangePoints(RegularSeries s)
    {
        // hourly means: change points are hours-to-days phenomena and the SSA window stays small
        var perHour = Math.Max(1, (int)(TimeSpan.FromHours(1) / s.Step));
        var hours = s.Count / perHour;
        if (hours < 24 * 4) return [];
        var hourly = new float[hours];
        for (var h = 0; h < hours; h++)
        {
            double sum = 0;
            for (var k = 0; k < perHour; k++) sum += s.Values[h * perHour + k];
            hourly[h] = (float)(sum / perHour);
        }

        var ml = new MLContext(seed: 1);
        var data = ml.Data.LoadFromEnumerable(hourly.Select(v => new Input { Value = v }));
        var training = Math.Min(24 * 4, hours / 2);
        var pipe = ml.Transforms.DetectChangePointBySsa("Out", nameof(Input.Value), confidence: 97.5,
            changeHistoryLength: 8, trainingWindowSize: training, seasonalityWindowSize: 24,
            errorFunction: ErrorFunction.SignedDifference, martingale: MartingaleType.Power);
        var scored = pipe.Fit(data).Transform(data);
        var rows = ml.Data.CreateEnumerable<CpOut>(scored, reuseRowObject: false).ToList();

        var list = new List<DetectedAnomaly>();
        for (var h = 0; h < rows.Count; h++)
        {
            var r = rows[h].Out;
            if (r.Length < 2 || r[0] < 0.5) continue;
            list.Add(new DetectedAnomaly(s.TimestampAt(h * perHour), AnomalyKinds.ChangePoint, Math.Round(r[1], 3), Severities.Warning));
        }
        return Merge(list, TimeSpan.FromHours(12));
    }

    private List<DetectedAnomaly> Drift(RegularSeries s)
    {
        var day = (int)(TimeSpan.FromDays(1) / s.Step);
        if (s.Count < day * 4) return [];

        // 24 h trailing mean removes the daily cycle, defrost and compressor saw
        var mean = new double[s.Count - day + 1];
        double run = 0;
        for (var i = 0; i < day; i++) run += s.Values[i];
        mean[0] = run / day;
        for (var i = day; i < s.Count; i++) { run += s.Values[i] - s.Values[i - day]; mean[i - day + 1] = run / day; }

        var baseLen = Math.Min(mean.Length / 3, day * 2);
        var baseline = mean.Take(baseLen).Average();
        var stepsPerDay = day;
        // recent slope over the last 3 days of the smoothed series (units per day, real time)
        var tail = Math.Min(mean.Length, day * 3);
        var recent = new List<SeriesPoint>(tail);
        for (var i = mean.Length - tail; i < mean.Length; i++)
            recent.Add(new SeriesPoint(s.TimestampAt(i + day - 1), mean[i]));
        var slopePerDay = SeriesPrep.SlopePerHour(recent) * 24;
        var rise = mean[^1] - baseline;
        if (rise < _o.DriftMinRise || slopePerDay < _o.DriftMinSlopePerDay) return [];

        // onset: last time the smoothed mean was still within 0.3 degC of baseline
        var onsetIdx = 0;
        for (var i = mean.Length - 1; i >= 0; i--)
            if (mean[i] - baseline <= 0.3) { onsetIdx = i; break; }
        var ts = s.TimestampAt(onsetIdx + day - 1);
        var sev = rise >= 3 ? Severities.Critical : Severities.Warning;
        return [new DetectedAnomaly(ts, AnomalyKinds.Drift, Math.Round(slopePerDay, 3), sev)];
    }

    /// <summary>Collapses detections closer than <paramref name="gap"/> keeping the strongest.</summary>
    private static List<DetectedAnomaly> Merge(List<DetectedAnomaly> sorted, TimeSpan gap)
    {
        var merged = new List<DetectedAnomaly>();
        foreach (var a in sorted)
        {
            if (merged.Count > 0 && a.Ts - merged[^1].Ts <= gap)
            {
                if (a.Score > merged[^1].Score) merged[^1] = a with { Ts = merged[^1].Ts };
                continue;
            }
            merged.Add(a);
        }
        return merged;
    }
}

/// <summary>Rule kept alongside the ML detectors: the door flag stayed open longer than a threshold.</summary>
public static class DoorOpenRule
{
    public static IReadOnlyList<DetectedAnomaly> Detect(IEnumerable<SeriesPoint> doorFlags, double minOpenMinutes = 10)
    {
        var list = new List<DetectedAnomaly>();
        DateTime? openedAt = null;
        DateTime last = default;
        foreach (var p in doorFlags.OrderBy(p => p.Ts))
        {
            if (p.Value >= 0.5)
            {
                openedAt ??= p.Ts;
                last = p.Ts;
            }
            else if (openedAt is { } start)
            {
                Close(list, start, p.Ts, minOpenMinutes);
                openedAt = null;
            }
        }
        if (openedAt is { } s0) Close(list, s0, last, minOpenMinutes);
        return list;
    }

    private static void Close(List<DetectedAnomaly> list, DateTime start, DateTime end, double minMinutes)
    {
        var minutes = (end - start).TotalMinutes;
        if (minutes < minMinutes) return;
        var sev = minutes >= 60 ? Severities.Critical : Severities.Warning;
        list.Add(new DetectedAnomaly(start, AnomalyKinds.DoorOpen, Math.Round(minutes, 1), sev));
    }
}
