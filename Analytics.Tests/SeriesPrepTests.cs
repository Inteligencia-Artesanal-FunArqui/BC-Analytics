using OsitoPolar.Analytics.Service.Ml.Domain;
using Xunit;

namespace Analytics.Tests;

public class SeriesPrepTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(15);

    private static IEnumerable<SeriesPoint> Every(int minutes, int count, Func<int, double> f, int skipFrom = -1, int skipTo = -1) =>
        Enumerable.Range(0, count).Where(i => !(i >= skipFrom && i < skipTo)).Select(i => new SeriesPoint(T0.AddMinutes(i * minutes), f(i)));

    [Fact]
    public void Resample_MeansWithinBins_OnRegularGrid()
    {
        var s = SeriesPrep.Resample(Every(5, 3 * 300, i => i / 3), T0, T0.AddMinutes(15 * 300), Step, minPoints: 10);
        Assert.True(s.Sufficient);
        Assert.Equal(300, s.Count);
        Assert.Equal(Step, s.Step);
        Assert.Equal(T0, s.Start);
        Assert.Equal(0.0, s.Values[0], 3);   // bins hold samples i/3 -> {0,0,0}; next {1,1,1}
        Assert.Equal(1.0, s.Values[1], 3);
    }

    [Fact]
    public void Resample_ForwardFillsShortGaps()
    {
        // drop 4 bins (< maxFill 8) in the middle
        var s = SeriesPrep.Resample(Every(15, 300, i => 10 + i, skipFrom: 100, skipTo: 104), T0, T0.AddMinutes(15 * 300), Step, minPoints: 10);
        Assert.True(s.Sufficient);
        Assert.Equal(300, s.Count);
        Assert.Equal(109, s.Values[100], 3);   // carried from index 99
        Assert.Equal(109, s.Values[103], 3);
        Assert.Equal(114, s.Values[104], 3);
    }

    [Fact]
    public void Resample_LongGap_KeepsOnlyTheMostRecentContiguousRun()
    {
        var s = SeriesPrep.Resample(Every(15, 300, i => i, skipFrom: 100, skipTo: 150), T0, T0.AddMinutes(15 * 300), Step, maxFillSteps: 8, minPoints: 10);
        Assert.True(s.Sufficient);
        Assert.Equal(150, s.Count);
        Assert.Equal(T0.AddMinutes(15 * 150), s.Start);
        Assert.Equal(150, s.Values[0], 3);
    }

    [Fact]
    public void Resample_TooLittleContiguousData_IsInsufficient()
    {
        var s = SeriesPrep.Resample(Every(15, 20, i => i), T0, T0.AddMinutes(15 * 300), Step, minPoints: 192);
        Assert.False(s.Sufficient);
        Assert.NotNull(s.Reason);
    }

    [Fact]
    public void Resample_DataEndedLongBeforeWindowEnd_IsInsufficient()
    {
        // 300 good bins, then 60 empty bins (15 h of silence) before the window end
        var s = SeriesPrep.Resample(Every(15, 300, i => i), T0, T0.AddMinutes(15 * 360), Step, maxFillSteps: 8, minPoints: 10);
        Assert.False(s.Sufficient);
        Assert.Contains("recent", s.Reason);
    }

    [Fact]
    public void Resample_NoData_IsInsufficient() =>
        Assert.False(SeriesPrep.Resample([], T0, T0.AddDays(2), Step).Sufficient);

    [Fact]
    public void Slope_UsesRealTime_NotSampleIndex()
    {
        // 1 degC per hour, but samples every 15 min and then every 45 min: index-based OLS would be wrong
        var pts = new List<SeriesPoint>();
        for (var h = 0.0; h < 5; h += 0.25) pts.Add(new SeriesPoint(T0.AddHours(h), h));
        for (var h = 5.0; h < 14; h += 0.75) pts.Add(new SeriesPoint(T0.AddHours(h), h));
        Assert.Equal(1.0, SeriesPrep.SlopePerHour(pts), 6);
    }

    [Fact]
    public void Slope_OfRegularSeries_IsPerHour()
    {
        var vals = Enumerable.Range(0, 100).Select(i => (float)(i * 0.25 * 0.5)).ToArray(); // 0.5 degC/h at 15-min steps
        var s = new RegularSeries(T0, Step, vals, true);
        Assert.Equal(0.5, SeriesPrep.SlopePerHour(s), 5);
    }
}
