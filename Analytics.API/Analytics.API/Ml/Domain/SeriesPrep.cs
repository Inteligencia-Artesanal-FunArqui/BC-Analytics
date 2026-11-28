namespace OsitoPolar.Analytics.Service.Ml.Domain;

/// <summary>Turns irregular samples into a regular grid and computes time-aware statistics.</summary>
public static class SeriesPrep
{
    public static readonly TimeSpan DefaultStep = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Mean-resamples to a regular grid ending at <paramref name="to"/> (exclusive end bin of the last full step).
    /// Gaps of up to <paramref name="maxFillSteps"/> empty bins are forward-filled; a longer gap truncates the series to the
    /// data after it. Fewer than <paramref name="minPoints"/> contiguous points -> insufficient.
    /// </summary>
    public static RegularSeries Resample(IEnumerable<SeriesPoint> points, DateTime from, DateTime to, TimeSpan step,
        int maxFillSteps = 8, int minPoints = 192)
    {
        var start = Floor(from, step);
        var bins = (int)((Floor(to, step) - start) / step);
        if (bins <= 0) return RegularSeries.Insufficient(start, step, "empty window");

        var sum = new double[bins];
        var cnt = new int[bins];
        foreach (var p in points)
        {
            var idx = (int)((p.Ts - start).Ticks / step.Ticks);
            if (idx < 0 || idx >= bins || double.IsNaN(p.Value) || double.IsInfinity(p.Value)) continue;
            sum[idx] += p.Value;
            cnt[idx]++;
        }

        var values = new float[bins];
        var firstValid = -1;
        var lastValue = double.NaN;
        var gap = 0;
        var segStart = -1; // start of the current contiguous (fill-bridged) segment
        for (var i = 0; i < bins; i++)
        {
            if (cnt[i] > 0)
            {
                lastValue = sum[i] / cnt[i];
                values[i] = (float)lastValue;
                if (segStart < 0) segStart = i;
                if (firstValid < 0) firstValid = i;
                gap = 0;
            }
            else
            {
                gap++;
                if (!double.IsNaN(lastValue) && gap <= maxFillSteps && segStart >= 0) values[i] = (float)lastValue;
                else { segStart = -1; lastValue = double.NaN; values[i] = float.NaN; }
            }
        }

        // keep the most recent contiguous run of non-NaN values
        var end = bins - 1;
        while (end >= 0 && float.IsNaN(values[end])) end--;
        if (end < 0) return RegularSeries.Insufficient(start, step, "no data in window");
        if (end < bins - 1) return RegularSeries.Insufficient(start, step, "no recent data (series ended before the window end)");
        var begin = end;
        while (begin > 0 && !float.IsNaN(values[begin - 1])) begin--;
        var len = end - begin + 1;
        if (len < minPoints) return RegularSeries.Insufficient(start, step, $"only {len} contiguous points (need {minPoints})");
        return new RegularSeries(start + step * begin, step, values[begin..(end + 1)], true);
    }

    public static DateTime Floor(DateTime t, TimeSpan step) =>
        new(t.Ticks - t.Ticks % step.Ticks, DateTimeKind.Utc);

    /// <summary>OLS slope in units per HOUR on real timestamps (not on the sample index).</summary>
    public static double SlopePerHour(IReadOnlyList<SeriesPoint> pts)
    {
        if (pts.Count < 3) return 0;
        var t0 = pts[0].Ts;
        double n = pts.Count, sx = 0, sy = 0, sxy = 0, sxx = 0;
        foreach (var p in pts)
        {
            var x = (p.Ts - t0).TotalHours;
            sx += x; sy += p.Value; sxy += x * p.Value; sxx += x * x;
        }
        var den = n * sxx - sx * sx;
        return Math.Abs(den) < 1e-12 ? 0 : (n * sxy - sx * sy) / den;
    }

    public static double SlopePerHour(RegularSeries s, int fromIndex = 0)
    {
        var count = s.Count - fromIndex;
        if (count < 3) return 0;
        var stepH = s.Step.TotalHours;
        double n = count, sx = 0, sy = 0, sxy = 0, sxx = 0;
        for (var i = 0; i < count; i++)
        {
            var x = i * stepH;
            var y = s.Values[fromIndex + i];
            sx += x; sy += y; sxy += x * y; sxx += x * x;
        }
        var den = n * sxx - sx * sx;
        return Math.Abs(den) < 1e-12 ? 0 : (n * sxy - sx * sy) / den;
    }
}
