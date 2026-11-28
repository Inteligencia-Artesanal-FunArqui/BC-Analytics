using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Infrastructure;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;
using OsitoPolar.Analytics.Service.Telemetry.Domain;

namespace OsitoPolar.Analytics.Service.Ml.Application;

public record ModelDto(string Kind, int Version, DateTime? TrainedAt, DateTime? TrainedThrough, IReadOnlyDictionary<string, double> Metrics);
public record ForecastResponse(DateTime GeneratedAt, ModelDto? Model, IReadOnlyList<ForecastPoint> Points, bool InsufficientData, string? Reason);
public record AnomalyDto(long Id, DateTime Ts, string Kind, double Score, string Severity, bool Acknowledged);
public record AnomaliesResponse(int Days, DateTime ScannedAt, bool InsufficientData, IReadOnlyList<AnomalyDto> Items);
public record ModelRef(string Kind, int Version);
public record MaintenanceForecastResponse(
    DateTime GeneratedAt, double RiskScore, string RiskLevel, int PredictedWindowDays, IReadOnlyList<RiskFactor> TopFactors,
    string RecommendedAction, ModelRef Model, bool InsufficientData, string? Reason);

/// <summary>Reads (and lazily refreshes) horizon forecasts. Training stays off the request path; refits only when no fresh model exists.</summary>
public class ForecastService(AnalyticsDbContext db, MlDataSource data, ModelStore store, ITemperatureForecaster forecaster,
    TimeProvider clock, IOptions<MlOptions> options)
{
    public async Task<ForecastResponse> GetAsync(int equipmentId, int horizonHours, double confidence, CancellationToken ct = default)
    {
        var o = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        horizonHours = Math.Clamp(horizonHours, 1, o.MaxHorizonHours);
        confidence = Math.Clamp(confidence, 0.5, 0.99);
        var isDefault = Math.Abs(confidence - o.DefaultConfidence) < 1e-9;

        var lastSeen = await db.TelemetryReadings.AsNoTracking().Where(r => r.EquipmentId == equipmentId && r.Metric == TelemetryMetrics.Temperature)
            .MaxAsync(r => (DateTime?)r.Ts, ct);
        if (lastSeen is null || lastSeen < now.AddHours(-3))
            return new ForecastResponse(now, null, [], true, "no recent telemetry");

        var rec = await store.LatestAsync(equipmentId, ModelKinds.SsaForecaster, ct);

        if (isDefault)
        {
            var cached = await db.ForecastResults.AsNoTracking()
                .Where(f => f.EquipmentId == equipmentId && f.GeneratedAt >= now.AddMinutes(-o.ForecastTtlMinutes) && f.HorizonHours >= horizonHours
                            && Math.Abs(f.Confidence - confidence) < 1e-9)
                .OrderByDescending(f => f.GeneratedAt).FirstOrDefaultAsync(ct);
            if (cached != null)
            {
                var pts = (JsonSerializer.Deserialize<List<ForecastPoint>>(cached.PointsJson) ?? [])
                    .Where(p => p.Ts > now).Take(horizonHours * 4).ToList();
                if (pts.Count > 0)
                    return new ForecastResponse(cached.GeneratedAt, rec == null ? null : Describe(rec), pts, false, null);
            }
        }

        ForecastOutput? output = null;
        ModelDto? model = null;
        if (rec != null)
        {
            output = forecaster.Forecast(ModelStore.ToTrainedForecast(rec), now, horizonHours, confidence);
            if (output != null) model = Describe(rec);
        }
        if (output == null)
        {
            // no model yet, or it is staler than its horizon: fit on the latest data (small, bounded series)
            var series = await data.LoadTemperatureSeriesAsync(equipmentId, now, o.TrainingDays, ct);
            output = forecaster.Forecast(series, horizonHours, confidence);
            model = output.InsufficientData ? null : new ModelDto("ssa_on_demand", 0, now, series.End, new Dictionary<string, double>());
        }
        if (output.InsufficientData) return new ForecastResponse(now, null, [], true, output.Reason);

        if (isDefault) await PersistAsync(equipmentId, now, horizonHours, confidence, model!.Version, output.Points, ct);
        return new ForecastResponse(now, model, output.Points, false, null);
    }

    /// <summary>Called after training: stores a 24 h forecast from the new model.</summary>
    public async Task RefreshAsync(int equipmentId, MlModelRecord rec, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var o = options.Value;
        var output = forecaster.Forecast(ModelStore.ToTrainedForecast(rec), now, 24, o.DefaultConfidence);
        if (output is { InsufficientData: false }) await PersistAsync(equipmentId, now, 24, o.DefaultConfidence, rec.Version, output.Points, ct);
    }

    private async Task PersistAsync(int equipmentId, DateTime now, int hours, double confidence, int version, IReadOnlyList<ForecastPoint> pts, CancellationToken ct)
    {
        db.ForecastResults.Add(new ForecastResultRecord
        {
            EquipmentId = equipmentId, GeneratedAt = now, HorizonHours = hours, Confidence = confidence,
            ModelVersion = version, PointsJson = JsonSerializer.Serialize(pts)
        });
        await db.SaveChangesAsync(ct);
        await db.ForecastResults.Where(f => f.EquipmentId == equipmentId && f.GeneratedAt < now.AddDays(-2)).ExecuteDeleteAsync(ct);
    }

    private static ModelDto Describe(MlModelRecord r) =>
        new(r.Kind, r.Version, r.TrainedAt, r.DataEnd, ModelStore.ParseMetrics(r.MetricsJson));
}

/// <summary>Runs the anomaly detectors over the recent window and stores events idempotently (unique equipment+ts+kind).</summary>
public class AnomalyScanner(AnalyticsDbContext db, MlDataSource data, IAnomalyDetector detector, TimeProvider clock,
    IMemoryCache cache, IOptions<MlOptions> options)
{
    public async Task<AnomaliesResponse> GetAsync(int equipmentId, int days, CancellationToken ct = default)
    {
        var o = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        days = Math.Clamp(days, 1, 30);
        var key = $"ml:scan:{equipmentId}";
        var insufficient = false;
        if (!cache.TryGetValue(key, out DateTime scannedAt))
        {
            insufficient = !await ScanAsync(equipmentId, ct);
            scannedAt = now;
            cache.Set(key, scannedAt, TimeSpan.FromMinutes(o.AnomalyScanTtlMinutes));
        }
        var since = now.AddDays(-days);
        var rows = await db.AnomalyEvents.AsNoTracking().Where(a => a.EquipmentId == equipmentId && a.Ts >= since)
            .OrderByDescending(a => a.Ts).ToListAsync(ct);
        return new AnomaliesResponse(days, scannedAt, insufficient,
            rows.Select(a => new AnomalyDto(a.Id, a.Ts, a.Kind, a.Score, a.Severity, a.Acknowledged)).ToList());
    }

    /// <summary>Returns false when the series had too little data to run the ML detectors.</summary>
    public async Task<bool> ScanAsync(int equipmentId, CancellationToken ct = default)
    {
        var o = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var from = now.AddDays(-o.AnomalyScanDays);
        var temp = await data.LoadAsync(equipmentId, TelemetryMetrics.Temperature, from, now, ct);
        var door = await data.LoadAsync(equipmentId, TelemetryMetrics.DoorOpen, from, now, ct);
        var series = SeriesPrep.Resample(temp, from, now, SeriesPrep.DefaultStep);

        var found = new List<DetectedAnomaly>(detector.Detect(series));
        found.AddRange(DoorOpenRule.Detect(door, o.DoorOpenMinMinutes));
        if (found.Count > 0) await UpsertAsync(equipmentId, found, now, ct);
        return series.Sufficient;
    }

    private async Task UpsertAsync(int equipmentId, List<DetectedAnomaly> found, DateTime now, CancellationToken ct)
    {
        var min = found.Min(f => f.Ts);
        var existing = (await db.AnomalyEvents.AsNoTracking().Where(a => a.EquipmentId == equipmentId && a.Ts >= min)
            .Select(a => new { a.Ts, a.Kind }).ToListAsync(ct)).Select(a => (a.Ts, a.Kind)).ToHashSet();
        var fresh = found.Where(f => existing.Add((f.Ts, f.Kind))).Select(f => new AnomalyEventRecord
        {
            EquipmentId = equipmentId, Ts = f.Ts, Kind = f.Kind, Score = f.Score, Severity = f.Severity, CreatedAt = now
        }).ToList();
        if (fresh.Count == 0) return;
        db.AnomalyEvents.AddRange(fresh);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // concurrent scan inserted the same keys: insert one by one, ignoring the losers
            db.ChangeTracker.Clear();
            foreach (var r in fresh)
            {
                db.Add(r);
                try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { db.ChangeTracker.Clear(); }
            }
        }
    }
}

/// <summary>Maintenance risk from telemetry features; ML model when trained, rule-based fallback otherwise.</summary>
public class RiskService(MlDataSource data, ModelStore store, RuleBasedMaintenanceRiskModel rules, IEquipmentContextFacade equipment,
    TimeProvider clock, IMemoryCache cache, IOptions<MlOptions> options, ILogger<RiskService> logger)
{
    public const int FeatureDays = 7;

    public async Task<MaintenanceForecastResponse> GetAsync(int equipmentId, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        (DateTimeOffset installationDate, decimal minTemp, decimal maxTemp)? info = null;
        try { info = await equipment.GetEquipmentMaintenanceData(equipmentId); }
        catch (Exception ex) { logger.LogWarning(ex, "Equipment data unavailable for {Equipment}", equipmentId); }
        if (info is null) return Unknown(now, "equipment data unavailable");

        var from = now.AddDays(-FeatureDays);
        var window = await data.LoadWindowAsync(equipmentId, from, now, ct);
        var age = Math.Max(0, (now - info.Value.installationDate.UtcDateTime).TotalDays);
        var features = FeatureExtractor.Extract(window, from, now, (double)info.Value.minTemp, (double)info.Value.maxTemp, age);
        if (features is null) return Unknown(now, "not enough recent telemetry");

        var model = await LoadMlAsync(ct);
        var p = (model ?? (IMaintenanceRiskModel)rules).Predict(features);
        return new MaintenanceForecastResponse(now, p.RiskScore, p.RiskLevel, p.PredictedWindowDays, p.TopFactors,
            p.RecommendedAction, new ModelRef(p.ModelKind, p.ModelVersion), false, null);
    }

    private static MaintenanceForecastResponse Unknown(DateTime now, string reason) =>
        new(now, 0, RiskLevels.Low, 0, [], "Not enough data for a maintenance forecast yet", new ModelRef(RuleBasedMaintenanceRiskModel.Kind, 0), true, reason);

    private async Task<MlNetMaintenanceRiskModel?> LoadMlAsync(CancellationToken ct)
    {
        var version = await store.LatestVersionAsync(null, ModelKinds.RiskClassifier, ct);
        if (version is null) return null;
        var key = $"ml:risk:v{version}";
        if (cache.TryGetValue(key, out MlNetMaintenanceRiskModel? cached) && cached != null) return cached;
        var rec = await store.LatestAsync(null, ModelKinds.RiskClassifier, ct);
        if (rec == null) return null;
        try
        {
            var model = new MlNetMaintenanceRiskModel(TrainedRiskModel.FromBytes(rec.Blob), rec.Version);
            cache.Set($"ml:risk:v{rec.Version}", model, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromHours(12) });
            return model;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Risk model v{Version} could not be loaded; using the rule-based fallback", rec.Version);
            return null;
        }
    }
}
