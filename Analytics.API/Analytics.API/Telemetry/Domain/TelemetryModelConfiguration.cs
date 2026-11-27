using Microsoft.EntityFrameworkCore;

namespace OsitoPolar.Analytics.Service.Telemetry.Domain;

public static class TelemetryModelConfiguration
{
    public static void ApplyTelemetryConfiguration(this ModelBuilder builder)
    {
        builder.Entity<TelemetryReading>(e =>
        {
            e.ToTable("telemetry_readings");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.EquipmentId).HasColumnName("equipment_id").IsRequired();
            e.Property(x => x.Metric).HasColumnName("metric").HasMaxLength(20).IsRequired();
            e.Property(x => x.Ts).HasColumnName("ts").IsRequired();
            e.Property(x => x.Value).HasColumnName("value").IsRequired();
            e.Property(x => x.Unit).HasColumnName("unit").HasMaxLength(20).IsRequired();
            e.Property(x => x.Quality).HasColumnName("quality").HasMaxLength(20);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            e.HasIndex(x => new { x.EquipmentId, x.Metric, x.Ts }).IsUnique().HasDatabaseName("ux_telemetry_readings_key");
            e.HasIndex(x => x.CreatedAt).HasDatabaseName("ix_telemetry_readings_created_at");
            e.HasIndex(x => x.Ts).HasDatabaseName("ix_telemetry_readings_ts");
        });

        builder.Entity<TelemetryHourly>(e =>
        {
            e.ToTable("telemetry_hourly");
            e.HasKey(x => new { x.EquipmentId, x.Metric, x.Hour });
            e.Property(x => x.EquipmentId).HasColumnName("equipment_id");
            e.Property(x => x.Metric).HasColumnName("metric").HasMaxLength(20);
            e.Property(x => x.Hour).HasColumnName("hour");
            e.Property(x => x.Min).HasColumnName("min");
            e.Property(x => x.Max).HasColumnName("max");
            e.Property(x => x.Avg).HasColumnName("avg");
            e.Property(x => x.Count).HasColumnName("count");
        });
    }
}
