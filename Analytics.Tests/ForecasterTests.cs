using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Infrastructure;
using OsitoPolar.Analytics.Service.Ml.Synthetic;
using Xunit;
using Xunit.Abstractions;

namespace Analytics.Tests;

public class ForecasterTests(ITestOutputHelper output)
{
    private static readonly MlNetSsaForecaster Forecaster = new();

    [Fact]
    public void InsufficientSeries_ReturnsInsufficientData()
    {
        var s = RegularSeriesOf(50);
        var r = Forecaster.Forecast(s, 24, 0.9);
        Assert.True(r.InsufficientData);
        Assert.Empty(r.Points);
    }

    private static RegularSeries RegularSeriesOf(int n) =>
        new(MlTestData.End.AddHours(-n), SeriesPrep.DefaultStep, new float[n], true);

    [Fact]
    public void Forecast_ReturnsOrderedPoints_WithBandsAroundValue()
    {
        var s = MlTestData.Temperature(1, EquipmentKind.Freezer, 7, seed: 11);
        var r = Forecaster.Forecast(s, 24, 0.9);
        Assert.False(r.InsufficientData);
        Assert.Equal(96, r.Points.Count);
        Assert.Equal(s.End + s.Step, r.Points[0].Ts);
        Assert.All(r.Points, p => { Assert.True(p.Lower <= p.Value); Assert.True(p.Value <= p.Upper); });
        Assert.Equal(r.Points.Select(p => p.Ts).OrderBy(t => t), r.Points.Select(p => p.Ts));
    }

    [Fact]
    public void Forecast_IsDeterministic()
    {
        var s = MlTestData.Temperature(1, EquipmentKind.Freezer, 7, seed: 11);
        Assert.Equal(Forecaster.Forecast(s, 12, 0.9).Points, Forecaster.Forecast(s, 12, 0.9).Points);
    }

    [Theory]
    [InlineData(EquipmentKind.Freezer, 101)]
    [InlineData(EquipmentKind.Refrigerator, 102)]
    [InlineData(EquipmentKind.ColdRoom, 103)]
    public void Model_BeatsNaiveSeasonalBaseline_OnHoldoutTail(EquipmentKind kind, int seed)
    {
        var s = MlTestData.Temperature(1, kind, 10, seed);
        var m = Forecaster.Train(s).Metrics;
        output.WriteLine($"{kind} seed={seed}: " + string.Join(", ", m.Select(kv => $"{kv.Key}={kv.Value}")));
        Assert.True(m["mae"] <= m["baseline_mae"] * 1.05, $"MAE {m["mae"]} vs baseline {m["baseline_mae"]}");
        Assert.True(m["rmse"] < m["baseline_rmse"], $"RMSE {m["rmse"]} vs baseline {m["baseline_rmse"]}");
        Assert.True(m["mae"] < 1.5, $"MAE {m["mae"]} unreasonably large");
        Assert.True(m["interval_coverage"] >= 0.6, $"coverage {m["interval_coverage"]}");
    }

    [Fact]
    public void StoredModel_RoundTrips_AndServesFromLaterInstant()
    {
        var s = MlTestData.Temperature(1, EquipmentKind.Refrigerator, 7, seed: 12);
        var trained = Forecaster.Train(s);
        Assert.True(trained.Blob.Length is > 100 and < 2_000_000, $"blob {trained.Blob.Length} bytes");

        var fresh = Forecaster.Forecast(trained, s.End, 24, 0.9)!;
        Assert.Equal(96, fresh.Points.Count);
        Assert.Equal(s.End + s.Step, fresh.Points[0].Ts);

        var later = Forecaster.Forecast(trained, s.End.AddHours(6), 24, 0.9)!;   // model is 6 h stale
        Assert.Equal(96, later.Points.Count);
        Assert.True(later.Points[0].Ts > s.End.AddHours(6));

        Assert.Null(Forecaster.Forecast(trained, s.End.AddHours(60), 24, 0.9));    // beyond max horizon -> caller refits
    }

    [Fact]
    public void WiderConfidence_GivesWiderBands()
    {
        var s = MlTestData.Temperature(1, EquipmentKind.Freezer, 7, seed: 13);
        var t = Forecaster.Train(s);
        var narrow = Forecaster.Forecast(t, s.End, 6, 0.8)!.Points.Average(p => p.Upper - p.Lower);
        var wide = Forecaster.Forecast(t, s.End, 6, 0.99)!.Points.Average(p => p.Upper - p.Lower);
        Assert.True(wide > narrow);
    }
}
