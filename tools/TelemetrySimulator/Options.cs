using System.Globalization;

namespace TelemetrySimulator;

public record SimOptions(
    string Mode, string? Out, string Url, int Days, int StepMinutes, int Seed, DateTime End,
    List<SimProfile> Profiles)
{
    public const string Usage = """
        TelemetrySimulator --equipment <id:kind[:drift=<C/day>@<day>]>[,...] [options]
          kind          freezer | refrigerator | coldroom
          --mode        csv (default) | sql | post
          --out         output file for csv/sql (default: telemetry.<mode>)
          --url         Analytics base URL for post mode (default http://localhost:5008)
          --days        history length, default 7
          --step-minutes  sampling step, default 5
          --seed        RNG seed, default 42
          --end         UTC end instant (ISO 8601); default = now. Pin it for reproducible output.
        post mode reads the service token from env TELEMETRY_SERVICE_TOKEN.
        Example: TelemetrySimulator --equipment 1:freezer,2:refrigerator:drift=0.4@3 --days 14 --mode post
        """;

    public static SimOptions Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            if (i + 1 >= args.Length) throw new ArgumentException($"Missing value for {args[i]}.");
            map[args[i][2..]] = args[++i];
        }
        if (!map.TryGetValue("equipment", out var eq)) throw new ArgumentException("--equipment is required.");

        var mode = map.GetValueOrDefault("mode", "csv").ToLowerInvariant();
        if (mode is not ("csv" or "sql" or "post")) throw new ArgumentException("--mode must be csv, sql or post.");
        var days = int.Parse(map.GetValueOrDefault("days", "7"), CultureInfo.InvariantCulture);
        var step = int.Parse(map.GetValueOrDefault("step-minutes", "5"), CultureInfo.InvariantCulture);
        if (days < 1 || step < 1) throw new ArgumentException("--days and --step-minutes must be >= 1.");
        var seed = int.Parse(map.GetValueOrDefault("seed", "42"), CultureInfo.InvariantCulture);
        var end = map.TryGetValue("end", out var e)
            ? DateTime.Parse(e, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)
            : DateTime.UtcNow;
        end = new DateTime(end.Ticks - end.Ticks % TimeSpan.FromMinutes(step).Ticks, DateTimeKind.Utc);
        var start = end.AddDays(-days);

        return new SimOptions(mode, map.GetValueOrDefault("out"), map.GetValueOrDefault("url", "http://localhost:5008"),
            days, step, seed, end, ParseProfiles(eq, start));
    }

    public static List<SimProfile> ParseProfiles(string spec, DateTime rangeStart)
    {
        var list = new List<SimProfile>();
        foreach (var item in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = item.Split(':');
            if (parts.Length is < 2 or > 3 || !int.TryParse(parts[0], out var id) || id <= 0
                || !Enum.TryParse<EquipmentKind>(parts[1], true, out var kind))
                throw new ArgumentException($"Bad equipment spec '{item}'. Expected id:kind[:drift=<C/day>@<day>].");
            FaultSpec? fault = null;
            if (parts.Length == 3)
            {
                var f = parts[2];
                if (!f.StartsWith("drift=") || f[6..].Split('@') is not { Length: 2 } d
                    || !double.TryParse(d[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var perDay)
                    || !double.TryParse(d[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var day))
                    throw new ArgumentException($"Bad fault spec '{f}'. Expected drift=<C/day>@<day>.");
                fault = new FaultSpec(rangeStart.AddDays(day), perDay);
            }
            list.Add(new SimProfile(id, kind, fault));
        }
        return list;
    }
}
