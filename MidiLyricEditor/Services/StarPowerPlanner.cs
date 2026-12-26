using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Places star power phrases, drum fills and (for vocals) overdrive phrases the way charters do:
/// a phrase of 2–4 bars every 20–30 s on the busiest stretch of the window, never over a solo,
/// nothing in the first seconds; drum fills one beat before a downbeat every four bars, outside
/// star power.
/// </summary>
public static class StarPowerPlanner
{
    public sealed class Options
    {
        /// <summary>Target spacing between the start of one phrase and the next (ms).</summary>
        public double MinGapMs { get; init; } = 20_000;
        public double MaxGapMs { get; init; } = 30_000;
        /// <summary>Phrase length in bars (shorter when bars are slow).</summary>
        public int Bars { get; init; } = 4;
        public int MinNotes { get; init; } = 6;
        public double FirstAfterMs { get; init; } = 8_000;
    }

    public readonly record struct Span(double StartMs, double EndMs);

    /// <summary>Bar lines of the grid inside [0, endMs] (the downbeats).</summary>
    public static List<double> BarLines(TempoGrid grid, double endMs)
    {
        var bars = grid.Lines(0, endMs, 4).Where(l => l.IsBar).Select(l => l.Ms).ToList();
        if (bars.Count == 0 || bars[0] > 1) bars.Insert(0, 0);
        return bars;
    }

    /// <summary>
    /// Star power phrases for a note list (Expert of an instrument, or vocal notes): windows of
    /// <see cref="Options.Bars"/> bars, the busiest one inside each 20–30 s slot, at least
    /// <see cref="Options.MinNotes"/> notes, not overlapping <paramref name="avoid"/> (solos).
    /// </summary>
    public static List<Span> PlanStarPower(IReadOnlyList<(double Start, double End)> notes, TempoGrid grid, double songEndMs,
                                           IReadOnlyList<Span>? avoid = null, Options? opt = null)
    {
        opt ??= new Options();
        var result = new List<Span>();
        if (notes.Count == 0) return result;
        var bars = BarLines(grid, songEndMs);
        if (bars.Count < 3) return result;
        var starts = notes.Select(n => n.Start).OrderBy(s => s).ToList();
        int CountIn(double a, double b)
        {
            int lo = starts.BinarySearch(a); if (lo < 0) lo = ~lo;
            int hi = starts.BinarySearch(b); if (hi < 0) hi = ~hi;
            return Math.Max(0, hi - lo);
        }
        double barMs = bars.Count > 1 ? (bars[^1] - bars[0]) / (bars.Count - 1) : 2000;
        int len = Math.Clamp((int)Math.Round(8_000 / Math.Max(1, barMs)), 1, opt.Bars);   // ≈ 8 s of phrase, up to 4 bars

        double lastEnd = -1e9;
        double slotStart = opt.FirstAfterMs;
        while (slotStart < songEndMs)
        {
            // candidate windows starting inside [slotStart, slotStart + (max - min gap)]
            double slotEnd = slotStart + (opt.MaxGapMs - opt.MinGapMs);
            Span? best = null; int bestCount = 0;
            bool anyBarLeft = false;
            for (int i = 0; i + len < bars.Count; i++)
            {
                double s = bars[i], e = bars[i + len];
                if (s < slotStart) continue;
                anyBarLeft = true;
                if (s > slotEnd && best is not null) break;
                if (s > slotEnd + opt.MaxGapMs) break;            // nothing playable in this slot: move on
                if (s < lastEnd) continue;
                if (avoid is not null && avoid.Any(a => s < a.EndMs && e > a.StartMs)) continue;
                int c = CountIn(s, e);
                if (c < opt.MinNotes) continue;
                if (c > bestCount) { best = new Span(s, e); bestCount = c; }
            }
            if (best is null)
            {
                if (!anyBarLeft) break;
                slotStart += opt.MaxGapMs - opt.MinGapMs + 1;   // a quiet stretch (intro, break): keep looking later
                continue;
            }
            // the phrase starts on the bar of its first note and ends right after its last one (a note
            // on the closing bar line belongs to the next bar)
            var inside = notes.Where(n => n.Start >= best.Value.StartMs && n.Start < best.Value.EndMs).ToList();
            double first = inside.Min(n => n.Start), last = inside.Max(n => n.End);
            double start = bars.Where(b => b <= first + 1).DefaultIfEmpty(best.Value.StartMs).Max();
            var span = new Span(Math.Max(start, best.Value.StartMs), Math.Min(best.Value.EndMs, Math.Max(last + 1, start + 1)));
            result.Add(span);
            lastEnd = span.EndMs;
            slotStart = span.StartMs + opt.MinGapMs;
        }
        return result;
    }

    /// <summary>Vocal overdrive: whole lyric phrases (the busiest one per 20–30 s slot).</summary>
    public static List<Span> PlanVocalOverdrive(IReadOnlyList<VocalPhrase> phrases, IReadOnlyList<VocalNote> notes, double songEndMs, Options? opt = null)
    {
        opt ??= new Options { MinNotes = 4 };
        var result = new List<Span>();
        var ordered = phrases.OrderBy(p => p.StartMs).ToList();
        if (ordered.Count == 0) return result;
        int Count(VocalPhrase p) => notes.Count(n => n.StartMs >= p.StartMs && n.StartMs < p.EndMs);
        double lastEnd = -1e9, slotStart = opt.FirstAfterMs;
        while (slotStart < songEndMs)
        {
            double slotEnd = slotStart + (opt.MaxGapMs - opt.MinGapMs);
            VocalPhrase? best = null; int bestCount = 0;
            bool anyLeft = false;
            foreach (var p in ordered)
            {
                if (p.StartMs < slotStart || p.StartMs < lastEnd) continue;
                anyLeft = true;
                if (p.StartMs > slotEnd && best is not null) break;
                if (p.StartMs > slotEnd + opt.MaxGapMs) break;
                int c = Count(p);
                if (c < opt.MinNotes) continue;
                if (c > bestCount) { best = p; bestCount = c; }
            }
            if (best is null)
            {
                if (!anyLeft) break;
                slotStart += opt.MaxGapMs - opt.MinGapMs + 1;
                continue;
            }
            result.Add(new Span(best.StartMs, best.EndMs));
            lastEnd = best.EndMs;
            slotStart = best.StartMs + opt.MinGapMs;
        }
        return result;
    }

    /// <summary>
    /// Drum fills: the last beat before every fourth downbeat that has a drum note on it, skipping
    /// the first bars and anything inside or right after a star power phrase (the game only shows
    /// a fill when the meter is full, so four bars apart is not intrusive).
    /// </summary>
    public static List<Span> PlanDrumFills(IReadOnlyList<(double Start, double End)> notes, TempoGrid grid, double songEndMs,
                                           IReadOnlyList<Span> starPower, int everyBars = 4)
    {
        var result = new List<Span>();
        if (notes.Count == 0) return result;
        var bars = BarLines(grid, songEndMs);
        var starts = notes.Select(n => n.Start).OrderBy(s => s).ToList();
        bool NoteAt(double ms) { int i = starts.BinarySearch(ms - 15); if (i < 0) i = ~i; return i < starts.Count && starts[i] <= ms + 15; }
        double firstNote = starts[0];
        for (int i = everyBars; i < bars.Count; i += everyBars)
        {
            double down = bars[i];
            if (down < firstNote + 2 * (bars[1] - bars[0])) continue;   // not before the drums have really started
            double beat = grid.MsPerQuarterAt(down);
            double s = down - beat, e = down;
            if (!NoteAt(down)) continue;
            if (starPower.Any(sp => s < sp.EndMs + 2 * beat && e > sp.StartMs - beat)) continue;
            result.Add(new Span(s, e));
        }
        return result;
    }

    /// <summary>
    /// Time spans typed by hand: «0:25-0:47, 1:24-2:01». Times as m:ss, m:ss.s, h:mm:ss or plain seconds;
    /// the two ends joined by -, –, — or «a»; spans separated by commas, semicolons or line breaks.
    /// Pieces that cannot be read are returned in <paramref name="bad"/>.
    /// </summary>
    public static List<Span> ParseSpans(string? text, List<string>? bad = null)
    {
        var result = new List<Span>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        foreach (var raw in text.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var piece = raw.Trim();
            if (piece.Length == 0) continue;
            var m = System.Text.RegularExpressions.Regex.Match(piece,
                @"^(?<a>\d+(?::\d+){0,2}(?:\.\d+)?)\s*(?:-|–|—|a|to|\.\.)\s*(?<b>\d+(?::\d+){0,2}(?:\.\d+)?)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            double a = m.Success ? ParseTime(m.Groups["a"].Value) : -1, b = m.Success ? ParseTime(m.Groups["b"].Value) : -1;
            if (a < 0 || b <= a) { bad?.Add(piece); continue; }
            result.Add(new Span(a, b));
        }
        return result.OrderBy(s => s.StartMs).ToList();
    }

    /// <summary>"1:24" → 84000, "84" → 84000, "0:25.5" → 25500; −1 when unreadable.</summary>
    public static double ParseTime(string text)
    {
        var parts = text.Trim().Split(':');
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) || v < 0) return -1;
            total = total * 60 + v;
        }
        return total * 1000;
    }

    public static string FormatTime(double ms)
    {
        int s = (int)Math.Round(ms / 1000);
        return $"{s / 60}:{s % 60:00}";
    }

    /// <summary>
    /// Snaps hand-typed spans to the notes they contain: a solo starts on its first note and ends when
    /// the last one ends (a span without notes is kept as typed).
    /// </summary>
    public static List<Span> FitToNotes(IEnumerable<Span> spans, IReadOnlyList<(double Start, double End)> notes, double slackMs = 300)
    {
        var result = new List<Span>();
        foreach (var s in spans)
        {
            var inside = notes.Where(n => n.Start >= s.StartMs - slackMs && n.Start <= s.EndMs + slackMs).ToList();
            result.Add(inside.Count == 0 ? s : new Span(inside.Min(n => n.Start), Math.Max(inside.Max(n => n.End), inside.Max(n => n.Start) + 1)));
        }
        return result;
    }

    /// <summary>Applies planned spans to a track as phrases of one kind (replacing that kind).</summary>
    public static void Apply(InstrumentTrack track, PhraseKind kind, IEnumerable<Span> spans)
    {
        foreach (var old in track.Phrases.Where(p => p.Kind == kind).ToList()) track.Phrases.Remove(old);
        foreach (var s in spans) track.Phrases.Add(new InstrumentPhrase { Kind = kind, StartMs = s.StartMs, EndMs = s.EndMs });
    }
}
