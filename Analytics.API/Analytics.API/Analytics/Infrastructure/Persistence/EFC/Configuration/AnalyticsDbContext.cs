using Microsoft.EntityFrameworkCore;
using EntityFrameworkCore.CreatedUpdatedDate.Extensions;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration.Extensions;
using OsitoPolar.Analytics.Service.Domain.Model.Entities;
using OsitoPolar.Analytics.Service.Telemetry.Domain;
using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Persistence.EFC.Configuration.Extensions;

namespace OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;

/// <summary>
/// Analytics Bounded Context database context
/// </summary>
public class AnalyticsDbContext(DbContextOptions<AnalyticsDbContext> options) : DbContext(options)
{
    // Analytics
    public DbSet<TemperatureReading> TemperatureReadings { get; set; }
    public DbSet<EnergyReading> EnergyReadings { get; set; }
    public DbSet<TelemetryReading> TelemetryReadings { get; set; }
    public DbSet<TelemetryHourly> TelemetryHourly { get; set; }
    public DbSet<MlModelRecord> MlModels { get; set; }
    public DbSet<ForecastResultRecord> ForecastResults { get; set; }
    public DbSet<AnomalyEventRecord> AnomalyEvents { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder builder)
    {
        // Add the created and updated interceptor
        builder.AddCreatedUpdatedInterceptor();
        base.OnConfiguring(builder);
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Apply Analytics context configuration
        builder.ApplyAnalyticsConfiguration();

        // Apply snake_case naming convention
        builder.UseSnakeCaseNamingConvention();

        // Telemetry tables: explicit names/columns, applied after the naming convention
        // (which would pluralize "telemetry_hourly").
        builder.ApplyTelemetryConfiguration();
        builder.ApplyMlConfiguration();
    }
}
