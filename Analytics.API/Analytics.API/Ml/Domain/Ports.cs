namespace OsitoPolar.Analytics.Service.Ml.Domain;

/// <summary>Timestamped raw sample (UTC).</summary>
public record SeriesPoint(DateTime Ts, double Value);

/// <summary>
/// A series on a regular grid (<see cref="Step"/>), built by <see cref="SeriesPrep"/>.
/// <see cref="Sufficient"/> is false when there is not enough contiguous data to model.
/// </summary>
public sealed record RegularSeries(DateTime Start, TimeSpan Step, float[] Values, bool Sufficient, string? Reason = null)
{
    public DateTime TimestampAt(int index) => Start + Step * index;
    public DateTime End => Values.Length == 0 ? Start : TimestampAt(Values.Length - 1);
    public int Count => Values.Length;
    public static RegularSeries Insufficient(DateTime start, TimeSpan step, string reason) => new(start, step, [], false, reason);
}

public record ModelInfo(string Kind, int Version, DateTime? TrainedAt, IReadOnlyDictionary<string, double> Metrics);

public record ForecastPoint(DateTime Ts, double Value, double Lower, double Upper);

public record ForecastOutput(IReadOnlyList<ForecastPoint> Points, bool InsufficientData, string? Reason = null)
{
    public static ForecastOutput Insufficient(string reason) => new([], true, reason);
}

/// <summary>A fitted forecaster ready to persist, with its holdout evaluation (model vs naive seasonal).</summary>
public sealed record TrainedForecast(byte[] Blob, DateTime TrainedThrough, TimeSpan Step, int MaxHorizonSteps, IReadOnlyDictionary<string, double> Metrics);

/// <summary>Temperature forecasting with prediction intervals.</summary>
public interface ITemperatureForecaster
{
    /// <summary>Fits on <paramref name="series"/> and forecasts ahead (stateless; used by tests and as fallback).</summary>
    ForecastOutput Forecast(RegularSeries series, int horizonHours, double confidence);

    /// <summary>Fits on the series, evaluates on a holdout tail vs a naive seasonal baseline, returns a persistable model.</summary>
    TrainedForecast Train(RegularSeries series);

    /// <summary>Serves from a stored model: forecast for [<paramref name="from"/>, from + horizon]. Null when the model is too stale.</summary>
    ForecastOutput? Forecast(TrainedForecast model, DateTime from, int horizonHours, double confidence);
}

public static class AnomalyKinds
{
    public const string Spike = "spike";
    public const string ChangePoint = "change_point";
    public const string Drift = "drift";
    public const string DoorOpen = "door_open";
    public static readonly string[] All = [Spike, ChangePoint, Drift, DoorOpen];
}

public static class Severities
{
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Critical = "critical";
}

public record DetectedAnomaly(DateTime Ts, string Kind, double Score, string Severity);

/// <summary>Anomaly detection on a regular temperature grid.</summary>
public interface IAnomalyDetector
{
    IReadOnlyList<DetectedAnomaly> Detect(RegularSeries series);
}

/// <summary>Features derived from a telemetry window; order and names are the model's input schema.</summary>
public sealed record MaintenanceFeatures(
    float TimeInRangePct, float TempStd, float MaxExcursion, float DoorOpensPerDay, float DefrostAnomalies,
    float TrendSlopePerHour, float RecentSlopePerHour, float EnergyTrendPct, float AgeDays)
{
    public static readonly string[] Names =
    [
        nameof(TimeInRangePct), nameof(TempStd), nameof(MaxExcursion), nameof(DoorOpensPerDay), nameof(DefrostAnomalies),
        nameof(TrendSlopePerHour), nameof(RecentSlopePerHour), nameof(EnergyTrendPct), nameof(AgeDays)
    ];

    public float[] ToArray() =>
        [TimeInRangePct, TempStd, MaxExcursion, DoorOpensPerDay, DefrostAnomalies, TrendSlopePerHour, RecentSlopePerHour, EnergyTrendPct, AgeDays];
}

public record RiskFactor(string Feature, double Value, double Contribution, string Description);

public record RiskPrediction(
    double RiskScore, string RiskLevel, int PredictedWindowDays, IReadOnlyList<RiskFactor> TopFactors,
    string RecommendedAction, string ModelKind, int ModelVersion);

/// <summary>Maintenance risk: probability that a corrective intervention / fault occurs within the window.</summary>
public interface IMaintenanceRiskModel
{
    RiskPrediction Predict(MaintenanceFeatures features);
}

public static class RiskLevels
{
    public const string Low = "low", Moderate = "moderate", High = "high", Critical = "critical";

    public static string FromScore(double s) => s switch { >= 0.75 => Critical, >= 0.5 => High, >= 0.25 => Moderate, _ => Low };

    public static string ActionFor(string level) => level switch
    {
        Critical => "URGENT: schedule a technician visit within 3 days to prevent failure",
        High => "Schedule maintenance within 1-2 weeks",
        Moderate => "Schedule routine maintenance within 30 days",
        _ => "Equipment operating well - no immediate maintenance needed"
    };
}
