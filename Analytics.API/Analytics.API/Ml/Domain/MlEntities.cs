using Microsoft.EntityFrameworkCore;

namespace OsitoPolar.Analytics.Service.Ml.Domain;

/// <summary>Trained model blob. EquipmentId null = global (risk classifier). Latest Version per (equipment, kind) is served.</summary>
public class MlModelRecord
{
    public long Id { get; set; }
    public int? EquipmentId { get; set; }
    public string Kind { get; set; } = string.Empty;      // ssa_forecaster | risk_classifier
    public int Version { get; set; }
    public DateTime TrainedAt { get; set; }
    public DateTime? DataEnd { get; set; }                  // last grid timestamp the forecaster saw
    public int StepMinutes { get; set; }
    public int MaxHorizonSteps { get; set; }
    public string MetricsJson { get; set; } = "{}";
    public byte[] Blob { get; set; } = [];
}

public static class ModelKinds
{
    public const string SsaForecaster = "ssa_forecaster";
    public const string RiskClassifier = "risk_classifier";
}

/// <summary>Cached horizon forecast so reads stay fast.</summary>
public class ForecastResultRecord
{
    public long Id { get; set; }
    public int EquipmentId { get; set; }
    public DateTime GeneratedAt { get; set; }
    public int HorizonHours { get; set; }
    public double Confidence { get; set; }
    public int ModelVersion { get; set; }
    public string PointsJson { get; set; } = "[]";
}

/// <summary>Idempotent on (EquipmentId, Ts, Kind).</summary>
public class AnomalyEventRecord
{
    public long Id { get; set; }
    public int EquipmentId { get; set; }
    public DateTime Ts { get; set; }
    public string Kind { get; set; } = string.Empty;
    public double Score { get; set; }
    public string Severity { get; set; } = string.Empty;
    public bool Acknowledged { get; set; }
    public DateTime CreatedAt { get; set; }
}

public static class MlModelConfiguration
{
    public static void ApplyMlConfiguration(this ModelBuilder b)
    {
        b.Entity<MlModelRecord>(e =>
        {
            e.ToTable("ml_models");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.EquipmentId).HasColumnName("equipment_id");
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired();
            e.Property(x => x.Version).HasColumnName("version").IsRequired();
            e.Property(x => x.TrainedAt).HasColumnName("trained_at").IsRequired();
            e.Property(x => x.DataEnd).HasColumnName("data_end");
            e.Property(x => x.StepMinutes).HasColumnName("step_minutes");
            e.Property(x => x.MaxHorizonSteps).HasColumnName("max_horizon_steps");
            e.Property(x => x.MetricsJson).HasColumnName("metrics_json").IsRequired();
            e.Property(x => x.Blob).HasColumnName("blob").IsRequired();
            e.HasIndex(x => new { x.EquipmentId, x.Kind, x.Version }).IsUnique().HasDatabaseName("ux_ml_models_key");
        });

        b.Entity<ForecastResultRecord>(e =>
        {
            e.ToTable("forecast_results");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.EquipmentId).HasColumnName("equipment_id").IsRequired();
            e.Property(x => x.GeneratedAt).HasColumnName("generated_at").IsRequired();
            e.Property(x => x.HorizonHours).HasColumnName("horizon_hours").IsRequired();
            e.Property(x => x.Confidence).HasColumnName("confidence").IsRequired();
            e.Property(x => x.ModelVersion).HasColumnName("model_version").IsRequired();
            e.Property(x => x.PointsJson).HasColumnName("points_json").IsRequired();
            e.HasIndex(x => new { x.EquipmentId, x.GeneratedAt }).HasDatabaseName("ix_forecast_results_equipment_generated");
        });

        b.Entity<AnomalyEventRecord>(e =>
        {
            e.ToTable("anomaly_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.EquipmentId).HasColumnName("equipment_id").IsRequired();
            e.Property(x => x.Ts).HasColumnName("ts").IsRequired();
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(20).IsRequired();
            e.Property(x => x.Score).HasColumnName("score").IsRequired();
            e.Property(x => x.Severity).HasColumnName("severity").HasMaxLength(10).IsRequired();
            e.Property(x => x.Acknowledged).HasColumnName("acknowledged").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            e.HasIndex(x => new { x.EquipmentId, x.Ts, x.Kind }).IsUnique().HasDatabaseName("ux_anomaly_events_key");
        });
    }
}
