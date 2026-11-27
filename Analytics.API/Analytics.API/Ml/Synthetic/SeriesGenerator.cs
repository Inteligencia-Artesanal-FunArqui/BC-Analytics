namespace OsitoPolar.Analytics.Service.Ml.Synthetic;

public enum EquipmentKind { Freezer, Refrigerator, ColdRoom }

/// <summary>Slow degradation: temperature creeps up by DriftPerDay degrees per day after Start.</summary>
public record FaultSpec(DateTime Start, double DriftPerDay);

public record SimProfile(int EquipmentId, EquipmentKind Kind, FaultSpec? Fault = null);

public record SimReading(int EquipmentId, string Metric, double Value, string Unit, DateTime Timestamp);

/// <summary>
/// Deterministic cold-chain telemetry: setpoint + daily cycle + compressor sawtooth + noise
/// + door-open spikes + defrost cycles (+ optional drift fault). Same inputs, same output.
/// </summary>
public static class SeriesGenerator
{
    private record Kind(double Setpoint, double DailyAmp, double CycleMin, double SawAmp, double Noise,
        double DoorsPerHour, double DoorMag, double DoorMaxMin, double DefrostEveryH, double DefrostMin,
        double DefrostBump, double CompressorKw);

    private static Kind Params(EquipmentKind k) => k switch
    {
        EquipmentKind.Freezer => new(-18, 0.6, 22, 1.2, 0.12, 0.6, 4.0, 4, 8, 25, 6.0, 0.45),
        EquipmentKind.Refrigerator => new(4, 0.5, 15, 0.8, 0.10, 1.0, 3.0, 3, 12, 20, 3.0, 0.25),
        _ => new(2, 0.4, 30, 0.6, 0.10, 0.5, 2.5, 5, 24, 25, 2.0, 0.90)
    };

    public static double Setpoint(EquipmentKind kind) => Params(kind).Setpoint;

    public static IEnumerable<SimReading> Generate(SimProfile profile, DateTime fromUtc, DateTime toUtc, TimeSpan step, int seed)
    {
        if (step <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(step));
        var p = Params(profile.Kind);
        var rnd = new Random(unchecked(seed * 1_000_003 + profile.EquipmentId));
        var dtMin = step.TotalMinutes;
        var doorOpenUntil = DateTime.MinValue;
        var doorMag = 0.0;
        var doorEffect = 0.0;
        var stagger = (profile.EquipmentId * 37) % 600; // minutes, so devices do not defrost in lockstep

        for (var ts = fromUtc; ts <= toUtc; ts += step)
        {
            // Fixed number of draws per step keeps the stream aligned whatever branch runs.
            double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(), u3 = 1 - rnd.NextDouble(), u4 = rnd.NextDouble();
            double doorRoll = rnd.NextDouble(), durRoll = rnd.NextDouble(), magRoll = rnd.NextDouble();
            var tempNoise = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2) * p.Noise;
            var energyNoise = Math.Sqrt(-2 * Math.Log(u3)) * Math.Cos(2 * Math.PI * u4) * 0.02;

            var minutes = (ts - DateTime.UnixEpoch).TotalMinutes;
            var hourOfDay = ts.Hour + ts.Minute / 60.0;

            // doors: rare at night, frequent during the day
            var rate = (hourOfDay is >= 7 and < 21 ? 1.0 : 0.1) * p.DoorsPerHour;
            if (ts >= doorOpenUntil && doorRoll < rate * dtMin / 60.0)
            {
                doorOpenUntil = ts.AddMinutes(Math.Max(dtMin, 1 + durRoll * (p.DoorMaxMin - 1)));
                doorMag = p.DoorMag * (0.6 + 0.8 * magRoll);
            }
            var doorOpen = ts < doorOpenUntil;
            doorEffect = doorOpen
                ? doorEffect + (doorMag - doorEffect) * (1 - Math.Exp(-dtMin / 3))
                : doorEffect * Math.Exp(-dtMin / 10);

            // defrost: analytic schedule
            var cycleMinutes = p.DefrostEveryH * 60;
            var inCycle = ((minutes + stagger) % cycleMinutes + cycleMinutes) % cycleMinutes;
            var defrost = inCycle < p.DefrostMin;
            var defrostBump = defrost ? p.DefrostBump * Math.Sin(Math.PI * (inCycle / p.DefrostMin)) : 0;

            // compressor triangle wave (on 45% of the cycle), off during defrost
            var phase = (minutes % p.CycleMin) / p.CycleMin;
            var compressorOn = !defrost && phase < 0.45;
            var tri = phase < 0.45
                ? p.SawAmp - 2 * p.SawAmp * (phase / 0.45)
                : -p.SawAmp + 2 * p.SawAmp * ((phase - 0.45) / 0.55);

            var daily = p.DailyAmp * Math.Sin(2 * Math.PI * (hourOfDay - 9) / 24); // peaks mid-afternoon
            var drift = profile.Fault is { } f && ts >= f.Start ? f.DriftPerDay * (ts - f.Start).TotalDays : 0;

            var temp = p.Setpoint + daily + tri + doorEffect + defrostBump + drift + tempNoise;
            var kw = 0.04 + (compressorOn ? p.CompressorKw : 0) + (defrost ? 0.6 : 0)
                     + (doorOpen ? 0.03 : 0) + Math.Max(0, drift) * 0.05 + energyNoise;

            var id = profile.EquipmentId;
            yield return new SimReading(id, "temperature", Math.Round(Math.Clamp(temp, -80, 150), 2), "celsius", ts);
            yield return new SimReading(id, "energy", Math.Round(Math.Max(0, kw), 3), "kw", ts);
            yield return new SimReading(id, "door_open", doorOpen ? 1 : 0, "bool", ts);
            yield return new SimReading(id, "defrost", defrost ? 1 : 0, "bool", ts);
        }
    }
}
