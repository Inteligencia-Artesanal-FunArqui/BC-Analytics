using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace TelemetrySimulator;

public static class Sinks
{
    private static string Ts(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    public static async Task<int> WriteCsvAsync(IEnumerable<SimReading> rows, string path)
    {
        var n = 0;
        await using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        await w.WriteLineAsync("equipment_id,metric,ts,value,unit");
        foreach (var r in rows)
        {
            await w.WriteLineAsync($"{r.EquipmentId},{r.Metric},{Ts(r.Timestamp)},{Num(r.Value)},{r.Unit}");
            n++;
        }
        return n;
    }

    /// <summary>INSERT IGNORE keeps the seed re-runnable thanks to the unique (equipment, metric, ts) key.</summary>
    public static async Task<int> WriteSqlAsync(IEnumerable<SimReading> rows, string path, int chunk = 500)
    {
        var n = 0;
        await using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        foreach (var batch in rows.Chunk(chunk))
        {
            await w.WriteLineAsync("INSERT IGNORE INTO telemetry_readings (equipment_id, metric, ts, value, unit, quality, created_at) VALUES");
            await w.WriteLineAsync(string.Join(",\n", batch.Select(r =>
                $"({r.EquipmentId}, '{r.Metric}', '{Ts(r.Timestamp)}', {Num(r.Value)}, '{r.Unit}', NULL, UTC_TIMESTAMP(6))")) + ";");
            n += batch.Length;
        }
        return n;
    }

    public static async Task<(int accepted, int duplicates, int rejected)> PostBatchesAsync(
        IEnumerable<SimReading> rows, string baseUrl, string token, int batchSize = 1000, HttpMessageHandler? handler = null)
    {
        using var http = handler == null ? new HttpClient() : new HttpClient(handler);
        http.BaseAddress = new Uri(baseUrl);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        int accepted = 0, dup = 0, rej = 0;
        foreach (var batch in rows.Chunk(batchSize))
        {
            var payload = batch.Select(r => new { equipmentId = r.EquipmentId, metric = r.Metric, value = r.Value, unit = r.Unit, timestamp = DateTime.SpecifyKind(r.Timestamp, DateTimeKind.Utc) });
            var res = await http.PostAsJsonAsync("/api/v1/analytics/readings:batch", payload);
            res.EnsureSuccessStatusCode();
            var body = await res.Content.ReadFromJsonAsync<BatchResult>() ?? new BatchResult();
            accepted += body.Accepted; dup += body.Duplicates; rej += body.Rejected?.Count ?? 0;
        }
        return (accepted, dup, rej);
    }

    private record BatchResult(int Accepted = 0, int Duplicates = 0, List<object>? Rejected = null);
}
