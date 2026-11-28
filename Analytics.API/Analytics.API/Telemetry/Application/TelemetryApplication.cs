using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Analytics.Service.Telemetry.Domain;

namespace OsitoPolar.Analytics.Service.Telemetry.Application;

/// <summary>Config section "Telemetry".</summary>
public class TelemetryOptions
{
    public int RawRetentionDays { get; set; } = 30;
    public int RollupIntervalMinutes { get; set; } = 5;
    public int RollupLookbackHours { get; set; } = 24;
    public int DeleteBatchSize { get; set; } = 5000;
    public int MaxBatchSize { get; set; } = 1000;
    public int MaxFutureMinutes { get; set; } = 5;
}

/// <summary>Incoming sample. Nullable fields are validated, not assumed.</summary>
public record ReadingInput(int EquipmentId, string? Metric, double? Value, string? Unit, DateTimeOffset? Timestamp, string? Quality);

public record RejectedReading(int Index, string Reason);

public record IngestResult(int Accepted, int Duplicates, List<RejectedReading> Rejected)
{
    /// <summary>Newest accepted temperature per equipment in this call (internal: feeds EquipmentTemperatureObserved).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<LatestTemperature> LatestTemperatures { get; init; } = [];
}

public record LatestTemperature(int EquipmentId, double Value, DateTime Ts);

/// <summary>Clamps query windows so one call can never scan unbounded data.</summary>
public static class TelemetryLimits
{
    public const int MaxHours = 720, MaxLimit = 5000, MaxDays = 365;
    public static int Hours(int v) => Math.Clamp(v, 1, MaxHours);
    public static int Limit(int v) => Math.Clamp(v, 1, MaxLimit);
    public static int Days(int v) => Math.Clamp(v, 1, MaxDays);
}

public static class TelemetryValidator
{
    /// <summary>Returns an error message, or null when the reading is valid.</summary>
    public static string? Validate(ReadingInput r, DateTime nowUtc, TelemetryOptions options)
    {
        if (r.EquipmentId <= 0) return "equipmentId is required.";
        if (string.IsNullOrWhiteSpace(r.Metric) || !TelemetryMetrics.All.Contains(r.Metric))
            return $"metric must be one of: {string.Join(", ", TelemetryMetrics.All)}.";
        if (r.Value is null) return "value is required.";
        var v = r.Value.Value;
        if (double.IsNaN(v) || double.IsInfinity(v)) return "value must be a finite number.";
        if (r.Timestamp is null) return "timestamp is required.";
        if (r.Timestamp.Value.UtcDateTime > nowUtc.AddMinutes(options.MaxFutureMinutes))
            return $"timestamp cannot be more than {options.MaxFutureMinutes} minutes in the future.";
        if (r.Unit is { Length: > 20 }) return "unit cannot exceed 20 characters.";
        if (r.Quality is { Length: > 20 }) return "quality cannot exceed 20 characters.";

        return r.Metric switch
        {
            TelemetryMetrics.Temperature when v is < -80 or > 150 => "temperature must be between -80 and 150.",
            TelemetryMetrics.Energy when v < 0 => "energy cannot be negative.",
            TelemetryMetrics.DoorOpen or TelemetryMetrics.Defrost when v is not (0 or 1) => $"{r.Metric} must be 0 or 1.",
            _ => null
        };
    }
}

/// <summary>Writes readings idempotently: the unique key (equipment, metric, ts) decides duplicates.</summary>
public class TelemetryIngestionService(AnalyticsDbContext db, IOptions<TelemetryOptions> options, TimeProvider clock)
{
    public async Task<IngestResult> IngestAsync(IReadOnlyList<ReadingInput> inputs, CancellationToken ct = default)
    {
        var opt = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var rejected = new List<RejectedReading>();
        var valid = new List<TelemetryReading>();
        var seen = new HashSet<(int, string, DateTime)>();
        var duplicates = 0;

        for (var i = 0; i < inputs.Count; i++)
        {
            var err = TelemetryValidator.Validate(inputs[i], now, opt);
            if (err != null) { rejected.Add(new RejectedReading(i, err)); continue; }
            var r = inputs[i];
            var ts = r.Timestamp!.Value.UtcDateTime;
            if (!seen.Add((r.EquipmentId, r.Metric!, ts))) { duplicates++; continue; }
            valid.Add(new TelemetryReading
            {
                EquipmentId = r.EquipmentId, Metric = r.Metric!, Ts = ts, Value = r.Value!.Value,
                Unit = string.IsNullOrWhiteSpace(r.Unit) ? TelemetryMetrics.DefaultUnit(r.Metric!) : r.Unit!,
                Quality = r.Quality, CreatedAt = now
            });
        }

        // Drop keys that already exist (one range query per equipment/metric series).
        var fresh = new List<TelemetryReading>();
        foreach (var series in valid.GroupBy(v => (v.EquipmentId, v.Metric)))
        {
            var min = series.Min(x => x.Ts);
            var max = series.Max(x => x.Ts);
            var existing = (await db.Set<TelemetryReading>().AsNoTracking()
                .Where(x => x.EquipmentId == series.Key.EquipmentId && x.Metric == series.Key.Metric && x.Ts >= min && x.Ts <= max)
                .Select(x => x.Ts).ToListAsync(ct)).ToHashSet();
            foreach (var r in series)
                if (existing.Contains(r.Ts)) duplicates++; else fresh.Add(r);
        }

        var accepted = 0;
        if (fresh.Count > 0)
        {
            db.AddRange(fresh);
            try
            {
                await db.SaveChangesAsync(ct);
                accepted = fresh.Count;
            }
            catch (DbUpdateException)
            {
                // A concurrent writer took some keys: retry one by one and count the losers as duplicates.
                db.ChangeTracker.Clear();
                foreach (var r in fresh)
                {
                    db.Add(r);
                    try { await db.SaveChangesAsync(ct); accepted++; }
                    catch (DbUpdateException) { db.ChangeTracker.Clear(); duplicates++; }
                }
            }
        }

        var latest = fresh.Where(r => r.Metric == TelemetryMetrics.Temperature)
            .GroupBy(r => r.EquipmentId)
            .Select(g => g.MaxBy(r => r.Ts)!)
            .Select(r => new LatestTemperature(r.EquipmentId, r.Value, r.Ts)).ToList();
        return new IngestResult(accepted, duplicates, rejected) { LatestTemperatures = latest };
    }
}

public record ReadingRow(long Id, int EquipmentId, string Metric, DateTime Ts, double Value, string Unit, string? Quality);
public record DailySummary(DateOnly Date, double Avg, double Min, double Max);
public record EquipmentOverview(
    int EquipmentId, double? LastTemperature, double? LastEnergy, DateTime? LastSeen,
    double? TimeInRangePct, int ReadingsCount, string Status);

public class TelemetryQueryService(AnalyticsDbContext db, TimeProvider clock)
{
    /// <summary>Newest-first readings; windows are clamped and Take is applied in SQL.</summary>
    public async Task<List<ReadingRow>> GetReadingsAsync(int equipmentId, IReadOnlyCollection<string> metrics, int hours, int limit, CancellationToken ct = default)
    {
        var cutoff = clock.GetUtcNow().UtcDateTime.AddHours(-TelemetryLimits.Hours(hours));
        return await db.Set<TelemetryReading>().AsNoTracking()
            .Where(r => r.EquipmentId == equipmentId && r.Ts >= cutoff && metrics.Contains(r.Metric))
            .OrderByDescending(r => r.Ts)
            .Take(TelemetryLimits.Limit(limit))
            .Select(r => new ReadingRow(r.Id, r.EquipmentId, r.Metric, r.Ts, r.Value, r.Unit, r.Quality))
            .ToListAsync(ct);
    }

    /// <summary>Daily temperature stats built from hourly rollups (count-weighted average).</summary>
    public async Task<List<DailySummary>> GetDailyTemperatureSummariesAsync(int equipmentId, int days, CancellationToken ct = default)
    {
        var cutoff = clock.GetUtcNow().UtcDateTime.Date.AddDays(-TelemetryLimits.Days(days));
        var hourly = await db.Set<TelemetryHourly>().AsNoTracking()
            .Where(h => h.EquipmentId == equipmentId && h.Metric == TelemetryMetrics.Temperature && h.Hour >= cutoff)
            .ToListAsync(ct);
        return hourly.GroupBy(h => DateOnly.FromDateTime(h.Hour))
            .OrderByDescending(g => g.Key)
            .Select(g => new DailySummary(g.Key,
                g.Sum(x => x.Avg * x.Count) / g.Sum(x => x.Count), g.Min(x => x.Min), g.Max(x => x.Max)))
            .ToList();
    }

    public async Task<List<EquipmentOverview>> GetOverviewAsync(IEnumerable<(int Id, (decimal Min, decimal Max)? Range)> items, CancellationToken ct = default)
    {
        var cutoff = clock.GetUtcNow().UtcDateTime.AddHours(-24);
        var result = new List<EquipmentOverview>();
        foreach (var (id, range) in items)
        {
            var window = db.Set<TelemetryReading>().AsNoTracking().Where(r => r.EquipmentId == id && r.Ts >= cutoff);
            var lastTemp = await window.Where(r => r.Metric == TelemetryMetrics.Temperature)
                .OrderByDescending(r => r.Ts).Select(r => new { r.Value, r.Ts }).FirstOrDefaultAsync(ct);
            var lastEnergy = await window.Where(r => r.Metric == TelemetryMetrics.Energy)
                .OrderByDescending(r => r.Ts).Select(r => (double?)r.Value).FirstOrDefaultAsync(ct);
            var lastSeen = await window.OrderByDescending(r => r.Ts).Select(r => (DateTime?)r.Ts).FirstOrDefaultAsync(ct);
            var count = await window.CountAsync(ct);

            double? tir = null;
            if (range is { } rg)
            {
                var temps = window.Where(r => r.Metric == TelemetryMetrics.Temperature);
                var total = await temps.CountAsync(ct);
                if (total > 0)
                {
                    double lo = (double)rg.Min, hi = (double)rg.Max;
                    var inRange = await temps.CountAsync(r => r.Value >= lo && r.Value <= hi, ct);
                    tir = Math.Round(100.0 * inRange / total, 1);
                }
            }

            result.Add(new EquipmentOverview(id, lastTemp?.Value, lastEnergy, lastSeen, tir, count, StatusFor(lastTemp?.Value, range)));
        }
        return result;
    }

    // Same 20%-of-range rule Equipment uses for its own status.
    internal static string StatusFor(double? temp, (decimal Min, decimal Max)? range)
    {
        if (temp is null || range is null) return "unknown";
        double lo = (double)range.Value.Min, hi = (double)range.Value.Max;
        if (temp >= lo && temp <= hi) return "normal";
        var threshold = (hi - lo) * 0.2;
        return Math.Abs(temp.Value - lo) > threshold || Math.Abs(temp.Value - hi) > threshold ? "critical" : "warning";
    }
}

/// <summary>Hourly rollups (idempotent upsert) and raw-data retention.</summary>
public class TelemetryMaintenance(AnalyticsDbContext db, IOptions<TelemetryOptions> options, TimeProvider clock)
{
    /// <summary>Recomputes every hour touched by readings ingested inside the lookback window.</summary>
    public async Task<int> RollupAsync(CancellationToken ct = default)
    {
        var opt = options.Value;
        var since = clock.GetUtcNow().UtcDateTime.AddHours(-opt.RollupLookbackHours);
        var touched = await db.Set<TelemetryReading>().AsNoTracking()
            .Where(r => r.CreatedAt >= since)
            .Select(r => new { r.EquipmentId, r.Metric, r.Ts })
            .ToListAsync(ct);

        var upserts = 0;
        foreach (var series in touched.GroupBy(t => (t.EquipmentId, t.Metric)))
        {
            var hours = series.Select(t => new DateTime(t.Ts.Year, t.Ts.Month, t.Ts.Day, t.Ts.Hour, 0, 0, DateTimeKind.Utc))
                .Distinct().OrderBy(h => h).ToList();
            var from = hours[0];
            var to = hours[^1].AddHours(1);
            var values = await db.Set<TelemetryReading>().AsNoTracking()
                .Where(r => r.EquipmentId == series.Key.EquipmentId && r.Metric == series.Key.Metric && r.Ts >= from && r.Ts < to)
                .Select(r => new { r.Ts, r.Value }).ToListAsync(ct);
            var byHour = values.GroupBy(v => new DateTime(v.Ts.Year, v.Ts.Month, v.Ts.Day, v.Ts.Hour, 0, 0, DateTimeKind.Utc))
                .Where(g => hours.Contains(g.Key)).ToDictionary(g => g.Key);

            var existing = await db.Set<TelemetryHourly>()
                .Where(h => h.EquipmentId == series.Key.EquipmentId && h.Metric == series.Key.Metric && h.Hour >= from && h.Hour < to)
                .ToDictionaryAsync(h => h.Hour, ct);

            foreach (var (hour, g) in byHour)
            {
                var vals = g.Select(x => x.Value).ToList();
                if (!existing.TryGetValue(hour, out var row))
                {
                    row = new TelemetryHourly { EquipmentId = series.Key.EquipmentId, Metric = series.Key.Metric, Hour = hour };
                    db.Add(row);
                }
                row.Min = vals.Min(); row.Max = vals.Max(); row.Avg = vals.Average(); row.Count = vals.Count;
                upserts++;
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        return upserts;
    }

    /// <summary>Deletes raw rows older than the retention window in batches; returns the number deleted.</summary>
    public async Task<int> PurgeAsync(CancellationToken ct = default)
    {
        var opt = options.Value;
        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-opt.RawRetentionDays);
        var batch = Math.Max(1, opt.DeleteBatchSize);
        var total = 0;
        while (true)
        {
            var ids = await db.Set<TelemetryReading>().AsNoTracking()
                .Where(r => r.Ts < cutoff).OrderBy(r => r.Id).Select(r => r.Id).Take(batch).ToListAsync(ct);
            if (ids.Count == 0) break;
            total += await db.Set<TelemetryReading>().Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(ct);
        }
        return total;
    }
}

/// <summary>Builds the series the health and cost calculators need from the B4 telemetry tables (raw temperature, hourly energy).</summary>
public class TelemetrySeriesSource(AnalyticsDbContext db, TimeProvider clock)
{
    /// <summary>Temperature samples of the last <paramref name="days"/> days (newest 5000 at most).</summary>
    public async Task<List<OsitoPolar.Analytics.Service.Domain.Model.Entities.TemperatureReading>> GetTemperaturesAsync(
        int equipmentId, int days, CancellationToken ct = default)
    {
        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-TelemetryLimits.Days(days));
        var rows = await db.Set<TelemetryReading>().AsNoTracking()
            .Where(r => r.EquipmentId == equipmentId && r.Metric == TelemetryMetrics.Temperature && r.Ts >= cutoff)
            .OrderByDescending(r => r.Ts).Take(TelemetryLimits.MaxLimit)
            .Select(r => new { r.Value, r.Ts }).ToListAsync(ct);
        return rows.Select(r => new OsitoPolar.Analytics.Service.Domain.Model.Entities.TemperatureReading(
            equipmentId, (decimal)r.Value, new DateTimeOffset(DateTime.SpecifyKind(r.Ts, DateTimeKind.Utc)))).ToList();
    }

    /// <summary>Energy per hour in [from, to): the hourly rollup holds count and average, so kWh = avg * count.</summary>
    public async Task<List<OsitoPolar.Analytics.Service.Domain.Model.Entities.EnergyReading>> GetEnergyAsync(
        int equipmentId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        var rows = await db.Set<TelemetryHourly>().AsNoTracking()
            .Where(h => h.EquipmentId == equipmentId && h.Metric == TelemetryMetrics.Energy && h.Hour >= fromUtc && h.Hour < toUtc)
            .ToListAsync(ct);
        return rows.Select(h => new OsitoPolar.Analytics.Service.Domain.Model.Entities.EnergyReading(
            equipmentId, (decimal)(h.Avg * h.Count), "kwh", new DateTimeOffset(DateTime.SpecifyKind(h.Hour, DateTimeKind.Utc)))).ToList();
    }

    public DateTime UtcNow => clock.GetUtcNow().UtcDateTime;
}

/// <summary>Tells Equipment the newest temperature of a batch so its CurrentTemperature follows telemetry.</summary>
public interface ITemperatureObservedPublisher
{
    Task PublishAsync(IReadOnlyList<OsitoPolar.Shared.Events.Events.EquipmentTemperatureObserved> events, CancellationToken ct = default);
}

public class MassTransitTemperatureObservedPublisher(MassTransit.IPublishEndpoint endpoint) : ITemperatureObservedPublisher
{
    public async Task PublishAsync(IReadOnlyList<OsitoPolar.Shared.Events.Events.EquipmentTemperatureObserved> events, CancellationToken ct = default)
    {
        foreach (var e in events) await endpoint.Publish(e, ct);
    }
}
