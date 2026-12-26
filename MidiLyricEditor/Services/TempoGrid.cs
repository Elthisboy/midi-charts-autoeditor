using Melanchall.DryWetMidi.Interaction;

namespace MidiLyricEditor.Services;

/// <summary>
/// Musical grid derived from a MIDI tempo map: converts ms ↔ beats, snaps times to
/// beat subdivisions and enumerates beat/bar lines for rendering. Handles tempo and
/// time-signature changes mid-song. A fixed-BPM grid is used when no map is loaded.
/// </summary>
public sealed class TempoGrid
{
    // Tempo segment: from StartMs, one quarter note lasts MsPerQuarter.
    private readonly record struct Segment(double StartMs, double StartQuarters, double MsPerQuarter);
    // Time signature change: at quarter position StartQ, bars have QuartersPerBar quarters.
    private readonly record struct Signature(double StartQ, int Numerator, int Denominator, long BarIndexAtStart)
    {
        public double QuartersPerBar => Numerator * 4.0 / Denominator;
    }

    private readonly List<Segment> _segments;
    private readonly List<Signature> _signatures;

    public double TotalMs { get; }

    private TempoGrid(List<Segment> segments, List<Signature> signatures, double totalMs)
    {
        _segments = segments;
        _signatures = signatures;
        TotalMs = totalMs;
    }

    /// <summary>Constant tempo grid (fallback when no MIDI file is loaded).</summary>
    public static TempoGrid Fixed(double bpm = 120.0, int beatsPerBar = 4, double totalMs = 300_000)
    {
        bpm = bpm > 0 ? bpm : 120.0;
        return new TempoGrid(
            [new Segment(0, 0, 60_000.0 / bpm)],
            [new Signature(0, Math.Max(1, beatsPerBar), 4, 0)],
            totalMs);
    }

    /// <summary>Builds the grid from a DryWetMidi tempo map.</summary>
    public static TempoGrid FromTempoMap(TempoMap map, double totalMs)
    {
        var segments = new List<Segment>();
        var tpq = (map.TimeDivision as Melanchall.DryWetMidi.Core.TicksPerQuarterNoteTimeDivision)?.TicksPerQuarterNote ?? 480;

        double curMs = 0, curQ = 0;
        double msPerQ = 60_000.0 / map.GetTempoAtTime((MidiTimeSpan)0).BeatsPerMinute;
        long lastTick = 0;
        segments.Add(new Segment(0, 0, msPerQ));

        foreach (var change in map.GetTempoChanges())
        {
            long tick = change.Time;
            if (tick <= 0) { msPerQ = 60_000.0 / change.Value.BeatsPerMinute; segments[0] = new Segment(0, 0, msPerQ); continue; }
            double dq = (tick - lastTick) / (double)tpq;
            curMs += dq * msPerQ;
            curQ  += dq;
            msPerQ = 60_000.0 / change.Value.BeatsPerMinute;
            segments.Add(new Segment(curMs, curQ, msPerQ));
            lastTick = tick;
        }

        var signatures = new List<Signature>();
        var ts0 = map.GetTimeSignatureAtTime((MidiTimeSpan)0);
        signatures.Add(new Signature(0, ts0.Numerator, ts0.Denominator, 0));
        foreach (var change in map.GetTimeSignatureChanges())
        {
            long tick = change.Time;
            if (tick <= 0) { signatures[0] = new Signature(0, change.Value.Numerator, change.Value.Denominator, 0); continue; }
            double q = tick / (double)tpq;
            var prev = signatures[^1];
            long barsSoFar = prev.BarIndexAtStart + (long)Math.Floor((q - prev.StartQ) / prev.QuartersPerBar + 1e-9);
            signatures.Add(new Signature(q, change.Value.Numerator, change.Value.Denominator, barsSoFar));
        }

        return new TempoGrid(segments, signatures, totalMs);
    }

    // ── Conversion ────────────────────────────────────────────────────

    /// <summary>Milliseconds → quarter-note position (fractional).</summary>
    public double MsToQuarters(double ms)
    {
        if (ms <= 0) return ms / _segments[0].MsPerQuarter;
        var seg = _segments[0];
        for (int i = _segments.Count - 1; i >= 0; i--)
            if (_segments[i].StartMs <= ms) { seg = _segments[i]; break; }
        return seg.StartQuarters + (ms - seg.StartMs) / seg.MsPerQuarter;
    }

    /// <summary>Quarter-note position → milliseconds.</summary>
    public double QuartersToMs(double q)
    {
        if (q <= 0) return q * _segments[0].MsPerQuarter;
        var seg = _segments[0];
        for (int i = _segments.Count - 1; i >= 0; i--)
            if (_segments[i].StartQuarters <= q) { seg = _segments[i]; break; }
        return seg.StartMs + (q - seg.StartQuarters) * seg.MsPerQuarter;
    }

    /// <summary>Ms per quarter note at a given time (for zoom heuristics).</summary>
    public double MsPerQuarterAt(double ms)
    {
        var seg = _segments[0];
        for (int i = _segments.Count - 1; i >= 0; i--)
            if (_segments[i].StartMs <= ms) { seg = _segments[i]; break; }
        return seg.MsPerQuarter;
    }

    /// <summary>
    /// Snaps <paramref name="ms"/> to the nearest grid line of the given division
    /// (4 = quarter, 8 = eighth, 16 = sixteenth, 12 = eighth triplet, …).
    /// </summary>
    public double Snap(double ms, int division)
    {
        if (division <= 0) return ms;
        double step = 4.0 / division;           // in quarters
        double q = MsToQuarters(ms);
        return QuartersToMs(Math.Round(q / step) * step);
    }

    /// <summary>Same as <see cref="Snap"/> but always rounds down (floor).</summary>
    public double SnapFloor(double ms, int division)
    {
        if (division <= 0) return ms;
        double step = 4.0 / division;
        return QuartersToMs(Math.Floor(MsToQuarters(ms) / step) * step);
    }

    /// <summary>Time in ms of the next/previous grid line strictly after/before <paramref name="ms"/>.</summary>
    public double Step(double ms, int division, int direction)
    {
        double step = 4.0 / Math.Max(1, division);
        double q = MsToQuarters(ms) / step;
        double target = direction > 0 ? Math.Floor(q + 1e-6) + 1 : Math.Ceiling(q - 1e-6) - 1;
        return Math.Max(0, QuartersToMs(target * step));
    }

    // ── Bars / beats ──────────────────────────────────────────────────

    public readonly record struct GridLine(double Ms, bool IsBar, bool IsBeat, long BarNumber);

    /// <summary>
    /// Enumerates grid lines between two times: subdivision lines, beat lines and bar lines
    /// (bar numbers are 1-based like every charting tool).
    /// </summary>
    public IEnumerable<GridLine> Lines(double fromMs, double toMs, int division)
    {
        double step = 4.0 / Math.Max(1, division);
        double q0 = Math.Max(0, MsToQuarters(Math.Max(0, fromMs)));
        double q1 = MsToQuarters(toMs);
        double q = Math.Floor(q0 / step) * step;

        for (; q <= q1; q += step)
        {
            var sig = SignatureAt(q);
            double barLen = sig.QuartersPerBar;
            double beatLen = 4.0 / sig.Denominator;
            double rel = q - sig.StartQ;
            double inBar = rel - Math.Floor(rel / barLen + 1e-9) * barLen;
            bool isBar  = Math.Abs(inBar) < 1e-6 || Math.Abs(inBar - barLen) < 1e-6;
            bool isBeat = Math.Abs(inBar / beatLen - Math.Round(inBar / beatLen)) < 1e-6;
            long bar = sig.BarIndexAtStart + (long)Math.Floor(rel / barLen + 1e-9) + 1;
            yield return new GridLine(QuartersToMs(q), isBar, isBeat, bar);
        }
    }

    /// <summary>
    /// The bar <paramref name="ms"/> falls in: where it starts, where the next one starts and how
    /// many quarter notes it holds. Used to cut or move a song on a bar line instead of mid-bar.
    /// </summary>
    public (double StartMs, double NextMs, double QuartersPerBar) BarAt(double ms)
    {
        double q = MsToQuarters(Math.Max(0, ms));
        var sig = SignatureAt(q);
        double barsIn = Math.Floor((q - sig.StartQ) / sig.QuartersPerBar + 1e-9);
        double startQ = sig.StartQ + barsIn * sig.QuartersPerBar;
        return (QuartersToMs(startQ), QuartersToMs(startQ + sig.QuartersPerBar), sig.QuartersPerBar);
    }

    /// <summary>Quarter position where the bar holding quarter <paramref name="q"/> starts (a hair of
    /// tolerance, so a note a rounding error before a bar line counts as on it).</summary>
    public double BarStartQuarters(double q)
    {
        var sig = SignatureAt(q + 1e-6);
        double barsIn = Math.Floor((q - sig.StartQ) / sig.QuartersPerBar + 1e-6);
        return sig.StartQ + barsIn * sig.QuartersPerBar;
    }

    private Signature SignatureAt(double q)
    {
        var sig = _signatures[0];
        for (int i = _signatures.Count - 1; i >= 0; i--)
            if (_signatures[i].StartQ <= q + 1e-9) { sig = _signatures[i]; break; }
        return sig;
    }

    /// <summary>"bar.beat" label for a time, e.g. "12.3".</summary>
    public string Label(double ms)
    {
        double q = MsToQuarters(ms);
        var sig = SignatureAt(q);
        double rel = q - sig.StartQ;
        long bar = sig.BarIndexAtStart + (long)Math.Floor(rel / sig.QuartersPerBar + 1e-9) + 1;
        double inBar = rel - Math.Floor(rel / sig.QuartersPerBar + 1e-9) * sig.QuartersPerBar;
        int beat = (int)Math.Floor(inBar / (4.0 / sig.Denominator) + 1e-9) + 1;
        return $"{bar}.{beat}";
    }

    public double BpmAt(double ms) => 60_000.0 / MsPerQuarterAt(ms);
}
