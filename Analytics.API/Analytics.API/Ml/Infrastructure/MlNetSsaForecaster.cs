using Microsoft.ML;
using Microsoft.ML.Transforms.TimeSeries;
using OsitoPolar.Analytics.Service.Ml.Domain;

namespace OsitoPolar.Analytics.Service.Ml.Infrastructure;

public record SsaOptions
{
    /// <summary>Window = one season (24 h on a 15-minute grid).</summary>
    public int WindowSize { get; init; } = 96;
    /// <summary>History the model keeps in memory while fitting (5 days).</summary>
    public int SeriesLength { get; init; } = 480;
    /// <summary>Retained singular components; the daily cycle + defrost harmonics live in the first few.</summary>
    public int Rank { get; init; } = 10;
    /// <summary>Longest horizon a stored model can serve (72 h of 15-min steps).</summary>
    public int MaxHorizonSteps { get; init; } = 288;
    /// <summary>Holdout length used for evaluation (24 h).</summary>
    public int HoldoutSteps { get; init; } = 96;
    public int MinPoints { get; init; } = 288;
}

/// <summary>ML.NET Singular Spectrum Analysis forecaster with prediction intervals.</summary>
public sealed class MlNetSsaForecaster(SsaOptions? options = null) : ITemperatureForecaster
{
    private readonly SsaOptions _o = options ?? new SsaOptions();

    private sealed class Input { public float Value { get; set; } }
    private sealed class Output
    {
        public float[] Forecast { get; set; } = [];
        public float[] Lower { get; set; } = [];
        public float[] Upper { get; set; } = [];
    }

    private (MLContext ml, ITransformer model, DataViewSchema schema) Fit(float[] values, int horizon, float confidence)
    {
        var ml = new MLContext(seed: 1);
        var data = ml.Data.LoadFromEnumerable(values.Select(v => new Input { Value = v }));
        var window = Math.Min(_o.WindowSize, values.Length / 2 - 1);
        var seriesLength = Math.Clamp(_o.SeriesLength, window + 1, values.Length);
        var pipe = ml.Forecasting.ForecastBySsa(
            outputColumnName: nameof(Output.Forecast), inputColumnName: nameof(Input.Value),
            windowSize: window, seriesLength: seriesLength, trainSize: values.Length, horizon: horizon,
            rank: Math.Min(_o.Rank, window), maxRank: Math.Min(_o.Rank, window),
            confidenceLevel: confidence,
            confidenceLowerBoundColumn: nameof(Output.Lower), confidenceUpperBoundColumn: nameof(Output.Upper),
            variableHorizon: true);
        return (ml, pipe.Fit(data), data.Schema);
    }

    private static Output Predict(MLContext ml, ITransformer model, int horizon, float confidence)
    {
        using var engine = model.CreateTimeSeriesEngine<Input, Output>(ml);
        return engine.Predict(horizon, confidence);
    }

    private static float Conf(double c) => (float)Math.Clamp(c, 0.5, 0.99);

    public ForecastOutput Forecast(RegularSeries series, int horizonHours, double confidence)
    {
        if (!series.Sufficient || series.Count < _o.MinPoints)
            return ForecastOutput.Insufficient(series.Reason ?? $"need at least {_o.MinPoints} points");
        var steps = Math.Clamp((int)Math.Ceiling(horizonHours * 60 / series.Step.TotalMinutes), 1, _o.MaxHorizonSteps);
        var (ml, model, _) = Fit(series.Values, _o.MaxHorizonSteps, Conf(confidence));
        var o = Predict(ml, model, steps, Conf(confidence));
        return new ForecastOutput(ToPoints(o, series.End, series.Step, 1, steps), false);
    }

    public TrainedForecast Train(RegularSeries series)
    {
        if (!series.Sufficient || series.Count < _o.MinPoints)
            throw new InvalidOperationException(series.Reason ?? "insufficient data");

        var metrics = Evaluate(series);
        var (ml, model, schema) = Fit(series.Values, _o.MaxHorizonSteps, 0.95f);
        using var ms = new MemoryStream();
        ml.Model.Save(model, schema, ms);
        return new TrainedForecast(ms.ToArray(), series.End, series.Step, _o.MaxHorizonSteps, metrics);
    }

    public ForecastOutput? Forecast(TrainedForecast stored, DateTime from, int horizonHours, double confidence)
    {
        var step = stored.Step;
        var first = (int)Math.Floor((from - stored.TrainedThrough).TotalMinutes / step.TotalMinutes) + 1;
        first = Math.Max(first, 1);
        var count = (int)Math.Ceiling(horizonHours * 60 / step.TotalMinutes);
        var total = first - 1 + count;
        if (total > stored.MaxHorizonSteps) return null; // stale: caller refits
        var ml = new MLContext(seed: 1);
        using var ms = new MemoryStream(stored.Blob);
        var model = ml.Model.Load(ms, out _);
        var o = Predict(ml, model, total, Conf(confidence));
        return new ForecastOutput(ToPoints(o, stored.TrainedThrough, step, first, total), false);
    }

    private static List<ForecastPoint> ToPoints(Output o, DateTime anchor, TimeSpan step, int firstStep, int lastStep)
    {
        var list = new List<ForecastPoint>(lastStep - firstStep + 1);
        for (var k = firstStep; k <= lastStep && k <= o.Forecast.Length; k++)
        {
            var v = o.Forecast[k - 1];
            list.Add(new ForecastPoint(anchor + step * k, Math.Round(v, 3),
                Math.Round(Math.Min(o.Lower[k - 1], v), 3), Math.Round(Math.Max(o.Upper[k - 1], v), 3)));
        }
        return list;
    }

    /// <summary>Fit on all but the last 24 h, forecast them, compare to actuals and to a naive seasonal baseline.</summary>
    private Dictionary<string, double> Evaluate(RegularSeries s)
    {
        var h = Math.Min(_o.HoldoutSteps, s.Count / 4);
        var m = new Dictionary<string, double> { ["holdout_steps"] = h };
        var trainLen = s.Count - h;
        var season = Math.Min(_o.WindowSize, trainLen);
        if (h < 8 || trainLen < _o.WindowSize * 2) return m;

        var train = s.Values[..trainLen];
        var (ml, model, _) = Fit(train, Math.Max(h, 1), 0.95f);
        var f = Predict(ml, model, h, 0.95f);

        double aeM = 0, seM = 0, apeM = 0, aeB = 0, seB = 0, apeB = 0, cover = 0;
        var apeN = 0;
        for (var i = 0; i < h; i++)
        {
            var y = s.Values[trainLen + i];
            var yhat = f.Forecast[i];
            var naive = train[trainLen + i - season * ((i / season) + 1)];
            aeM += Math.Abs(y - yhat); seM += (y - yhat) * (y - yhat);
            aeB += Math.Abs(y - naive); seB += (y - naive) * (y - naive);
            if (Math.Abs(y) > 0.5) { apeM += Math.Abs((y - yhat) / y); apeB += Math.Abs((y - naive) / y); apeN++; }
            if (y >= f.Lower[i] && y <= f.Upper[i]) cover++;
        }
        m["mae"] = aeM / h; m["rmse"] = Math.Sqrt(seM / h); m["mape"] = apeN > 0 ? apeM / apeN : double.NaN;
        m["baseline_mae"] = aeB / h; m["baseline_rmse"] = Math.Sqrt(seB / h); m["baseline_mape"] = apeN > 0 ? apeB / apeN : double.NaN;
        m["interval_coverage"] = cover / h;
        return m.ToDictionary(k => k.Key, k => double.IsNaN(k.Value) ? 0 : Math.Round(k.Value, 4));
    }
}
