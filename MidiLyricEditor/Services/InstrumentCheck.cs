using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>One thing the game (or the player) will not like in an instrument chart.</summary>
public sealed class InstrumentIssue
{
    public CheckLevel Level { get; init; }
    /// <summary>Family of the problem (<see cref="InstrumentCheck"/> kinds), so one fix covers all of them.</summary>
    public string Kind { get; init; } = "";
    public string Message { get; init; } = "";
    public double AtMs { get; init; }
    public InstrumentType Instrument { get; init; }
    public Difficulty Difficulty { get; init; } = Difficulty.Expert;
    public bool CanFix { get; init; }

    public string Icon => Level switch { CheckLevel.Error => "⛔", CheckLevel.Warning => "⚠", _ => "ℹ" };
    public string TimeLabel => MidiLyricService.FormatMs(AtMs);
    public string PartLabel => $"{InstrumentMeta.DisplayName(Instrument)} {InstrumentCheck.Letter(Difficulty)}";
    public string FixLabel => CanFix ? L.T("se puede arreglar solo") : "";
}

/// <summary>
/// Reads guitar / bass / drums / keys the way YARG and Clone Hero do and lists what would go wrong:
/// notes the file cannot hold (the same key pressed twice at once), chords no hand can play,
/// difficulties that are empty or no longer follow Expert, star power that cannot be earned…
/// Every rule was run over 150 official charts of the library: the ones that fired on them were
/// style, not mistakes, and were left out (short tails, HOPOs on the same colour, fills over star
/// power, two pads on Easy…). What is left either breaks the game or no official chart does.
/// </summary>
public static class InstrumentCheck
{
    public const string Duplicate = "dup", Overlap = "overlap", Chord = "chord", Shape = "shape", Hands = "hands",
        Dense = "dense", AfterEnd = "afterend", Early = "early", Empty = "empty", NoExpert = "noexpert", Stale = "stale",
        SpEmpty = "spempty", SpOverlap = "spoverlap", SoloEmpty = "soloempty", NoStarPower = "nosp";

    /// <summary>What a fix of each family did, for the summary line.</summary>
    private static readonly Dictionary<string, string> FixNames = new()
    {
        [Duplicate] = L.T("notas repetidas quitadas"),
        [Overlap] = L.T("sostenidos recortados"),
        [Chord] = L.T("acordes reducidos"),
        [Shape] = L.T("acordes cambiados a una forma cómoda"),
        [Hands] = L.T("golpes de más quitados (batería)"),
        [AfterEnd] = L.T("notas después del final quitadas"),
        [Empty] = L.T("dificultades creadas desde Expert"),
        [Stale] = L.T("dificultades rehechas desde Expert"),
        [SpEmpty] = L.T("Star Power vacíos quitados"),
        [SpOverlap] = L.T("Star Power solapados unidos"),
        [SoloEmpty] = L.T("solos vacíos quitados"),
        [NoStarPower] = L.T("pistas con Star Power nuevo"),
    };

    /// <summary>Most issues per rule, track and difficulty, so a broken chart does not print ten thousand lines.</summary>
    private const int PerRuleCap = 25;
    private const double ChordMs = 10;
    /// <summary>The first note this early gives the player no time to see it coming.</summary>
    public const double EarlyMs = 1500;
    /// <summary>
    /// Share of a lower difficulty's notes missing from Expert above which it no longer follows Expert
    /// (1 official chart in 150 goes past it).
    /// </summary>
    public const double StaleShare = 0.25;
    private const int StaleMinNotes = 8;
    private const double SameOnsetMs = 25;
    /// <summary>Expert onsets without any star power phrase from which the track is worth one.</summary>
    private const int StarPowerMinOnsets = 50;

    /// <summary>
    /// Most onsets in one second before it is denser than any official chart of the library
    /// (120 songs: the busiest second of the densest ones; Expert is left generous, fast songs exist).
    /// </summary>
    public static int DenseLimit(InstrumentType inst, Difficulty d) => (inst, d) switch
    {
        (InstrumentType.Drums, Difficulty.Expert) => 22,
        (InstrumentType.Drums, Difficulty.Hard) => 14,
        (InstrumentType.Drums, _) => 12,
        (_, Difficulty.Expert) => inst == InstrumentType.Guitar ? 22 : 18,
        (InstrumentType.Keys, Difficulty.Hard) => 8,
        (InstrumentType.Bass, Difficulty.Hard) => 10,
        (_, Difficulty.Hard) => 12,
        (InstrumentType.Keys, _) => d == Difficulty.Medium ? 7 : 6,
        (_, Difficulty.Medium) => 8,
        _ => 7,
    };

    /// <summary>
    /// Biggest chord before it is a mistake: Expert's usual maximum, one more on the lower difficulties
    /// (official charts do put the odd two-note chord on Easy, never three).
    /// </summary>
    public static int ChordLimit(InstrumentType inst, Difficulty d) =>
        DifficultyReducer.ChordMax(inst, d) + (d == Difficulty.Expert ? 0 : 1);

    public static string Letter(Difficulty d) => d switch
    {
        Difficulty.Easy => "E", Difficulty.Medium => "M", Difficulty.Hard => "H", _ => "X",
    };

    private static string Name(Difficulty d) => d.ToString();

    private static readonly Difficulty[] TopDown = [Difficulty.Expert, Difficulty.Hard, Difficulty.Medium, Difficulty.Easy];

    // ── Run ───────────────────────────────────────────────────────────

    public static List<InstrumentIssue> Run(IEnumerable<InstrumentTrack> tracks, TempoGrid grid, double songEndMs = 0)
    {
        var issues = new List<InstrumentIssue>();
        foreach (var track in tracks)
        {
            if (track.NotesByDifficulty.Values.All(c => c.Count == 0)) continue;
            var expert = Sorted(track, Difficulty.Expert);

            foreach (var d in TopDown)
            {
                var notes = Sorted(track, d);
                if (notes.Count == 0)
                {
                    if (d != Difficulty.Expert && expert.Count > 0)
                        Add(issues, track, d, CheckLevel.Error, Empty, expert[0].StartMs, true,
                            L.F($"{Name(d)} está vacía: quien la elija no tendrá nada que tocar. Se puede hacer desde Expert."));
                    continue;
                }
                CheckDifficulty(issues, track, d, notes, songEndMs);
            }

            if (expert.Count == 0)
            {
                var first = TopDown.Select(d => Sorted(track, d)).First(l => l.Count > 0)[0];
                Add(issues, track, Difficulty.Expert, CheckLevel.Error, NoExpert, first.StartMs, false,
                    L.T("Expert está vacía pero hay notas en otras dificultades: el juego espera Expert. «Generar instrumentos con IA» la hace desde el audio siguiendo las que ya hay, sin tocarlas (sin audio no se puede)."));
            }
            else
            {
                CheckStale(issues, track, expert);
                CheckPhrases(issues, track, expert);
            }

            double firstMs = track.NotesByDifficulty.Values.SelectMany(c => c).Min(n => n.StartMs);
            if (firstMs < EarlyMs)
                Add(issues, track, Difficulty.Expert, CheckLevel.Info, Early, firstMs, false,
                    L.F($"La primera nota llega a los {firstMs / 1000:0.0} s: el jugador apenas la ve venir. Si el audio lo permite, deja un par de segundos de entrada."));
        }
        return issues.OrderBy(i => i.AtMs).ThenBy(i => i.Level).ToList();
    }

    private static void CheckDifficulty(List<InstrumentIssue> issues, InstrumentTrack track, Difficulty d,
                                        List<InstrumentNote> notes, double songEndMs)
    {
        var inst = track.Instrument;
        bool drums = inst == InstrumentType.Drums;
        bool strings = inst is InstrumentType.Guitar or InstrumentType.Bass;

        // 1. the same note twice: the game sees one, and the file pairs their ends wrongly
        int n1 = 0;
        foreach (var (a, b) in SameLanePairs(notes))
            if (Math.Abs(b.StartMs - a.StartMs) < 1 && ++n1 <= PerRuleCap)
                Add(issues, track, d, CheckLevel.Error, Duplicate, b.StartMs, true,
                    L.F($"Dos notas iguales en {LaneName(inst, b.Lane)} en el mismo instante: el juego solo ve una."));

        // 2. a sustain still held when the next note of its own colour arrives
        if (!drums)
        {
            int n2 = 0;
            foreach (var (a, b) in SameLanePairs(notes))
                if (b.StartMs - a.StartMs >= 1 && b.StartMs < a.EndMs - 1 && ++n2 <= PerRuleCap)
                    Add(issues, track, d, CheckLevel.Error, Overlap, b.StartMs, true,
                        L.F($"El sostenido de {LaneName(inst, a.Lane)} sigue cuando llega la siguiente nota del mismo color: el juego corta una de las dos."));
        }

        var onsets = Onsets(notes);

        // 3. chords: hands, size, shape
        int n3 = 0, n4 = 0, n5 = 0;
        foreach (var on in onsets)
        {
            var lanes = on.Select(n => n.Lane).Distinct().OrderBy(l => l).ToList();
            if (drums)
            {
                int pads = lanes.Count(l => l != 0);
                if (pads > DifficultyReducer.DrumPadsMax && ++n5 <= PerRuleCap)
                    Add(issues, track, d, CheckLevel.Error, Hands, on[0].StartMs, true,
                        L.F($"{pads} pads a la vez: con dos manos no se puede. Se quedan dos."));
                continue;
            }
            int limit = ChordLimit(inst, d);
            if (lanes.Count > limit)
            {
                if (++n3 <= PerRuleCap)
                    Add(issues, track, d, CheckLevel.Warning, Chord, on[0].StartMs, d != Difficulty.Expert,
                        L.F($"Acorde de {lanes.Count} notas en {Name(d)}: ningún chart oficial pasa de {limit} aquí."));
                continue;
            }
            if (strings && d is Difficulty.Hard or Difficulty.Medium && lanes.Count <= DifficultyReducer.ChordMax(inst, d)
                && !DifficultyReducer.LegalChord(lanes, d).SequenceEqual(lanes) && ++n4 <= PerRuleCap)
                Add(issues, track, d, CheckLevel.Warning, Shape, on[0].StartMs, true,
                    L.X("Acorde {0} en {1}: la mano tiene que abrirse demasiado para esta dificultad; los charts oficiales casi nunca lo usan.", string.Join("+", lanes.Select(l => LaneName(inst, l))), Name(d)));
        }

        // 4. density: the busiest second, against the densest official charts
        int dense = DenseLimit(inst, d);
        int best = 0, at = 0;
        for (int i = 0, j = 0; i < onsets.Count; i++)
        {
            while (j < onsets.Count && onsets[j][0].StartMs < onsets[i][0].StartMs + 1000) j++;
            if (j - i > best) { best = j - i; at = i; }
        }
        if (best > dense)
            Add(issues, track, d, CheckLevel.Warning, Dense, onsets[at][0].StartMs, false,
                L.X("{0} notas en un segundo: más que cualquier chart oficial en {1} (hasta {2}). {3}", best, Name(d), dense, d == Difficulty.Expert ? L.T("Comprueba que no sobra un trémolo o una ráfaga.") : L.T("Si viene de un Expert editado, rehazla desde Expert.")));

        // 5. notes after the audio ends
        if (songEndMs > 0)
        {
            int n6 = 0;
            foreach (var n in notes.Where(n => n.StartMs > songEndMs))
                if (++n6 <= PerRuleCap)
                    Add(issues, track, d, CheckLevel.Error, AfterEnd, n.StartMs, true,
                        L.T("Nota después del final del audio: la canción termina antes de llegar a ella."));
        }
    }

    /// <summary>A lower difficulty whose notes are no longer in Expert was made from an older Expert.</summary>
    private static void CheckStale(List<InstrumentIssue> issues, InstrumentTrack track, List<InstrumentNote> expert)
    {
        var expertOnsets = OnsetTimes(expert);
        foreach (var d in DifficultyReducer.Lower)
        {
            var onsets = OnsetTimes(Sorted(track, d));
            if (!IsStale(onsets, expertOnsets, out int missing)) continue;
            Add(issues, track, d, CheckLevel.Warning, Stale, onsets.First(t => !Near(expertOnsets, t, SameOnsetMs)), true,
                L.F($"El {100.0 * missing / onsets.Count:0} % de las notas de {Name(d)} no están en Expert: parece que Expert se editó después. Se puede rehacer desde Expert."));
        }
    }

    private static void CheckPhrases(List<InstrumentIssue> issues, InstrumentTrack track, List<InstrumentNote> expert)
    {
        var starts = expert.Select(n => n.StartMs).ToList();
        bool AnyNote(InstrumentPhrase p) => starts.Any(s => s >= p.StartMs - 1 && s < p.EndMs);

        var sp = track.PhrasesOf(PhraseKind.StarPower).OrderBy(p => p.StartMs).ToList();
        foreach (var p in sp.Where(p => !AnyNote(p)))
            Add(issues, track, Difficulty.Expert, CheckLevel.Error, SpEmpty, p.StartMs, true,
                L.T("Star Power sin ninguna nota dentro: no se puede ganar."));
        for (int i = 1; i < sp.Count; i++)
            if (sp[i].StartMs < sp[i - 1].EndMs - 1)
                Add(issues, track, Difficulty.Expert, CheckLevel.Error, SpOverlap, sp[i].StartMs, true,
                    L.T("Dos frases de Star Power se solapan: el juego las cuenta mal."));

        foreach (var p in track.PhrasesOf(PhraseKind.Solo).Where(p => !AnyNote(p)))
            Add(issues, track, Difficulty.Expert, CheckLevel.Warning, SoloEmpty, p.StartMs, true,
                L.T("Solo sin notas: el juego enseña el porcentaje de un solo que no existe."));

        if (sp.Count == 0 && Onsets(expert).Count >= StarPowerMinOnsets)
            Add(issues, track, Difficulty.Expert, CheckLevel.Info, NoStarPower, expert[0].StartMs, true,
                L.T("Sin Star Power: el jugador nunca podrá activarlo en esta pista."));
    }

    // ── Fix ───────────────────────────────────────────────────────────

    /// <summary>
    /// Fixes every family the app can solve alone (or only <paramref name="kinds"/>) and says what it did.
    /// Expert is cleaned first, so the difficulties rebuilt from it start from the clean version.
    /// </summary>
    public static string Fix(IEnumerable<InstrumentTrack> tracks, TempoGrid grid, double songEndMs = 0,
                             IReadOnlyCollection<string>? kinds = null)
    {
        bool Want(string k) => kinds is null || kinds.Contains(k);
        var done = new Dictionary<string, int>();
        void Count(string k, int n) { if (n > 0) done[k] = done.GetValueOrDefault(k) + n; }

        foreach (var track in tracks)
        {
            if (track.NotesByDifficulty.Values.All(c => c.Count == 0)) continue;
            var inst = track.Instrument;

            foreach (var d in TopDown)
            {
                var coll = track.NotesByDifficulty[d];
                if (Want(Duplicate)) Count(Duplicate, FixDuplicates(coll));
                if (Want(AfterEnd) && songEndMs > 0) Count(AfterEnd, RemoveWhere(coll, n => n.StartMs > songEndMs));
                if (Want(Overlap) && inst != InstrumentType.Drums) Count(Overlap, FixOverlaps(coll, grid));
                if (Want(Chord) || Want(Shape) || Want(Hands))
                {
                    var (chords, shapes, hands) = FixChords(inst, d, coll, Want(Chord), Want(Shape), Want(Hands));
                    Count(Chord, chords); Count(Shape, shapes); Count(Hands, hands);
                }
            }

            var expert = Sorted(track, Difficulty.Expert);
            if (expert.Count == 0) continue;

            if (Want(Empty) || Want(Stale))
            {
                var expertOnsets = OnsetTimes(expert);
                var empty = new List<Difficulty>();
                var stale = new List<Difficulty>();
                foreach (var d in DifficultyReducer.Lower)
                {
                    var onsets = OnsetTimes(Sorted(track, d));
                    if (onsets.Count == 0) { if (Want(Empty)) empty.Add(d); }
                    else if (Want(Stale) && IsStale(onsets, expertOnsets, out _)) stale.Add(d);
                }
                DifficultyReducer.Apply(track, grid, empty.Concat(stale));
                Count(Empty, empty.Count);
                Count(Stale, stale.Count);
            }

            var starts = expert.Select(n => n.StartMs).ToList();
            bool AnyNote(InstrumentPhrase p) => starts.Any(s => s >= p.StartMs - 1 && s < p.EndMs);
            if (Want(SpEmpty)) Count(SpEmpty, RemovePhrases(track, p => p.Kind == PhraseKind.StarPower && !AnyNote(p)));
            if (Want(SpOverlap)) Count(SpOverlap, MergeStarPower(track));
            if (Want(SoloEmpty)) Count(SoloEmpty, RemovePhrases(track, p => p.Kind == PhraseKind.Solo && !AnyNote(p)));
            if (Want(NoStarPower) && !track.PhrasesOf(PhraseKind.StarPower).Any() && Onsets(expert).Count >= StarPowerMinOnsets)
            {
                var notes = expert.Select(n => (n.StartMs, n.EndMs)).ToList();
                double end = Math.Max(grid.TotalMs, expert[^1].EndMs);
                var solos = track.PhrasesOf(PhraseKind.Solo).Select(p => new StarPowerPlanner.Span(p.StartMs, p.EndMs)).ToList();
                var planned = StarPowerPlanner.PlanStarPower(notes, grid, end, solos);
                if (planned.Count > 0)
                {
                    StarPowerPlanner.Apply(track, PhraseKind.StarPower, planned);
                    if (inst == InstrumentType.Drums && !track.PhrasesOf(PhraseKind.DrumFill).Any())
                        StarPowerPlanner.Apply(track, PhraseKind.DrumFill, StarPowerPlanner.PlanDrumFills(notes, grid, end, planned));
                    Count(NoStarPower, 1);
                }
            }
        }

        return done.Count == 0 ? L.T("No había nada que se pudiera arreglar solo.")
            : L.X("Arreglado: {0}. Ctrl+Z lo deshace.", string.Join(" · ", done.Select(kv => $"{kv.Value} {FixNames[kv.Key]}")));
    }

    private static int FixDuplicates(IList<InstrumentNote> coll)
    {
        var drop = new HashSet<InstrumentNote>();
        foreach (var (a, b) in SameLanePairs(coll.OrderBy(n => n.StartMs).ToList()))
            if (Math.Abs(b.StartMs - a.StartMs) < 1 && !drop.Contains(a))
            {
                if (b.DurationMs > a.DurationMs) a.DurationMs = b.DurationMs;   // keep the longer tail
                drop.Add(b);
            }
        return RemoveWhere(coll, drop.Contains);
    }

    /// <summary>The tail ends a 1/16 before the next note of its colour (a tap if that leaves no tail).</summary>
    private static int FixOverlaps(IList<InstrumentNote> coll, TempoGrid grid)
    {
        int count = 0;
        foreach (var (a, b) in SameLanePairs(coll.OrderBy(n => n.StartMs).ToList()))
        {
            if (b.StartMs - a.StartMs < 1 || b.StartMs >= a.EndMs - 1) continue;
            double room = b.StartMs - a.StartMs;
            double tap = DifficultyReducer.TapMs(grid, a.StartMs);
            double tail = room - tap;
            a.DurationMs = tail > DifficultyReducer.SustainCutoffMs(grid, a.StartMs) ? tail : Math.Min(tap, room / 2);
            count++;
        }
        return count;
    }

    private static (int chords, int shapes, int hands) FixChords(InstrumentType inst, Difficulty d, IList<InstrumentNote> coll,
                                                                bool chords, bool shapes, bool hands)
    {
        int c = 0, s = 0, h = 0;
        var drop = new HashSet<InstrumentNote>();
        bool strings = inst is InstrumentType.Guitar or InstrumentType.Bass;
        foreach (var on in Onsets(coll.OrderBy(n => n.StartMs).ThenBy(n => n.Lane).ToList()))
        {
            var lanes = on.Select(n => n.Lane).Distinct().OrderBy(l => l).ToList();
            int[] target;
            if (inst == InstrumentType.Drums)
            {
                if (!hands || lanes.Count(l => l != 0) <= DifficultyReducer.DrumPadsMax) continue;
                target = [.. lanes.Where(l => l == 0), .. lanes.Where(l => l != 0).Take(DifficultyReducer.DrumPadsMax)];
                h++;
            }
            else if (lanes.Count > ChordLimit(inst, d))
            {
                if (!chords || d == Difficulty.Expert) continue;      // a big chord on Expert is reported, not changed
                int max = DifficultyReducer.ChordMax(inst, d);
                var cut = inst == InstrumentType.Keys ? lanes.Skip(lanes.Count - max) : lanes.Take(max);
                target = strings ? DifficultyReducer.LegalChord(cut, d) : [.. cut];
                c++;
            }
            else if (strings && d is Difficulty.Hard or Difficulty.Medium && lanes.Count <= DifficultyReducer.ChordMax(inst, d))
            {
                var legal = DifficultyReducer.LegalChord(lanes, d);
                if (!shapes || legal.SequenceEqual(lanes)) continue;
                target = legal;
                s++;
            }
            else continue;

            // keep the notes already on a target lane; move a leftover one onto a target lane nobody has
            var spare = new Queue<InstrumentNote>(on.Where(n => !target.Contains(n.Lane)));
            var have = new Dictionary<int, InstrumentNote>();
            foreach (var n in on.Where(n => target.Contains(n.Lane))) have.TryAdd(n.Lane, n);
            foreach (var lane in target.Where(l => !have.ContainsKey(l)))
                if (spare.Count > 0) { var n = spare.Dequeue(); n.Lane = lane; have[lane] = n; }
            var keep = have.Values.ToHashSet();
            foreach (var n in on.Where(n => !keep.Contains(n))) drop.Add(n);
        }
        RemoveWhere(coll, drop.Contains);
        return (c, s, h);
    }

    private static int RemovePhrases(InstrumentTrack track, Func<InstrumentPhrase, bool> drop)
    {
        var gone = track.Phrases.Where(drop).ToList();
        foreach (var p in gone) track.Phrases.Remove(p);
        return gone.Count;
    }

    private static int MergeStarPower(InstrumentTrack track)
    {
        int merged = 0;
        InstrumentPhrase? prev = null;
        foreach (var cur in track.PhrasesOf(PhraseKind.StarPower).OrderBy(p => p.StartMs).ToList())
        {
            if (prev is not null && cur.StartMs < prev.EndMs - 1)
            {
                prev.EndMs = Math.Max(prev.EndMs, cur.EndMs);
                track.Phrases.Remove(cur);
                merged++;
                continue;
            }
            prev = cur;
        }
        return merged;
    }

    // ── helpers ───────────────────────────────────────────────────────

    private static bool IsStale(List<double> onsets, List<double> expertOnsets, out int missing)
    {
        missing = onsets.Count(t => !Near(expertOnsets, t, SameOnsetMs));
        return onsets.Count >= StaleMinNotes && missing > StaleShare * onsets.Count;
    }

    private static List<InstrumentNote> Sorted(InstrumentTrack track, Difficulty d) =>
        track.NotesByDifficulty[d].OrderBy(n => n.StartMs).ThenBy(n => n.Lane).ToList();

    /// <summary>Notes that start together (within <see cref="ChordMs"/>), in time order.</summary>
    private static List<List<InstrumentNote>> Onsets(IReadOnlyList<InstrumentNote> sorted)
    {
        var result = new List<List<InstrumentNote>>();
        foreach (var n in sorted)
        {
            if (result.Count > 0 && n.StartMs - result[^1][0].StartMs <= ChordMs) result[^1].Add(n);
            else result.Add([n]);
        }
        return result;
    }

    private static List<double> OnsetTimes(IReadOnlyList<InstrumentNote> sorted) => Onsets(sorted).Select(o => o[0].StartMs).ToList();

    /// <summary>Each note with the next one on its own lane.</summary>
    private static IEnumerable<(InstrumentNote a, InstrumentNote b)> SameLanePairs(IReadOnlyList<InstrumentNote> sorted)
    {
        foreach (var lane in sorted.GroupBy(n => n.Lane))
        {
            var l = lane.ToList();
            for (int i = 1; i < l.Count; i++) yield return (l[i - 1], l[i]);
        }
    }

    private static bool Near(List<double> sortedTimes, double t, double tol)
    {
        int i = sortedTimes.BinarySearch(t);
        if (i >= 0) return true;
        i = ~i;
        return (i < sortedTimes.Count && sortedTimes[i] - t <= tol) || (i > 0 && t - sortedTimes[i - 1] <= tol);
    }

    private static int RemoveWhere(IList<InstrumentNote> coll, Func<InstrumentNote, bool> drop)
    {
        int removed = 0;
        for (int i = coll.Count - 1; i >= 0; i--)
            if (drop(coll[i])) { coll.RemoveAt(i); removed++; }
        return removed;
    }

    private static string LaneName(InstrumentType inst, int lane)
    {
        var names = InstrumentMeta.LaneNames(inst);
        return lane >= 0 && lane < names.Length ? names[lane].ToLowerInvariant() : L.F($"carril {lane + 1}");
    }

    private static void Add(List<InstrumentIssue> issues, InstrumentTrack track, Difficulty d, CheckLevel level, string kind,
                            double atMs, bool canFix, string message) =>
        issues.Add(new InstrumentIssue
        {
            Level = level, Kind = kind, Instrument = track.Instrument, Difficulty = d, AtMs = atMs, CanFix = canFix, Message = message,
        });
}
