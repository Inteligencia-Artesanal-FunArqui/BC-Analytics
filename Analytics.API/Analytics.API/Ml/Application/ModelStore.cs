using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Analytics.Service.Ml.Domain;

namespace OsitoPolar.Analytics.Service.Ml.Application;

/// <summary>Persists trained models as blobs in ml_models (container-friendly: no volume needed).</summary>
public class ModelStore(AnalyticsDbContext db, TimeProvider clock, Microsoft.Extensions.Options.IOptions<MlOptions> options)
{
    public async Task<MlModelRecord> SaveAsync(int? equipmentId, string kind, byte[] blob, IReadOnlyDictionary<string, double> metrics,
        DateTime? dataEnd, TimeSpan step, int maxHorizonSteps, CancellationToken ct = default)
    {
        var last = await db.MlModels.AsNoTracking().Where(m => m.EquipmentId == equipmentId && m.Kind == kind)
            .MaxAsync(m => (int?)m.Version, ct) ?? 0;
        var record = new MlModelRecord
        {
            EquipmentId = equipmentId, Kind = kind, Version = last + 1, TrainedAt = clock.GetUtcNow().UtcDateTime,
            DataEnd = dataEnd, StepMinutes = (int)step.TotalMinutes, MaxHorizonSteps = maxHorizonSteps,
            MetricsJson = JsonSerializer.Serialize(metrics), Blob = blob
        };
        db.MlModels.Add(record);
        await db.SaveChangesAsync(ct);

        var keep = Math.Max(1, options.Value.KeepModelVersions);
        await db.MlModels.Where(m => m.EquipmentId == equipmentId && m.Kind == kind && m.Version <= record.Version - keep).ExecuteDeleteAsync(ct);
        return record;
    }

    public Task<MlModelRecord?> LatestAsync(int? equipmentId, string kind, CancellationToken ct = default) =>
        db.MlModels.AsNoTracking().Where(m => m.EquipmentId == equipmentId && m.Kind == kind)
            .OrderByDescending(m => m.Version).FirstOrDefaultAsync(ct);

    /// <summary>Latest version number only (no blob), used to validate in-memory caches cheaply.</summary>
    public Task<int?> LatestVersionAsync(int? equipmentId, string kind, CancellationToken ct = default) =>
        db.MlModels.AsNoTracking().Where(m => m.EquipmentId == equipmentId && m.Kind == kind).MaxAsync(m => (int?)m.Version, ct);

    public async Task<List<ModelSummary>> OverviewAsync(CancellationToken ct = default)
    {
        var rows = await db.MlModels.AsNoTracking()
            .Select(m => new { m.EquipmentId, m.Kind, m.Version, m.TrainedAt, m.MetricsJson, Size = m.Blob.Length })
            .ToListAsync(ct);
        return rows.GroupBy(r => (r.EquipmentId, r.Kind))
            .Select(g => g.OrderByDescending(r => r.Version).First())
            .OrderBy(r => r.Kind).ThenBy(r => r.EquipmentId)
            .Select(r => new ModelSummary(r.EquipmentId, r.Kind, r.Version, r.TrainedAt,
                JsonSerializer.Deserialize<Dictionary<string, double>>(r.MetricsJson) ?? [], r.Size))
            .ToList();
    }

    public static IReadOnlyDictionary<string, double> ParseMetrics(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, double>>(json) ?? [];

    public static TrainedForecast ToTrainedForecast(MlModelRecord r) =>
        new(r.Blob, r.DataEnd ?? r.TrainedAt, TimeSpan.FromMinutes(r.StepMinutes == 0 ? 15 : r.StepMinutes), r.MaxHorizonSteps, ParseMetrics(r.MetricsJson));
}

public record ModelSummary(int? EquipmentId, string Kind, int Version, DateTime TrainedAt, IReadOnlyDictionary<string, double> Metrics, int SizeBytes);
