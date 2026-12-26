using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Builds Hard / Medium / Easy from the Expert of a track, so a hand-edited Expert does not leave the
/// lower difficulties behind. Same rules as the chart generator (<c>tools/vocalai/chartai.py</c>:
/// <c>thin</c>, <c>squeeze_lanes</c>, <c>legal_chord</c>, <c>sustain_for</c>), measured against the
/// official charts of the library (150 songs, <c>InstrumentLibraryBench</c>): from the real Expert they
/// rebuild the real lower difficulties with onset F1 ≈ 0.90 / 0.79 / 0.70 (guitar Hard / Medium / Easy).
/// Drums have their own rules, also fitted on official charts: the pads keep their colour on every
/// difficulty and Easy keeps the pulse on every beat (Easy onsets 0.59 → 0.85).
/// <see cref="Apply(InstrumentTrack, TempoGrid, IEnumerable{Difficulty}?, bool)"/> lets the model learned
/// from 2 400 official charts (<see cref="LearnedReducer"/>) choose the onsets and chords instead; the
/// rules stay as its fallback and keep deciding tails, HOPOs and the allowed shapes.
/// </summary>
public static class DifficultyReducer
{
    public static readonly Difficulty[] Lower = [Difficulty.Hard, Difficulty.Medium, Difficulty.Easy];

    /// <summary>Notes closer than this (ms) are one chord.</summary>
    private const double ChordMs = 10;

    /// <summary>How far from a grid line (in quarters) a note still counts as on it.</summary>
    private const double GridTolerance = 0.04;

    /// <summary>Shortest sustain kept on each difficulty, in beats (keys hold shorter notes).</summary>
    private static double SustainMinBeats(InstrumentType inst, Difficulty d) => inst == InstrumentType.Keys
        ? d == Difficulty.Expert ? 0.5 : 0.75
        : d switch { Difficulty.Expert => 0.5, Difficulty.Hard => 1.0, _ => 1.75 };

    /// <summary>Under this length (1/3 of a beat, what YARG and Clone Hero use for .mid) a note has no tail.</summary>
    public static double SustainCutoffMs(TempoGrid grid, double atMs) => grid.MsPerQuarterAt(atMs) / 3.0;

    /// <summary>Length given to a note that loses its tail: a 1/16, what Rock Band authoring uses.</summary>
    public static double TapMs(TempoGrid grid, double atMs) => grid.MsPerQuarterAt(atMs) / 4.0;

    /// <summary>Lanes a difficulty uses on guitar / bass (keys keep all five).</summary>
    public static int LaneCount(InstrumentType inst, Difficulty d) =>
        inst is InstrumentType.Keys or InstrumentType.Drums ? 5 : d switch { Difficulty.Medium => 4, Difficulty.Easy => 3, _ => 5 };

    /// <summary>Biggest chord per difficulty.</summary>
    public static int ChordMax(InstrumentType inst, Difficulty d) => d switch
    {
        Difficulty.Expert => inst switch { InstrumentType.Bass => 2, InstrumentType.Keys => 4, _ => 3 },
        Difficulty.Hard => inst == InstrumentType.Keys ? 3 : 2,
        Difficulty.Medium => 2,
        _ => 1,
    };

    /// <summary>Most drum pads hit at once: two hands (the kick is a foot), on every difficulty.</summary>
    public const int DrumPadsMax = 2;

    /// <summary>One onset of the Expert chart: the notes that start together.</summary>
    private sealed class Onset
    {
        public required List<InstrumentNote> Notes { get; init; }
        public double Ms => Notes[0].StartMs;
        public double Beat { get; init; }
        public string Grid { get; init; } = "16th";
        public int Index { get; init; }
    }

    /// <summary>
    /// The notes of one difficulty built from <paramref name="expert"/> (new objects; Expert is not touched).
    /// <paramref name="learned"/>: which onsets stay and their chords come from the model learned on the
    /// official charts (<see cref="LearnedReducer"/>) when it is there; the rules otherwise.
    /// </summary>
    public static List<InstrumentNote> Reduce(InstrumentType inst, IEnumerable<InstrumentNote> expert, Difficulty target,
                                              TempoGrid grid, bool learned = false)
        => ReduceMany(inst, expert, [target], grid, learned, out _)[target];

    /// <summary>Several difficulties at once (the model runs once for all of them).</summary>
    private static Dictionary<Difficulty, List<InstrumentNote>> ReduceMany(InstrumentType inst, IEnumerable<InstrumentNote> expert,
        IReadOnlyCollection<Difficulty> targets, TempoGrid grid, bool learned, out bool usedModel)
    {
        var onsets = Group(expert, grid);
        var model = learned
            ? LearnedReducer.Decide(inst, onsets.Select(ToModelInput).ToList(), grid, targets.Where(d => d != Difficulty.Expert))
            : null;
        usedModel = model is not null;
        var result = new Dictionary<Difficulty, List<InstrumentNote>>();
        foreach (var d in targets.Distinct())
            result[d] = d == Difficulty.Expert
                ? onsets.SelectMany(o => o.Notes.Select(n => n.Clone())).ToList()
                : Build(inst, d, grid, model is not null && model.TryGetValue(d, out var chords)
                    ? onsets.Select((o, i) => (o, chords[i])).Where(p => p.Item2 is not null).Select(p => (p.o, p.Item2!))
                    : RulePlan(inst, onsets, d));
        return result;
    }

    /// <summary>The Expert onsets as the learned model reads them (tests compare them with the training side).</summary>
    internal static List<LearnedReducer.OnsetIn> ModelInputs(IEnumerable<InstrumentNote> expert, TempoGrid grid) =>
        Group(expert, grid).Select(ToModelInput).ToList();

    private static LearnedReducer.OnsetIn ToModelInput(Onset o) => new(
        o.Ms, o.Notes.Max(n => n.EndMs), o.Notes.Select(n => n.Lane).Distinct().OrderBy(l => l).ToArray(),
        o.Notes.Any(n => n.IsHopo), o.Notes.Where(n => n.IsTom && n.Lane is >= 2 and <= 4).Select(n => n.Lane).Distinct().ToArray());

    /// <summary>The rules' choice: thinned onsets and their squeezed chords.</summary>
    private static IEnumerable<(Onset, int[])> RulePlan(InstrumentType inst, List<Onset> onsets, Difficulty target) =>
        Thin(onsets, target, inst).Select(o => (o, inst == InstrumentType.Drums
            ? DrumLanes(o.Notes.Select(n => n.Lane), target, o.Grid)
            : Squeeze(inst, o.Notes.Select(n => n.Lane), target)));

    /// <summary>The notes of a lower difficulty from the onsets it keeps and their chords: tails, HOPOs, drum flags.</summary>
    private static List<InstrumentNote> Build(InstrumentType inst, Difficulty target, TempoGrid grid, IEnumerable<(Onset, int[])> plan)
    {
        var result = new List<InstrumentNote>();
        Onset? prevKept = null;
        int[]? prevLanes = null;
        foreach (var (o, lanes) in plan)
        {
            if (lanes.Length == 0) continue;

            // a forced HOPO survives on Hard when it still follows the note it followed on Expert
            // (thinning can leave it after a rest) and still changes colour
            bool hopo = target == Difficulty.Hard && inst != InstrumentType.Drums && lanes.Length == 1
                        && o.Notes.Any(n => n.IsHopo) && prevKept is not null && prevKept.Index == o.Index - 1
                        && prevLanes is not null && !(prevLanes.Length == 1 && prevLanes[0] == lanes[0]);

            double length = Length(inst, o, target, grid);
            foreach (var lane in lanes)
            {
                // the note this lane comes from (same lane if it survived, else the first one): its flags
                var src = o.Notes.FirstOrDefault(n => n.Lane == lane) ?? o.Notes[0];
                result.Add(new InstrumentNote
                {
                    StartMs = o.Ms,
                    DurationMs = length,
                    Lane = lane,
                    IsHopo = hopo,
                    IsGhost = inst == InstrumentType.Drums && src.IsGhost,
                    IsTom = inst == InstrumentType.Drums && src.IsTom,
                    Velocity = src.Velocity,
                });
            }
            prevKept = o;
            prevLanes = lanes;
        }
        return result;
    }

    /// <summary>
    /// Replaces the given lower difficulties of <paramref name="track"/> with the reduction of its Expert
    /// (with the learned model when it is there and <paramref name="learned"/>).
    /// Returns the notes written per difficulty (nothing happens when Expert is empty).
    /// </summary>
    public static Dictionary<Difficulty, int> Apply(InstrumentTrack track, TempoGrid grid, IEnumerable<Difficulty>? targets = null,
                                                    bool learned = true) => Apply(track, grid, targets, learned, out _);

    /// <inheritdoc cref="Apply(InstrumentTrack, TempoGrid, IEnumerable{Difficulty}?, bool)"/>
    public static Dictionary<Difficulty, int> Apply(InstrumentTrack track, TempoGrid grid, IEnumerable<Difficulty>? targets,
                                                    bool learned, out bool usedModel)
    {
        usedModel = false;
        var done = new Dictionary<Difficulty, int>();
        var expert = track.NotesByDifficulty[Difficulty.Expert].ToList();
        if (expert.Count == 0) return done;
        var wanted = (targets ?? Lower).Where(d => d != Difficulty.Expert).Distinct().ToList();
        if (wanted.Count == 0) return done;
        var reduced = ReduceMany(track.Instrument, expert, wanted, grid, learned, out usedModel);
        foreach (var d in wanted)
        {
            var notes = reduced[d];
            var coll = track.NotesByDifficulty[d];
            coll.Clear();
            foreach (var n in notes) coll.Add(n);
            done[d] = notes.Count;
        }
        return done;
    }

    // ── the rules ─────────────────────────────────────────────────────

    private static List<Onset> Group(IEnumerable<InstrumentNote> notes, TempoGrid grid)
    {
        var onsets = new List<Onset>();
        List<InstrumentNote>? cur = null;
        foreach (var n in notes.OrderBy(n => n.StartMs).ThenBy(n => n.Lane))
        {
            if (cur is not null && n.StartMs - cur[0].StartMs <= ChordMs)
            {
                if (cur.All(c => c.Lane != n.Lane)) cur.Add(n);
                continue;
            }
            cur = [n];
            double beat = grid.MsToQuarters(n.StartMs);
            onsets.Add(new Onset { Notes = cur, Beat = beat, Grid = GridOf(beat), Index = onsets.Count });
        }
        return onsets;
    }

    /// <summary>Where a note sits in its beat: on it, on the 8th, on a triplet or anywhere else.</summary>
    public static string GridOf(double beat)
    {
        double f = beat - Math.Floor(beat);
        if (f <= GridTolerance || f >= 1 - GridTolerance) return "beat";
        if (Math.Abs(f - 0.5) <= GridTolerance) return "8th";
        if (Math.Abs(f - 1.0 / 3) <= GridTolerance || Math.Abs(f - 2.0 / 3) <= GridTolerance) return "trip";
        return "16th";
    }

    /// <summary>
    /// Which Expert onsets survive. Hard keeps beats, 8ths and triplets and drops 16th runs; Medium
    /// keeps beats, anything 1–1¼ beats clear of the last kept note and the last note before a rest;
    /// Easy keeps the strong beats (1 and 3; every beat on drums), notes 2–3 beats clear and
    /// phrase-ending notes.
    /// </summary>
    private static List<Onset> Thin(List<Onset> evs, Difficulty d, InstrumentType inst)
    {
        var kept = new List<Onset>();
        double last = -1e9;
        for (int i = 0; i < evs.Count; i++)
        {
            var e = evs[i];
            double gap = e.Beat - last + 0.01;
            bool beforeRest = i + 1 == evs.Count || evs[i + 1].Beat - e.Beat >= 0.99;
            bool ok = d switch
            {
                Difficulty.Hard => e.Grid is "beat" or "8th" or "trip" || gap >= 0.5,
                Difficulty.Medium => e.Grid is "beat" or "trip" || gap >= (inst == InstrumentType.Bass ? 1.25 : 1.0) || beforeRest,
                _ when inst == InstrumentType.Drums => e.Grid == "beat" || gap >= 2.0 || beforeRest,
                _ => (e.Grid == "beat" && (long)Math.Round(e.Beat) % 2 == 0) || gap >= (inst == InstrumentType.Keys ? 2.0 : 3.0) || beforeRest,
            };
            if (!ok) continue;
            kept.Add(e);
            last = e.Beat;
        }
        return kept;
    }

    /// <summary>
    /// Guitar / bass / keys colours on a lower difficulty: Expert's colours squeezed into the lanes it
    /// has (Medium folds orange onto blue, Easy blue and orange onto yellow; keys keep all five),
    /// chords cut to the difficulty's size (keys keep the top notes, strings the root) and only the
    /// shapes Rock Band allows.
    /// </summary>
    public static int[] Squeeze(InstrumentType inst, IEnumerable<int> expertLanes, Difficulty d)
    {
        int n = LaneCount(inst, d);
        var lanes = expertLanes.Select(l => Math.Clamp(l, 0, 4)).Select(l => n switch
        {
            4 => l == 4 ? 3 : l,
            3 => l >= 3 ? 2 : l,
            _ => l,
        }).Distinct().OrderBy(l => l).ToList();
        int max = ChordMax(inst, d);
        if (lanes.Count > max)
            lanes = inst == InstrumentType.Keys ? lanes.Skip(lanes.Count - max).ToList() : lanes.Take(max).ToList();
        return LegalChord(lanes, d);
    }

    /// <summary>Rock Band chord shapes: no green+orange 3-chords, Hard has no GO, Medium no GB / GO / RO.</summary>
    public static int[] LegalChord(IEnumerable<int> chord, Difficulty d)
    {
        var lanes = chord.Distinct().OrderBy(l => l).ToList();
        if (lanes.Count == 0) return [];
        if (d == Difficulty.Easy || lanes.Count == 1) return [lanes[0]];
        if (lanes.Count >= 3)
        {
            if (d != Difficulty.Expert) lanes = [lanes[0], lanes[^1]];
            else if (lanes.Contains(0) && lanes.Contains(4)) lanes.Remove(4);
        }
        if (lanes.Count == 2)
        {
            var pair = (lanes[0], lanes[1]);
            if (d == Difficulty.Hard && pair == (0, 4)) return [0, 3];
            if (d == Difficulty.Medium && pair is (0, 3) or (0, 4) or (1, 4)) return [lanes[0]];
        }
        return [.. lanes];
    }

    /// <summary>
    /// Drums keep every pad's colour (official charts do on every difficulty); what goes is the third
    /// hand (kick + two pads at most) and, on Easy, a kick off the beat under a pad.
    /// </summary>
    public static int[] DrumLanes(IEnumerable<int> expertLanes, Difficulty d, string grid)
    {
        var lanes = expertLanes.Distinct().OrderBy(l => l).ToList();
        bool kick = lanes.Contains(0);
        var pads = lanes.Where(l => l != 0).Take(DrumPadsMax).ToList();
        if (d == Difficulty.Easy && kick && pads.Count > 0 && grid != "beat") kick = false;
        return [.. (kick ? new[] { 0 } : []), .. pads];
    }

    /// <summary>A lower difficulty keeps the Expert length only for long notes; the rest become taps.</summary>
    private static double Length(InstrumentType inst, Onset o, Difficulty d, TempoGrid grid)
    {
        double dur = o.Notes.Max(n => n.DurationMs);
        if (inst == InstrumentType.Drums) return dur;
        double cutoff = SustainCutoffMs(grid, o.Ms);
        if (dur <= cutoff) return dur;                                   // a tap on Expert stays a tap
        double min = SustainMinBeats(inst, d) * grid.MsPerQuarterAt(o.Ms) - 5;
        return dur >= min ? dur : Math.Min(dur, TapMs(grid, o.Ms));
    }
}
