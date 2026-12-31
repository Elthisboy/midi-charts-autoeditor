namespace MidiLyricEditor.Services;

/// <summary>A key: <see cref="Tonic"/> 0 = C … 11 = B, major or (natural) minor.</summary>
public readonly record struct MusicKey(int Tonic, bool Minor)
{
    private static readonly string[] NamesEs = ["Do", "Do♯", "Re", "Mi♭", "Mi", "Fa", "Fa♯", "Sol", "La♭", "La", "Si♭", "Si"];
    private static readonly string[] NamesEn = ["C", "C♯", "D", "E♭", "E", "F", "F♯", "G", "A♭", "A", "B♭", "B"];
    public string Name => (L.IsEnglish ? NamesEn : NamesEs)[Tonic] + (Minor ? L.T(" menor") : L.T(" mayor"));
    public override string ToString() => Name;

    private static readonly int[] MajorSteps = [0, 2, 4, 5, 7, 9, 11];
    private static readonly int[] MinorSteps = [0, 2, 3, 5, 7, 8, 10];

    /// <summary>The 7 pitch classes of the scale, from the tonic.</summary>
    public int[] Scale
    {
        get
        {
            int t = Tonic;
            return (Minor ? MinorSteps : MajorSteps).Select(s => (s + t) % 12).ToArray();
        }
    }

    public bool Contains(int midi) => Scale.Contains(((midi % 12) + 12) % 12);
}

/// <summary>Where a key starts (the song may change key: the last chorus a tone up).</summary>
public readonly record struct KeySpan(double StartMs, MusicKey Key, double Confidence);

/// <summary>A sung note for the theory: start, length, MIDI pitch.</summary>
public readonly record struct TheoryNote(double StartMs, double DurationMs, int Pitch);

/// <summary>
/// Music theory for harmonies: the key of the melody (Krumhansl–Kessler profiles over the sung time,
/// per stretch of the song) and moving notes by steps of the scale, so a «third above» is a major or
/// a minor third as the key asks — not always four semitones.
/// </summary>
public static class HarmonyTheory
{
    private static readonly int[] MajorStepsFromTonic = [0, 2, 4, 5, 7, 9, 11];
    private static readonly int[] MinorStepsFromTonic = [0, 2, 3, 5, 7, 8, 10];

    // Krumhansl & Kessler (1982) key profiles
    private static readonly double[] MajorProfile = [6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88];
    private static readonly double[] MinorProfile = [6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17];

    /// <summary>The key that fits a pitch-class histogram best, and by how much (correlation, −1..1).</summary>
    public static (MusicKey Key, double Score) BestKey(double[] histogram)
    {
        var best = (Key: new MusicKey(0, false), Score: double.NegativeInfinity);
        if (histogram.Sum() <= 0) return (best.Key, 0);
        for (int t = 0; t < 12; t++)
        {
            foreach (var minor in new[] { false, true })
            {
                var prof = minor ? MinorProfile : MajorProfile;
                double s = Correlation(histogram, i => prof[((i - t) % 12 + 12) % 12]);
                if (s > best.Score) best = (new MusicKey(t, minor), s);
            }
        }
        return best;
    }

    private static double Correlation(double[] h, Func<int, double> p)
    {
        double mh = h.Average(), mp = Enumerable.Range(0, 12).Select(p).Average();
        double num = 0, dh = 0, dp = 0;
        for (int i = 0; i < 12; i++)
        {
            double a = h[i] - mh, b = p(i) - mp;
            num += a * b; dh += a * a; dp += b * b;
        }
        return dh <= 0 || dp <= 0 ? 0 : num / Math.Sqrt(dh * dp);
    }

    /// <summary>Histogram of pitch classes weighted by sung time (long notes say more about the key).</summary>
    public static double[] Histogram(IEnumerable<TheoryNote> notes)
    {
        var h = new double[12];
        foreach (var n in notes) h[((n.Pitch % 12) + 12) % 12] += Math.Min(n.DurationMs, 2000);
        return h;
    }

    public static MusicKey DetectKey(IEnumerable<TheoryNote> notes) => BestKey(Histogram(notes)).Key;

    /// <summary>
    /// The key along the song: the key of each ~40 s stretch (notes of the 20 s on each side), kept only
    /// when it holds for a while and clearly beats the key of the whole song — a modulation, not the
    /// passing chords of one verse. Always at least one span, from 0.
    /// </summary>
    public static List<KeySpan> DetectKeys(IReadOnlyList<TheoryNote> notes, double windowMs = 20000, double minSpanMs = 25000)
    {
        var sorted = notes.OrderBy(n => n.StartMs).ToList();
        var (global, gScore) = BestKey(Histogram(sorted));
        if (sorted.Count < 24) return [new(0, global, gScore)];

        double end = sorted[^1].StartMs + sorted[^1].DurationMs;
        var local = new List<(double At, MusicKey Key)>();
        for (double t = sorted[0].StartMs; t <= end; t += 5000)
        {
            var win = sorted.Where(n => n.StartMs + n.DurationMs > t - windowMs && n.StartMs < t + windowMs).ToList();
            if (win.Count < 8) { local.Add((t, global)); continue; }
            var h = Histogram(win);
            var (k, s) = BestKey(h);
            double sg = Correlation(h, i => (global.Minor ? MinorProfile : MajorProfile)[((i - global.Tonic) % 12 + 12) % 12]);
            local.Add((t, s > sg + 0.12 ? k : global));
        }

        // runs of the same key; short ones join their neighbours
        var spans = new List<KeySpan>();
        int i0 = 0;
        for (int i = 1; i <= local.Count; i++)
        {
            if (i < local.Count && local[i].Key == local[i0].Key) continue;
            double a = local[i0].At, b = i < local.Count ? local[i].At : end;
            var key = local[i0].Key;
            if (spans.Count > 0 && (b - a < minSpanMs || spans[^1].Key == key))
                key = spans[^1].Key;
            if (spans.Count == 0 || spans[^1].Key != key)
            {
                var span = sorted.Where(n => n.StartMs >= a && n.StartMs < b).ToList();
                spans.Add(new(spans.Count == 0 ? 0 : a, key, span.Count > 0 ? BestKey(Histogram(span)).Score : gScore));
            }
            i0 = i;
        }
        // a first span that is short (an intro) takes the key of what follows
        if (spans.Count > 1 && spans[1].StartMs < minSpanMs) spans.RemoveAt(0);
        spans[0] = spans[0] with { StartMs = 0 };
        return spans;
    }

    public static MusicKey KeyAt(IReadOnlyList<KeySpan> spans, double ms)
    {
        var k = spans[0].Key;
        foreach (var s in spans) if (s.StartMs <= ms) k = s.Key; else break;
        return k;
    }

    /// <summary>
    /// Moves a pitch <paramref name="steps"/> steps along the scale (2 = a third, 4 = a fifth, 5 = a sixth,
    /// 7 = an octave; negative = down). A note outside the scale moves like the scale note under it and
    /// keeps its chromatic step.
    /// </summary>
    public static int ShiftByDegrees(int midi, int steps, MusicKey key)
    {
        var offs = key.Minor ? MinorStepsFromTonic : MajorStepsFromTonic;
        int below = 0;
        while (!key.Contains(midi - below)) below++;
        int rel = midi - below - key.Tonic;                 // the scale note under it, from the tonic of octave 0
        int octave = (int)Math.Floor(rel / 12.0);
        int deg = Array.IndexOf(offs, rel - 12 * octave);
        int target = deg + steps;
        int o2 = (int)Math.Floor(target / 7.0);
        int d2 = target - 7 * o2;
        return key.Tonic + 12 * (octave + o2) + offs[d2] + below;
    }

    /// <summary>
    /// A harmony line for <paramref name="lead"/>: each note moved <paramref name="steps"/> scale steps in
    /// the key of its moment, kept inside the game's range (36–84) by octaves.
    /// </summary>
    public static List<int> Harmonize(IReadOnlyList<TheoryNote> lead, int steps, IReadOnlyList<KeySpan> keys, int lo = 36, int hi = 84)
    {
        var res = new List<int>(lead.Count);
        foreach (var n in lead)
        {
            int p = ShiftByDegrees(n.Pitch, steps, KeyAt(keys, n.StartMs));
            while (p > hi) p -= 12;
            while (p < lo) p += 12;
            res.Add(p);
        }
        return res;
    }
}
