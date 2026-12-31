using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// The Expert of a track that only came with lower difficulties: the notes the AI hears in the audio, tied to
/// the ones somebody already charted. On official charts 99 % of the Hard, Medium and Easy notes are also in
/// Expert, so the hardest difficulty the track has (the guide) goes in whole and the AI only fills between
/// its notes, in its colours. The lower difficulties are read, never written.
/// Measured hiding the real Expert of official charts (guitar 12, bass and drums 13 songs): with a Hard as
/// guide the onsets go from F1 0.74 / 0.90 / 0.92 (AI alone) to 0.87 / 0.95 / 0.93, and the exact colours from
/// 27 / 46 / 73 % to 77 / 93 / 91 %.
/// </summary>
public static class ExpertFromLower
{
    private const double ChordMs = 10;
    /// <summary>A generated onset this close to a guide one is the same hit.</summary>
    private const double SameHitMs = 60;
    /// <summary>One this close that already gave its place to another guide note is heard twice: out.</summary>
    private const double TwiceMs = 45;
    /// <summary>How far the colours the guide gives to a generated shape are looked up.</summary>
    private const double NearMs = 8_000;
    /// <summary>A guide note held longer than this is held on Expert too: nothing goes inside.</summary>
    private const double HeldMs = 300;

    private sealed record Hit(double Ms, List<InstrumentNote> Notes)
    {
        public int Shape { get; } = Notes.Aggregate(0, (s, n) => s | 1 << n.Lane);
        public double End { get; } = Notes.Max(n => n.EndMs);
    }

    /// <summary>The hardest difficulty with notes of a track without Expert; null when it has one or is empty.</summary>
    public static Difficulty? GuideOf(InstrumentTrack track) =>
        track.NotesByDifficulty[Difficulty.Expert].Count > 0 ? null
        : new[] { Difficulty.Hard, Difficulty.Medium, Difficulty.Easy }.Where(d => track.NotesByDifficulty[d].Count > 0)
            .Select(d => (Difficulty?)d).FirstOrDefault();

    /// <summary>
    /// What to import into a track without Expert: its Expert, and the lower difficulties it lacks made from
    /// it. The ones it has are not in the result.
    /// </summary>
    public static Dictionary<Difficulty, List<InstrumentNote>> Complete(InstrumentTrack track, IEnumerable<InstrumentNote> generated, TempoGrid grid)
    {
        var guide = GuideOf(track) ?? throw new InvalidOperationException(L.F($"{track.Name} no tiene dificultades que sirvan de guía."));
        var made = new InstrumentTrack(track.Instrument);
        foreach (var n in Merge(track.Instrument, guide, track.NotesByDifficulty[guide], generated, grid)) made.NotesByDifficulty[Difficulty.Expert].Add(n);
        var missing = DifficultyReducer.Lower.Where(d => track.NotesByDifficulty[d].Count == 0).ToList();
        DifficultyReducer.Apply(made, grid, missing);
        return missing.Append(Difficulty.Expert).ToDictionary(d => d, d => made.NotesByDifficulty[d].ToList());
    }

    /// <summary>The Expert notes (new objects) from the guide difficulty and what the AI heard.</summary>
    public static List<InstrumentNote> Merge(InstrumentType inst, Difficulty level, IEnumerable<InstrumentNote> guide,
                                             IEnumerable<InstrumentNote> generated, TempoGrid grid)
    {
        var fixedHits = Group(guide);
        var heard = Group(generated);
        if (fixedHits.Count == 0) return heard.SelectMany(h => h.Notes).Select(n => Copy(n, n.StartMs, n.Lane)).ToList();
        var at = fixedHits.Select(h => h.Ms).ToArray();
        var heardAt = heard.Select(h => h.Ms).ToArray();

        // each guide note with the closest generated one, once
        var guideOf = new Dictionary<int, int>();
        for (int i = 0; i < at.Length && heardAt.Length > 0; i++)
        {
            int j = Nearest(heardAt, at[i]);
            double off = Math.Abs(heardAt[j] - at[i]);
            if (off <= SameHitMs && (!guideOf.TryGetValue(j, out int k) || off < Math.Abs(heardAt[j] - at[k]))) guideOf[j] = i;
        }
        var heardOf = guideOf.ToDictionary(p => p.Value, p => p.Key);

        // Easy guitar is squeezed into three lanes: its colours say little about Expert's
        bool ownColours = inst == InstrumentType.Guitar && level == Difficulty.Easy;
        var hits = new List<(double Ms, List<InstrumentNote> Notes)>();
        for (int i = 0; i < fixedHits.Count; i++)
        {
            var g = fixedHits[i];
            var h = heardOf.TryGetValue(i, out int j) ? heard[j] : null;
            var notes = (ownColours && h is not null ? h : g).Notes.Select(n => Copy(n, g.Ms, n.Lane)).ToList();
            foreach (var n in notes) n.DurationMs = g.End - g.Ms;
            if (inst == InstrumentType.Drums)
            {
                // the kick is what the lower difficulties drop first
                if (h?.Notes.FirstOrDefault(n => n.Lane == 0) is { } kick && notes.All(n => n.Lane != 0)) notes.Insert(0, Copy(kick, g.Ms, 0));
            }
            else
            {
                bool hopo = g.Notes.Any(n => n.IsHopo) || h is not null && h.Notes.Any(n => n.IsHopo);
                bool strum = !hopo && h is not null && h.Notes.Any(n => n.IsStrum);
                foreach (var n in notes) { n.IsHopo = hopo; n.IsStrum = strum; }
            }
            hits.Add((g.Ms, notes));
        }

        var pairs = heardOf.OrderBy(p => p.Key).Select(p => (at[p.Key], heard[p.Value].Shape, fixedHits[p.Key].Shape)).ToList();
        for (int j = 0; j < heard.Count; j++)
        {
            if (guideOf.ContainsKey(j)) continue;
            var h = heard[j];
            double away = Math.Abs(at[Nearest(at, h.Ms)] - h.Ms);
            if (away <= TwiceMs || away > Reach(inst, level) * grid.MsPerQuarterAt(h.Ms) * 1.05) continue;
            if (inst != InstrumentType.Drums && Array.BinarySearch(at, h.Ms) is var s && (s < 0 ? ~s - 1 : s) is >= 0 and var k
                && fixedHits[k].End - at[k] > Math.Max(HeldMs, DifficultyReducer.SustainCutoffMs(grid, at[k])) && h.Ms < fixedHits[k].End - 30) continue;
            int shape = inst == InstrumentType.Drums || ownColours ? h.Shape : GuideColours(pairs, h);
            var lanes = Enumerable.Range(0, 31).Where(l => (shape >> l & 1) == 1);
            hits.Add((h.Ms, lanes.Select(l => Copy(h.Notes.FirstOrDefault(n => n.Lane == l) ?? h.Notes[0], h.Ms, l)).ToList()));
        }

        hits.Sort((a, b) => a.Ms.CompareTo(b.Ms));
        for (int i = 0; i < hits.Count; i++)
        {
            var (ms, notes) = hits[i];
            double gap = i + 1 < hits.Count ? hits[i + 1].Ms - ms - 20 : double.MaxValue;
            bool same = i > 0 && notes.Select(n => n.Lane).Order().SequenceEqual(hits[i - 1].Notes.Select(n => n.Lane).Order());
            foreach (var n in notes)
            {
                n.DurationMs = Math.Max(0, Math.Min(n.DurationMs, gap));
                if (same) n.IsHopo = false;                      // the same note again is picked
            }
        }
        return hits.SelectMany(h => h.Notes).ToList();
    }

    /// <summary>
    /// How far (beats) from a guide note a generated one is still believed. The guitar model fills rests with
    /// other instruments, and a note standing on its own would be on Hard as well; bass and drums hear true.
    /// </summary>
    private static double Reach(InstrumentType inst, Difficulty level) =>
        inst is InstrumentType.Bass or InstrumentType.Drums ? double.PositiveInfinity
        : level switch { Difficulty.Hard => 0.5, Difficulty.Medium => 1.0, _ => 2.0 };

    /// <summary>The shape the guide has where the AI heard this same one, the nearer the more it counts.</summary>
    private static int GuideColours(List<(double Ms, int Heard, int Guide)> pairs, Hit h)
    {
        var best = pairs.Where(p => p.Heard == h.Shape && Math.Abs(p.Ms - h.Ms) <= NearMs)
            .GroupBy(p => p.Guide).Select(g => (g.Key, Weight: g.Sum(p => 1 / (300 + Math.Abs(p.Ms - h.Ms)))))
            .OrderByDescending(g => g.Weight).FirstOrDefault();
        return best.Weight > 0 ? best.Key : h.Shape;
    }

    private static List<Hit> Group(IEnumerable<InstrumentNote> notes)
    {
        var groups = new List<List<InstrumentNote>>();
        foreach (var n in notes.OrderBy(n => n.StartMs).ThenBy(n => n.Lane))
            if (groups.Count > 0 && n.StartMs - groups[^1][0].StartMs <= ChordMs)
            {
                if (groups[^1].All(x => x.Lane != n.Lane)) groups[^1].Add(n);
            }
            else groups.Add([n]);
        return groups.Select(g => new Hit(g[0].StartMs, g)).ToList();
    }

    private static int Nearest(double[] sorted, double ms)
    {
        int i = Array.BinarySearch(sorted, ms);
        if (i >= 0) return i;
        i = ~i;
        return i == 0 ? 0 : i == sorted.Length || ms - sorted[i - 1] <= sorted[i] - ms ? i - 1 : i;
    }

    private static InstrumentNote Copy(InstrumentNote n, double ms, int lane) => new()
    {
        StartMs = ms, DurationMs = n.DurationMs, Lane = lane, IsHopo = n.IsHopo, IsStrum = n.IsStrum,
        IsTom = n.IsTom && lane is >= 2 and <= 4, IsGhost = n.IsGhost, Velocity = n.Velocity,
    };
}
