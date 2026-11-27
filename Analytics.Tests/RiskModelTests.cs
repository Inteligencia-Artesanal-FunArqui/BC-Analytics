using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Infrastructure;
using OsitoPolar.Analytics.Service.Ml.Synthetic;
using Xunit;
using Xunit.Abstractions;

namespace Analytics.Tests;

public class FeatureExtractorTests
{
    private static readonly DateTime Now = MlTestData.End;

    private static MaintenanceFeatures? Extract(List<SimReading> r, int days, double min = -21, double max = -15, double ageDays = 400) =>
        FeatureExtractor.Extract(new TelemetryWindow(
            MlTestData.Points(r, "temperature").ToList(), MlTestData.Points(r, "door_open").ToList(),
            MlTestData.Points(r, "defrost").ToList(), MlTestData.Points(r, "energy").ToList()),
            Now.AddDays(-days), Now, min, max, ageDays);

    [Fact]
    public void HealthyFreezer_HasHighTimeInRange_NoTrend_AndDoorActivity()
    {
        var f = Extract(MlTestData.Readings(1, EquipmentKind.Freezer, 7, 51), 7)!;
        Assert.InRange(f.TimeInRangePct, 85, 100);
        Assert.InRange(f.TrendSlopePerHour, -0.01, 0.01);
        Assert.InRange(f.DoorOpensPerDay, 1, 40);
        Assert.Equal(400, f.AgeDays);
        Assert.InRange(f.EnergyTrendPct, -15, 15);
    }

    [Fact]
    public void DriftingFreezer_ShowsPositiveSlopePerHour_AndWorseRange()
    {
        var fault = new FaultSpec(Now.AddDays(-5), 0.8);
        var healthy = Extract(MlTestData.Readings(1, EquipmentKind.Freezer, 7, 52), 7)!;
        var drift = Extract(MlTestData.Readings(1, EquipmentKind.Freezer, 7, 52, fault), 7)!;
        Assert.InRange(drift.RecentSlopePerHour, 0.8 / 24 * 0.6, 0.8 / 24 * 1.6);   // ~0.033 C/h on real time; 48 h OLS carries daily-cycle noise
        Assert.True(drift.TimeInRangePct < healthy.TimeInRangePct - 10);
        Assert.True(drift.MaxExcursion > healthy.MaxExcursion);
        Assert.True(drift.EnergyTrendPct > healthy.EnergyTrendPct);
    }

    [Fact]
    public void TooLittleTemperatureData_ReturnsNull()
    {
        var r = MlTestData.Readings(1, EquipmentKind.Freezer, 1, 53).Take(40).ToList();
        Assert.Null(Extract(r, 7));
    }
}

public class RuleBasedRiskTests
{
    private static MaintenanceFeatures F(float tir = 95, float std = 0.8f, float slope = 0, float age = 300) =>
        new(tir, std, 0, 5, 0, slope, slope, 0, age);

    [Fact]
    public void HealthyEquipment_IsLowRisk()
    {
        var p = new RuleBasedMaintenanceRiskModel().Predict(F());
        Assert.Equal(RiskLevels.Low, p.RiskLevel);
        Assert.InRange(p.RiskScore, 0, 0.25);
        Assert.Equal("rule_based", p.ModelKind);
    }

    [Fact]
    public void StressedOldEquipment_IsHighOrCritical_WithFactors()
    {
        var p = new RuleBasedMaintenanceRiskModel().Predict(F(tir: 40, std: 3.5f, slope: 0.05f, age: 2300));
        Assert.True(p.RiskLevel is RiskLevels.High or RiskLevels.Critical);
        Assert.NotEmpty(p.TopFactors);
        Assert.Contains(p.TopFactors, f => f.Feature == nameof(MaintenanceFeatures.TempStd));
        Assert.Equal(RiskLevels.ActionFor(p.RiskLevel), p.RecommendedAction);
    }
}

public class MlRiskModelTests(ITestOutputHelper output)
{
    // Trained once for the class: seeds are fixed, so metrics are reproducible.
    private static readonly Lazy<(TrainedRiskModel model, RiskTrainingResult result)> Trained = new(() =>
    {
        var trainer = new MaintenanceRiskTrainer();
        var train = SyntheticRiskData.Generate(units: 80, seedBase: 1000);
        var test = SyntheticRiskData.Generate(units: 40, seedBase: 9000);
        var result = trainer.Train(train, test);
        return (result.Model, result);
    });

    [Fact]
    public void HoldoutMetrics_MeetThresholds_OnSyntheticFaultInjection()
    {
        var m = Trained.Value.result.Metrics;
        output.WriteLine(string.Join(", ", m.Select(kv => $"{kv.Key}={kv.Value}")));
        output.WriteLine($"peak working set so far: {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB (test host, incl. synthetic generation + FastTree)");
        Assert.True(m["auc"] >= 0.90, $"AUC {m["auc"]}");
        Assert.True(m["f1"] >= 0.70, $"F1 {m["f1"]}");
        Assert.True(m["train_samples"] > 500);
    }

    [Fact]
    public void FaultingUnit_ScoresAboveHealthyUnit_AndExplainsWhy()
    {
        var model = new MlNetMaintenanceRiskModel(Trained.Value.model, version: 1);
        var now = MlTestData.End;
        MaintenanceFeatures Feat(FaultSpec? fault, int seed)
        {
            var r = MlTestData.Readings(7, EquipmentKind.Freezer, 7, seed, fault);
            return FeatureExtractor.Extract(new TelemetryWindow(MlTestData.Points(r, "temperature").ToList(),
                MlTestData.Points(r, "door_open").ToList(), MlTestData.Points(r, "defrost").ToList(),
                MlTestData.Points(r, "energy").ToList()), now.AddDays(-7), now, -21, -15, 500)!;
        }
        var healthy = model.Predict(Feat(null, 61));
        var faulting = model.Predict(Feat(new FaultSpec(now.AddDays(-4), 0.9), 62));
        output.WriteLine($"healthy={healthy.RiskScore:F3} faulting={faulting.RiskScore:F3} factors={string.Join(",", faulting.TopFactors.Select(f => f.Feature))}");
        Assert.True(healthy.RiskScore < 0.3, $"healthy {healthy.RiskScore}");
        Assert.True(faulting.RiskScore > 0.6, $"faulting {faulting.RiskScore}");
        Assert.Equal("ml", faulting.ModelKind);
        Assert.Equal(7, faulting.PredictedWindowDays);
        Assert.InRange(faulting.TopFactors.Count, 1, 3);
        Assert.Contains(faulting.TopFactors, f => f.Feature is nameof(MaintenanceFeatures.TrendSlopePerHour) or nameof(MaintenanceFeatures.RecentSlopePerHour) or nameof(MaintenanceFeatures.TimeInRangePct) or nameof(MaintenanceFeatures.MaxExcursion));
    }

    [Fact]
    public void Model_SerializesAndLoadsBack_WithSamePrediction()
    {
        var original = Trained.Value.model;
        var bytes = original.ToBytes();
        Assert.InRange(bytes.Length, 1_000, 3_000_000);
        var loaded = TrainedRiskModel.FromBytes(bytes);
        var f = new MaintenanceFeatures(40, 3, 6, 5, 0, 0.04f, 0.05f, 12, 500);
        Assert.Equal(new MlNetMaintenanceRiskModel(original, 1).Predict(f).RiskScore,
                     new MlNetMaintenanceRiskModel(loaded, 1).Predict(f).RiskScore, 6);
    }

    [Fact]
    public void SyntheticData_IsDeterministic_AndLabelledWithBothClasses()
    {
        var a = SyntheticRiskData.Generate(6, 77);
        var b = SyntheticRiskData.Generate(6, 77);
        Assert.Equal(a.Count, b.Count);
        Assert.Equal(a.Select(s => s.Label), b.Select(s => s.Label));
        Assert.Equal(a[0].Features.ToArray(), b[0].Features.ToArray());
        Assert.Contains(a, s => s.Label);
        Assert.Contains(a, s => !s.Label);
    }
}
