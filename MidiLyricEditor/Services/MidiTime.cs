using Melanchall.DryWetMidi.Interaction;

namespace MidiLyricEditor.Services;

/// <summary>Exact ms ↔ tick conversion helpers shared by the vocal and instrument writers.</summary>
public static class MidiTime
{
    public static double TicksToMs(TempoMap map, long ticks) =>
        TimeConverter.ConvertTo<MetricTimeSpan>(ticks, map).TotalMicroseconds / 1000.0;

    /// <summary>
    /// Converts ms to the nearest tick. DryWetMidi truncates, so a value that was
    /// produced by <see cref="TicksToMs"/> could land one tick early; we pick whichever
    /// neighbouring tick is closest to the requested time.
    /// </summary>
    public static long MsToTicks(TempoMap map, double ms)
    {
        ms = Math.Max(0, ms);
        long t = TimeConverter.ConvertFrom(new MetricTimeSpan((long)Math.Round(ms * 1000.0)), map);
        long best = t; double bestErr = Math.Abs(TicksToMs(map, t) - ms);
        foreach (long c in new[] { t + 1, t - 1 })
        {
            if (c < 0) continue;
            double err = Math.Abs(TicksToMs(map, c) - ms);
            if (err < bestErr) { best = c; bestErr = err; }
        }
        return best;
    }

    /// <summary>
    /// Returns the original tick when the note time is unchanged since load (so an
    /// unedited note round-trips bit-exact), otherwise converts the new ms.
    /// </summary>
    public static long TicksFor(TempoMap map, double ms, double sourceMs, long sourceTick) =>
        sourceTick >= 0 && !double.IsNaN(sourceMs) && Math.Abs(ms - sourceMs) < 0.0005
            ? sourceTick
            : MsToTicks(map, ms);
}
