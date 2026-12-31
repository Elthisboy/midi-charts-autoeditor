namespace MidiLyricEditor.Services;

/// <summary>
/// Slides of a voice: a «+» note that carries the syllable before it to another pitch. The game draws (and
/// scores) a straight line across the gap between the two notes, so without a gap the tube jumps like a
/// stair. Same measures as tools/vocalai/slides.py: official charts always leave one, ~50–60 ms.
/// </summary>
public static class VocalSlides
{
    public const double SlopeMs = 60, EarlyMs = 45, MinMs = 40, MaxMs = 120;
    /// <summary>How far from the written change the sung pitch is looked at.</summary>
    public const double ReachMs = 60;
    /// <summary>What stays of a note at its own pitch (or half of it when it is shorter).</summary>
    public const double KeepMs = 40;
    /// <summary>Two notes closer than this have no slope of their own.</summary>
    public const double TouchMs = 20;
    /// <summary>From this many semitones a jump only gets a slope when the voice goes all the way.</summary>
    public const int OctaveJump = 11;

    public static bool IsSlide(string? lyric) => (lyric ?? "").TrimStart().StartsWith('+');

    /// <summary>The «+» notes next to the note they carry on, in time order. The notes must be of one voice.</summary>
    public static IEnumerable<(T Prev, T Slide)> Pairs<T>(IEnumerable<T> notes, Func<T, double> start, Func<T, string?> lyric)
    {
        bool any = false;
        T prev = default!;
        foreach (var n in notes.OrderBy(start))
        {
            if (any && IsSlide(lyric(n))) yield return (prev, n);
            prev = n;
            any = true;
        }
    }

    /// <summary>
    /// Where the slope between two notes goes (its start = the new end of the first one, its end = the new
    /// start of the second), where the voice moves when there is a pitch curve. Null: it already has one, or
    /// both have the same pitch, or they are an octave apart and the voice stays where it was.
    /// </summary>
    public static (double From, double To)? Slope(double prevStart, double prevEnd, int prevPitch,
                                                  double start, double end, int pitch, PitchTrack? sung = null)
    {
        if (prevPitch == pitch || start - prevEnd >= TouchMs || end <= start || start <= prevStart) return null;
        if (Math.Abs(pitch - prevPitch) >= OctaveJump && sung is not null)
        {
            double moved = sung.MedianOf(start, end) - sung.MedianOf(prevStart, prevEnd);        // NaN: nobody sings there
            if (!(Math.Abs(moved - (pitch - prevPitch)) <= 4)) return null;
        }
        double low = prevStart + Math.Min(KeepMs, (start - prevStart) / 2), high = end - Math.Min(KeepMs, (end - start) / 2);
        double from = start - EarlyMs, to = from + SlopeMs;
        if (sung is not null && Crossing(sung, start, Math.Max(prevStart, start - ReachMs), Math.Min(end, start + ReachMs), prevPitch, pitch) is { } heard)
        {
            double half = Math.Clamp(heard.To - heard.From, MinMs, MaxMs) / 2, mid = (heard.From + heard.To) / 2;
            double a = Math.Max(mid - half, low), b = Math.Min(mid + half, high);
            if (b - a >= Math.Min(MinMs, high - low) - 0.001) (from, to) = (a, b);
        }
        from = Math.Max(from, low);
        to = Math.Min(to, high);
        return to - from >= 5 ? (from, to) : null;
    }

    /// <summary>When the voice leaves one pitch and gets to the other (any octave); null when it does not.</summary>
    private static (double From, double To)? Crossing(PitchTrack sung, double at, double low, double high, int a, int b)
    {
        int i0 = Math.Max(0, (int)Math.Round(low / sung.HopMs)), i1 = Math.Min(sung.Midi.Length - 1, (int)Math.Round(high / sung.HopMs));
        if (i1 - i0 < 2) return null;
        double Way(int i)
        {
            double y = sung.Midi[i];
            return (y - 12 * Math.Round((y - (a + b) / 2.0) / 12) - a) / (b - a);     // 0 = the old pitch, 1 = the new one
        }
        int best = -1;
        for (int i = i0 + 1; i <= i1; i++)
            if (Way(i - 1) < 0.5 && Way(i) >= 0.5 && (best < 0 || Math.Abs(i * sung.HopMs - at) < Math.Abs(best * sung.HopMs - at))) best = i;
        if (best < 0) return null;
        int s = best - 1, e = best;
        while (s > i0 && Way(s) > 0.2 && Way(s - 1) < Way(s)) s--;
        while (e < i1 && Way(e) < 0.8 && Way(e + 1) > Way(e)) e++;
        return (s * sung.HopMs, e * sung.HopMs);
    }

    /// <summary>Opens the slope of every slide of one voice that has none; how many.</summary>
    public static int Ease(IEnumerable<Models.VocalNote> notes, PitchTrack? sung = null)
    {
        int n = 0;
        foreach (var (p, x) in Pairs(notes.ToList(), z => z.StartMs, z => z.Text).ToList())
        {
            if (Slope(p.StartMs, p.EndMs, p.MidiPitch, x.StartMs, x.EndMs, x.MidiPitch, sung) is not { } s) continue;
            (p.EndMs, x.StartMs) = (s.From, s.To);
            n++;
        }
        return n;
    }

    /// <summary>The syllable left when a note with its own text becomes the slide of another one: no word is lost.</summary>
    public static string JoinLyrics(string? first, string? second)
    {
        string a = (first ?? "").Trim(), b = (second ?? "").Trim().TrimStart('+').Trim();
        if (b.Length == 0) return a;
        if (a.Length == 0) return b;
        return a.EndsWith('-') || a.EndsWith('=') ? a[..^1] + b : a + "§" + b;      // § = two words on one syllable
    }
}
