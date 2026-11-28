using TelemetrySimulator;

SimOptions opts;
try { opts = SimOptions.Parse(args); }
catch (Exception ex) when (ex is ArgumentException or FormatException)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(SimOptions.Usage);
    return 2;
}

var from = opts.End.AddDays(-opts.Days);
var step = TimeSpan.FromMinutes(opts.StepMinutes);
IEnumerable<SimReading> Rows() =>
    opts.Profiles.SelectMany(p => SeriesGenerator.Generate(p, from, opts.End, step, opts.Seed));

switch (opts.Mode)
{
    case "csv":
    {
        var path = opts.Out ?? "telemetry.csv";
        Console.WriteLine($"Wrote {await Sinks.WriteCsvAsync(Rows(), path)} rows to {path}");
        break;
    }
    case "sql":
    {
        var path = opts.Out ?? "telemetry.sql";
        Console.WriteLine($"Wrote {await Sinks.WriteSqlAsync(Rows(), path)} rows to {path}");
        break;
    }
    default:
    {
        var token = Environment.GetEnvironmentVariable("TELEMETRY_SERVICE_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.Error.WriteLine("Set TELEMETRY_SERVICE_TOKEN (a role=service JWT) for post mode.");
            return 2;
        }
        var (a, d, r) = await Sinks.PostBatchesAsync(Rows(), opts.Url, token);
        Console.WriteLine($"Posted: accepted={a} duplicates={d} rejected={r}");
        break;
    }
}
return 0;
