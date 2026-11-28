using Microsoft.EntityFrameworkCore;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Telemetry.Domain;

namespace OsitoPolar.Analytics.Service.Ml.Application;

/// <summary>Loads raw telemetry (telemetry_readings) into ML-ready windows. Windows are capped by the caller.</summary>
public class MlDataSource(AnalyticsDbContext db)
{
    public async Task<List<SeriesPoint>> LoadAsync(int equipmentId, string metric, DateTime from, DateTime to, CancellationToken ct = default) =>
        await db.TelemetryReadings.AsNoTracking()
            .Where(r => r.EquipmentId == equipmentId && r.Metric == metric && r.Ts >= from && r.Ts <= to)
            .OrderBy(r => r.Ts)
            .Select(r => new SeriesPoint(DateTime.SpecifyKind(r.Ts, DateTimeKind.Utc), r.Value))
            .ToListAsync(ct);

    public async Task<TelemetryWindow> LoadWindowAsync(int equipmentId, DateTime from, DateTime to, CancellationToken ct = default) =>
        new(await LoadAsync(equipmentId, TelemetryMetrics.Temperature, from, to, ct),
            await LoadAsync(equipmentId, TelemetryMetrics.DoorOpen, from, to, ct),
            await LoadAsync(equipmentId, TelemetryMetrics.Defrost, from, to, ct),
            await LoadAsync(equipmentId, TelemetryMetrics.Energy, from, to, ct));

    public async Task<RegularSeries> LoadTemperatureSeriesAsync(int equipmentId, DateTime now, int days, CancellationToken ct = default)
    {
        var from = now.AddDays(-days);
        var pts = await LoadAsync(equipmentId, TelemetryMetrics.Temperature, from, now, ct);
        return SeriesPrep.Resample(pts, from, now, SeriesPrep.DefaultStep);
    }

    /// <summary>Equipments that reported temperature in the window.</summary>
    public async Task<List<int>> ActiveEquipmentsAsync(DateTime since, int max, CancellationToken ct = default) =>
        await db.TelemetryReadings.AsNoTracking()
            .Where(r => r.Metric == TelemetryMetrics.Temperature && r.Ts >= since)
            .Select(r => r.EquipmentId).Distinct().OrderBy(i => i).Take(max).ToListAsync(ct);
}
