using System.Net;
using TelemetrySimulator;
using OsitoPolar.Analytics.Service.Ml.Synthetic;
using Xunit;

namespace Analytics.Tests;

public class SimulatorTests
{
    private static readonly DateTime From = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(5);

    private static List<SimReading> Gen(EquipmentKind kind, int days, int seed = 7, FaultSpec? fault = null, int id = 1) =>
        SeriesGenerator.Generate(new SimProfile(id, kind, fault), From, From.AddDays(days), Step, seed).ToList();

    private static List<double> Temps(List<SimReading> r) => r.Where(x => x.Metric == "temperature").Select(x => x.Value).ToList();

    [Fact]
    public void SameSeed_IsDeterministic_DifferentSeed_Differs()
    {
        Assert.Equal(Gen(EquipmentKind.Freezer, 2), Gen(EquipmentKind.Freezer, 2));
        Assert.NotEqual(Temps(Gen(EquipmentKind.Freezer, 2, seed: 7)), Temps(Gen(EquipmentKind.Freezer, 2, seed: 8)));
    }

    [Theory]
    [InlineData(EquipmentKind.Freezer, -18)]
    [InlineData(EquipmentKind.Refrigerator, 4)]
    [InlineData(EquipmentKind.ColdRoom, 2)]
    public void Temperature_CentersOnSetpoint_AndStaysInPlausibleRange(EquipmentKind kind, double setpoint)
    {
        var t = Temps(Gen(kind, 3));
        Assert.InRange(t.Average(), setpoint - 1.5, setpoint + 1.5);
        Assert.InRange(t.Min(), setpoint - 4, setpoint);
        Assert.InRange(t.Max(), setpoint, setpoint + 12);
    }

    [Fact]
    public void Emits_AllMetrics_OnAStrictlyIncreasingUtcGrid()
    {
        var rows = Gen(EquipmentKind.Refrigerator, 1);
        Assert.Equal(["temperature", "energy", "door_open", "defrost"], rows.Take(4).Select(r => r.Metric));
        var times = rows.Select(r => r.Timestamp).Distinct().ToList();
        Assert.Equal(289, times.Count);
        Assert.All(times.Zip(times.Skip(1)), p => Assert.Equal(Step, p.Second - p.First));
        Assert.All(rows, r => Assert.Equal(DateTimeKind.Utc, r.Timestamp.Kind));
    }

    [Fact]
    public void Energy_IsNonNegative_AndFlagsAreBinary()
    {
        var rows = Gen(EquipmentKind.ColdRoom, 2);
        Assert.All(rows.Where(r => r.Metric == "energy"), r => Assert.True(r.Value >= 0));
        Assert.All(rows.Where(r => r.Metric is "door_open" or "defrost"), r => Assert.True(r.Value is 0 or 1));
    }

    [Fact]
    public void Compressor_ProducesSawtooth_Oscillation()
    {
        var t = Temps(Gen(EquipmentKind.Freezer, 1));
        var turns = 0;
        for (var i = 2; i < t.Count; i++)
            if ((t[i - 1] - t[i - 2]) * (t[i] - t[i - 1]) < 0) turns++;
        Assert.True(turns > 40, $"expected many direction changes, got {turns}");
    }

    [Fact]
    public void Defrost_RunsOnSchedule_AndDoorsSpike()
    {
        var rows = Gen(EquipmentKind.Freezer, 2);
        var defrost = rows.Where(r => r.Metric == "defrost").Select(r => r.Value).ToList();
        var starts = defrost.Zip(defrost.Skip(1)).Count(p => p.First == 0 && p.Second == 1);
        Assert.InRange(starts, 5, 7); // every 8h over 2 days
        Assert.Contains(rows, r => r.Metric == "door_open" && r.Value == 1);
    }

    [Fact]
    public void FaultInjection_IsDetectableAsDrift_NoFaultIsNot()
    {
        double Slope(List<SimReading> rows)
        {
            var daily = Temps(rows).Chunk(288).Where(c => c.Length == 288).Select(c => c.Average()).ToList();
            var x = Enumerable.Range(0, daily.Count).Select(i => (double)i).ToList();
            var mx = x.Average(); var my = daily.Average();
            return x.Zip(daily).Sum(p => (p.First - mx) * (p.Second - my)) / x.Sum(v => (v - mx) * (v - mx));
        }

        var healthy = Slope(Gen(EquipmentKind.Freezer, 10));
        var faulty = Slope(Gen(EquipmentKind.Freezer, 10, fault: new FaultSpec(From, 0.5)));
        Assert.InRange(Math.Abs(healthy), 0, 0.1);
        Assert.InRange(faulty, 0.4, 0.6);
    }

    [Fact]
    public void FaultOnlyAffectsTimeAfterItsStart()
    {
        var withFault = Temps(Gen(EquipmentKind.Freezer, 4, fault: new FaultSpec(From.AddDays(2), 1.0)));
        var healthy = Temps(Gen(EquipmentKind.Freezer, 4));
        var split = 288 * 2; // samples before the fault start
        Assert.Equal(healthy.Take(split), withFault.Take(split));
        Assert.True(withFault[^1] - healthy[^1] > 1.5);
    }

    [Fact]
    public void Options_ParseEquipmentAndFaultSpecs()
    {
        var o = SimOptions.Parse(["--equipment", "1:freezer,2:refrigerator:drift=0.4@3", "--days", "14", "--end", "2026-02-01T00:00:00Z", "--mode", "sql"]);
        Assert.Equal("sql", o.Mode);
        Assert.Equal(2, o.Profiles.Count);
        Assert.Null(o.Profiles[0].Fault);
        Assert.Equal(0.4, o.Profiles[1].Fault!.DriftPerDay);
        Assert.Equal(o.End.AddDays(-14).AddDays(3), o.Profiles[1].Fault!.Start);
    }

    [Theory]
    [InlineData("1:toaster")]
    [InlineData("x:freezer")]
    [InlineData("1:freezer:oops")]
    public void Options_RejectBadSpecs(string spec) =>
        Assert.Throws<ArgumentException>(() => SimOptions.ParseProfiles(spec, From));

    [Fact]
    public async Task Sql_And_Csv_Sinks_WriteRows()
    {
        var rows = Gen(EquipmentKind.Freezer, 1).Take(8).ToList();
        var sql = Path.GetTempFileName(); var csv = Path.GetTempFileName();
        try
        {
            Assert.Equal(8, await Sinks.WriteSqlAsync(rows, sql, chunk: 4));
            Assert.Equal(8, await Sinks.WriteCsvAsync(rows, csv));
            var text = await File.ReadAllTextAsync(sql);
            Assert.Equal(2, text.Split("INSERT IGNORE INTO telemetry_readings").Length - 1);
            Assert.Equal(9, (await File.ReadAllLinesAsync(csv)).Length);
        }
        finally { File.Delete(sql); File.Delete(csv); }
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<(string Path, string? Auth, int Items)> Calls = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            var items = System.Text.Json.JsonDocument.Parse(body).RootElement.GetArrayLength();
            Calls.Add((req.RequestUri!.AbsolutePath, req.Headers.Authorization?.ToString(), items));
            return new HttpResponseMessage(HttpStatusCode.Accepted)
            { Content = new StringContent($"{{\"accepted\":{items},\"duplicates\":0,\"rejected\":[]}}", System.Text.Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Post_SendsBatchesOf1000_WithBearerToken()
    {
        var stub = new Stub();
        var rows = Gen(EquipmentKind.Freezer, 3).Take(2500);
        var (accepted, _, _) = await Sinks.PostBatchesAsync(rows, "http://analytics.test", "tok", handler: stub);
        Assert.Equal(2500, accepted);
        Assert.Equal([1000, 1000, 500], stub.Calls.Select(c => c.Items));
        Assert.All(stub.Calls, c => { Assert.Equal("/api/v1/analytics/readings:batch", c.Path); Assert.Equal("Bearer tok", c.Auth); });
    }
}
