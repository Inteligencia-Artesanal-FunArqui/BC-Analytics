namespace OsitoPolar.Analytics.Service.Ml.Application;

/// <summary>Bound from the "ML" configuration section (env: ML__*).</summary>
public class MlOptions
{
    public bool TrainingEnabled { get; set; } = true;
    /// <summary>If set (HH:mm, UTC) training runs once a day at that time; otherwise every TrainingIntervalHours.</summary>
    public string? TrainingAtUtc { get; set; } = "02:30";
    public int TrainingIntervalHours { get; set; } = 24;
    public bool TrainOnStartup { get; set; } = false;
    /// <summary>Raw telemetry history used to fit per-equipment models (max = telemetry retention).</summary>
    public int TrainingDays { get; set; } = 14;
    public int MaxEquipmentsPerRun { get; set; } = 500;
    public int KeepModelVersions { get; set; } = 3;
    /// <summary>Synthetic units generated to train the global risk model (even = healthy, odd = degrading).</summary>
    public int RiskSyntheticUnits { get; set; } = 80;
    public int RiskSyntheticSeed { get; set; } = 1000;
    public int ForecastTtlMinutes { get; set; } = 30;
    public int AnomalyScanTtlMinutes { get; set; } = 15;
    public int AnomalyScanDays { get; set; } = 14;
    public double DefaultConfidence { get; set; } = 0.9;
    public int MaxHorizonHours { get; set; } = 48;
    public double DoorOpenMinMinutes { get; set; } = 10;
}
