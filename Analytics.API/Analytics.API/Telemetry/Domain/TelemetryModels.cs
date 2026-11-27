namespace OsitoPolar.Analytics.Service.Telemetry.Domain;

/// <summary>Raw time-series sample. Unique on (EquipmentId, Metric, Ts).</summary>
public class TelemetryReading
{
    public long Id { get; set; }
    public int EquipmentId { get; set; }
    public string Metric { get; set; } = string.Empty;
    public DateTime Ts { get; set; }          // UTC
    public double Value { get; set; }
    public string Unit { get; set; } = string.Empty;
    public string? Quality { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Hourly rollup per (EquipmentId, Metric, Hour). Hour is the UTC hour start.</summary>
public class TelemetryHourly
{
    public int EquipmentId { get; set; }
    public string Metric { get; set; } = string.Empty;
    public DateTime Hour { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double Avg { get; set; }
    public int Count { get; set; }
}

public static class TelemetryMetrics
{
    public const string Temperature = "temperature";
    public const string Energy = "energy";
    public const string DoorOpen = "door_open";
    public const string Defrost = "defrost";

    public static readonly string[] All = [Temperature, Energy, DoorOpen, Defrost];

    public static string DefaultUnit(string metric) => metric switch
    {
        Temperature => "celsius",
        Energy => "kwh",
        _ => "bool"
    };
}
