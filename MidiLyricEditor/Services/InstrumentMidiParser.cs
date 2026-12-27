using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Reads and writes instrument tracks (Clone Hero / YARG convention) on a shared
/// <see cref="MidiFile"/> instance.
///
/// Track names: "PART GUITAR", "PART BASS", "PART DRUMS", "PART KEYS".
///
/// Per-difficulty note layout (base = 60 / 72 / 84 / 96 for Easy / Medium / Hard / Expert):
///   Guitar / Bass / Keys:  base+0..4 lanes, base+5 force HOPO, base+6 force strum
///   Drums (5-lane CH):     base+0..5 lanes (kick + 5 pads)
///
/// Star power (116), solo (103) and drum-fill (120–124) spans are read into
/// <see cref="InstrumentTrack.Phrases"/> and rewritten only when they changed. Everything
/// else outside those ranges (tap 104, text events, …) is untouched on write, so unedited
/// data round-trips exactly.
/// Forced-HOPO markers are read into <see cref="InstrumentNote.IsHopo"/> and regenerated
/// on write; pro-drums tom markers (110–112, yellow / blue / green) likewise into
/// <see cref="InstrumentNote.IsTom"/>. Drum ghost notes are read from velocity 1 and
/// written back the same way.
/// </summary>
public static class InstrumentMidiParser
{
    private static readonly Dictionary<string, InstrumentType> TrackNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["PART GUITAR"] = InstrumentType.Guitar,
            ["PART BASS"]   = InstrumentType.Bass,
            ["PART DRUMS"]  = InstrumentType.Drums,
            ["PART KEYS"]   = InstrumentType.Keys,
        };

    private static string TrackName(InstrumentType t) =>
        TrackNames.First(kv => kv.Value == t).Key;

    private static readonly (int Base, Difficulty Diff)[] DiffBases =
    [
        (60, Difficulty.Easy), (72, Difficulty.Medium), (84, Difficulty.Hard), (96, Difficulty.Expert),
    ];

    private static int MaxLane(InstrumentType t) => t == InstrumentType.Drums ? 5 : 4;
    private static bool HasForcing(InstrumentType t) => t != InstrumentType.Drums;

    private const int ForceHopoOffset  = 5;
    private const int ForceStrumOffset = 6;
    private const int GhostVelocity    = 1;
    private const int NormalVelocity   = 100;
    private const int TomMarkerBase    = 110;   // 110 = yellow (lane 2), 111 = blue (3), 112 = green (4)
    private const int FirstTomLane     = 2;
    private const int LastTomLane      = 4;

    private static bool IsTomMarker(int num) => num >= TomMarkerBase && num <= TomMarkerBase + (LastTomLane - FirstTomLane);

    public const int StarPowerNote = 116, SoloNote = 103, FillFirstNote = 120, FillLastNote = 124;
    private static bool IsPhraseMarker(int num, InstrumentType inst) =>
        num is StarPowerNote or SoloNote || (inst == InstrumentType.Drums && num >= FillFirstNote && num <= FillLastNote);

    /// <summary>A fingerprint of the phrases (kind + ticks) to know whether the markers must be rewritten.</summary>
    public static string PhraseKey(IEnumerable<InstrumentPhrase> phrases, TempoMap map) =>
        string.Join(";", phrases.OrderBy(p => p.StartMs).ThenBy(p => p.Kind)
            .Select(p => $"{(int)p.Kind}:{MidiTime.TicksFor(map, p.StartMs, p.SourceStartMs, p.SourceStartTick)}-{MidiTime.TicksFor(map, p.EndMs, p.SourceEndMs, p.SourceEndTick)}"));

    // ── Read ──────────────────────────────────────────────────────────

    /// <summary>Fills each track's NotesByDifficulty from <paramref name="midiFile"/>.</summary>
    public static void PopulateTracks(MidiFile midiFile, IEnumerable<InstrumentTrack> tracks)
    {
        var tempoMap  = midiFile.GetTempoMap();
        var trackList = tracks.ToList();

        foreach (var t in trackList)
        {
            foreach (var coll in t.NotesByDifficulty.Values)
                coll.Clear();
            t.Phrases.Clear();
            t.SourcePhraseKey = "";
        }

        foreach (var chunk in midiFile.GetTrackChunks())
        {
            var instrTrack = FindTrack(chunk, trackList);
            if (instrTrack is null) continue;

            var inst    = instrTrack.Instrument;
            int maxLane = MaxLane(inst);
            var notes   = chunk.GetNotes().OrderBy(n => n.Time).ToList();

            // Force-HOPO regions per difficulty
            var hopoRegions = new Dictionary<Difficulty, List<(long s, long e)>>();
            var strumRegions = new Dictionary<Difficulty, List<(long s, long e)>>();
            if (HasForcing(inst))
                foreach (var (b, d) in DiffBases)
                {
                    hopoRegions[d] = notes.Where(n => n.NoteNumber == b + ForceHopoOffset)
                                          .Select(n => (n.Time, n.EndTime)).ToList();
                    strumRegions[d] = notes.Where(n => n.NoteNumber == b + ForceStrumOffset)
                                           .Select(n => (n.Time, n.EndTime)).ToList();
                }

            // Pro-drums tom markers (global across difficulties), per lane
            var tomRegions = new Dictionary<int, List<(long s, long e)>>();
            if (inst == InstrumentType.Drums)
                for (int lane = FirstTomLane; lane <= LastTomLane; lane++)
                    tomRegions[lane] = notes.Where(n => n.NoteNumber == TomMarkerBase + lane - FirstTomLane)
                                            .Select(n => (n.Time, n.EndTime)).ToList();

            // Star power / solo / drum fills (fills come as five simultaneous notes 120–124: one span)
            foreach (var note in notes)
            {
                int num = note.NoteNumber;
                PhraseKind? kind = num == StarPowerNote ? PhraseKind.StarPower : num == SoloNote ? PhraseKind.Solo
                    : inst == InstrumentType.Drums && num == FillFirstNote ? PhraseKind.DrumFill : null;
                if (kind is null) continue;
                double s = ToMs(TimeConverter.ConvertTo<MetricTimeSpan>(note.Time, tempoMap));
                double e = ToMs(TimeConverter.ConvertTo<MetricTimeSpan>(note.EndTime, tempoMap));
                instrTrack.Phrases.Add(new InstrumentPhrase
                {
                    Kind = kind.Value, StartMs = s, EndMs = e,
                    SourceStartTick = note.Time, SourceEndTick = note.EndTime, SourceStartMs = s, SourceEndMs = e,
                });
            }
            instrTrack.SourcePhraseKey = PhraseKey(instrTrack.Phrases, tempoMap);

            foreach (var note in notes)
            {
                int num = note.NoteNumber;
                Difficulty? diff = null; int lane = -1;
                foreach (var (b, d) in DiffBases)
                {
                    int off = num - b;
                    if (off >= 0 && off <= maxLane) { diff = d; lane = off; break; }
                }
                if (diff is null) continue;

                double startMs = ToMs(TimeConverter.ConvertTo<MetricTimeSpan>(note.Time,    tempoMap));
                double endMs   = ToMs(TimeConverter.ConvertTo<MetricTimeSpan>(note.EndTime, tempoMap));

                bool hopo = hopoRegions.TryGetValue(diff.Value, out var regs)
                            && regs.Any(r => note.Time >= r.s && note.Time < r.e);
                bool strum = !hopo && strumRegions.TryGetValue(diff.Value, out var strums)
                             && strums.Any(r => note.Time >= r.s && note.Time < r.e);
                bool tom = tomRegions.TryGetValue(lane, out var toms)
                           && toms.Any(r => note.Time >= r.s && (note.Time < r.e || note.Time == r.s));

                instrTrack.NotesByDifficulty[diff.Value].Add(new InstrumentNote
                {
                    StartMs    = startMs,
                    DurationMs = Math.Max(0, endMs - startMs),
                    Lane       = lane,
                    IsHopo     = hopo,
                    SourceHopo = hopo,
                    IsStrum    = strum,
                    SourceStrum = strum,
                    IsTom      = tom,
                    SourceTom  = tom,
                    IsGhost    = inst == InstrumentType.Drums && note.Velocity <= GhostVelocity,
                    Velocity   = note.Velocity,
                    SourceStartTick = note.Time,
                    SourceEndTick   = note.EndTime,
                    SourceStartMs   = startMs,
                    SourceEndMs     = endMs,
                });
            }
        }
    }

    /// <summary>Convenience overload that reads the file from disk.</summary>
    public static bool PopulateTracks(string midiFilePath, IEnumerable<InstrumentTrack> tracks)
    {
        try
        {
            var midi = MidiFile.Read(midiFilePath, MidiLyricService.ReadingSettings);
            PopulateTracks(midi, tracks);
            return true;
        }
        catch { return false; }
    }

    // ── Write ─────────────────────────────────────────────────────────

    /// <summary>
    /// Writes every track's notes back into <paramref name="midiFile"/>, replacing only
    /// the lane notes (and force-HOPO markers) of each difficulty. Creates missing
    /// PART tracks when they have notes. Does not write to disk.
    /// </summary>
    public static void ApplyTracks(MidiFile midiFile, IEnumerable<InstrumentTrack> tracks)
    {
        var tempoMap = midiFile.GetTempoMap();
        var chunks   = midiFile.GetTrackChunks().ToList();

        foreach (var track in tracks)
        {
            bool hasNotes = track.NotesByDifficulty.Values.Any(c => c.Count > 0) || track.Phrases.Count > 0;
            var chunk = chunks.FirstOrDefault(c => FindTrack(c, [track]) is not null);

            if (chunk is null)
            {
                if (!hasNotes) continue;
                chunk = new TrackChunk(new SequenceTrackNameEvent(TrackName(track.Instrument)));
                midiFile.Chunks.Add(chunk);
            }

            RebuildChunk(chunk, track, tempoMap);
        }
    }

    private static void RebuildChunk(TrackChunk chunk, InstrumentTrack track, TempoMap tempoMap)
    {
        var inst    = track.Instrument;
        int maxLane = MaxLane(inst);
        bool forcing = HasForcing(inst);

        // Force-HOPO markers are only regenerated for difficulties where the user
        // actually changed a HOPO flag; otherwise the original markers are kept as-is.
        var regenHopo = DiffBases.ToDictionary(x => x.Diff,
            x => forcing && track.NotesByDifficulty[x.Diff].Any(n => n.IsHopo != n.SourceHopo));
        var regenStrum = DiffBases.ToDictionary(x => x.Diff,
            x => forcing && track.NotesByDifficulty[x.Diff].Any(n => n.IsStrum != n.SourceStrum));
        // Tom markers apply to every difficulty at once: rewrite them all if any drum note changed.
        bool regenTom = inst == InstrumentType.Drums &&
                        track.NotesByDifficulty.Values.Any(c => c.Any(n => n.IsTom != n.SourceTom || (n.IsTom && n.SourceStartTick < 0)));

        bool regenPhrases = PhraseKey(track.Phrases, tempoMap) != track.SourcePhraseKey;

        bool IsManaged(int num)
        {
            if (regenTom && IsTomMarker(num)) return true;
            if (regenPhrases && IsPhraseMarker(num, inst)) return true;
            foreach (var (b, d) in DiffBases)
            {
                int off = num - b;
                if (off >= 0 && off <= maxLane) return true;
                if (forcing && off == ForceHopoOffset && regenHopo[d]) return true;
                if (forcing && off == ForceStrumOffset && regenStrum[d]) return true;
            }
            return false;
        }

        var kept = new List<(long tick, MidiEvent evt, int prio)>();
        var openKept = new Dictionary<(int, int), Stack<long>>();
        long abs = 0;
        foreach (var evt in chunk.Events)
        {
            abs += evt.DeltaTime;
            if (evt is NoteEvent ne && IsManaged(ne.NoteNumber)) continue;
            if (evt is EndOfTrackEvent) continue;
            int prio = evt is SequenceTrackNameEvent ? -1 : Prio(evt);
            if (evt is NoteOnEvent on && (int)on.Velocity > 0)
            {
                var key = ((int)on.Channel, (int)on.NoteNumber);
                if (!openKept.TryGetValue(key, out var st)) openKept[key] = st = new Stack<long>();
                st.Push(abs);
            }
            else if (evt is NoteEvent off && openKept.TryGetValue(((int)off.Channel, (int)off.NoteNumber), out var st2) && st2.Count > 0
                     && st2.Pop() == abs)
                prio = 3;       // zero-length note (a marker): its off goes after its on, not before
            kept.Add((evt is SequenceTrackNameEvent ? 0 : abs, evt, prio));
        }

        long Ticks(double ms) => MidiTime.MsToTicks(tempoMap, ms);

        foreach (var (b, d) in DiffBases)
        {
            var notes = track.NotesByDifficulty[d].OrderBy(n => n.StartMs).ToList();
            foreach (var n in notes)
            {
                int lane = Math.Clamp(n.Lane, 0, maxLane);
                long s = MidiTime.TicksFor(tempoMap, n.StartMs, n.SourceStartMs, n.SourceStartTick);
                long e = MidiTime.TicksFor(tempoMap, n.EndMs, n.SourceEndMs, n.SourceEndTick);
                if (e < s || (e == s && n.SourceEndTick < 0)) e = s + 1;   // zero-length only when the file had it
                var pitch = (SevenBitNumber)(b + lane);
                int velInt = n.Velocity;
                if (inst == InstrumentType.Drums)
                    velInt = n.IsGhost ? GhostVelocity : (velInt <= GhostVelocity ? NormalVelocity : velInt);
                var vel = (SevenBitNumber)velInt;
                kept.Add((s, new NoteOnEvent(pitch, vel), 2));
                kept.Add((e, new NoteOffEvent(pitch, (SevenBitNumber)0), e == s ? 3 : 1));

            }

            foreach (var (regen, offset, marked) in new (bool, int, Func<InstrumentNote, bool>)[]
                     { (regenHopo[d], ForceHopoOffset, n => n.IsHopo), (regenStrum[d], ForceStrumOffset, n => n.IsStrum) })
            {
                if (!regen) continue;
                // One marker per distinct start tick (chords share a marker); span to note end.
                var hp = (SevenBitNumber)(b + offset);
                foreach (var g in notes.Where(marked).GroupBy(n => Ticks(n.StartMs)))
                {
                    long s = g.Key;
                    long e = Math.Max(s + 1, g.Max(n => Ticks(n.EndMs)));
                    kept.Add((s, new NoteOnEvent(hp, (SevenBitNumber)NormalVelocity), 2));
                    kept.Add((e, new NoteOffEvent(hp, (SevenBitNumber)0), 1));
                }
            }
        }

        if (regenTom)
        {
            // One marker per (lane, start tick) over every difficulty, spanning to the note end.
            var byLane = track.NotesByDifficulty.Values.SelectMany(c => c)
                .Where(n => n.IsTom && n.Lane >= FirstTomLane && n.Lane <= LastTomLane)
                .GroupBy(n => (n.Lane, Tick: Ticks(n.StartMs)));
            foreach (var g in byLane)
            {
                long s = g.Key.Tick;
                long e = Math.Max(s + 1, g.Max(n => Ticks(n.EndMs)));
                var mp = (SevenBitNumber)(TomMarkerBase + g.Key.Lane - FirstTomLane);
                kept.Add((s, new NoteOnEvent(mp, (SevenBitNumber)NormalVelocity), 2));
                kept.Add((e, new NoteOffEvent(mp, (SevenBitNumber)0), 1));
            }
        }

        if (regenPhrases)
        {
            foreach (var p in track.Phrases.OrderBy(p => p.StartMs))
            {
                long s = MidiTime.TicksFor(tempoMap, p.StartMs, p.SourceStartMs, p.SourceStartTick);
                long e = Math.Max(s + 1, MidiTime.TicksFor(tempoMap, p.EndMs, p.SourceEndMs, p.SourceEndTick));
                var nums = p.Kind switch
                {
                    PhraseKind.StarPower => new[] { StarPowerNote },
                    PhraseKind.Solo => new[] { SoloNote },
                    _ => inst == InstrumentType.Drums ? Enumerable.Range(FillFirstNote, FillLastNote - FillFirstNote + 1).ToArray() : [],
                };
                foreach (var num in nums)
                {
                    kept.Add((s, new NoteOnEvent((SevenBitNumber)num, (SevenBitNumber)NormalVelocity), 2));
                    kept.Add((e, new NoteOffEvent((SevenBitNumber)num, (SevenBitNumber)0), 1));
                }
            }
        }

        var sorted = kept
            .Select((x, i) => (x.tick, x.evt, x.prio, i))
            .OrderBy(x => x.tick)
            .ThenBy(x => x.prio)
            .ThenBy(x => x.i);

        chunk.Events.Clear();
        long prev = 0;
        foreach (var (tick, evt, _, _) in sorted)
        {
            evt.DeltaTime = tick - prev;
            chunk.Events.Add(evt);
            prev = tick;
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static InstrumentTrack? FindTrack(TrackChunk chunk, IEnumerable<InstrumentTrack> tracks)
    {
        var rawName = chunk.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text ?? "";
        if (!TrackNames.TryGetValue(rawName.Trim(), out var type)) return null;
        return tracks.FirstOrDefault(t => t.Instrument == type);
    }

    private static double ToMs(MetricTimeSpan t) => t.TotalMicroseconds / 1000.0;


    /// <summary>Sort priority at equal ticks: text/meta → note-off → note-on (zero-length note-off = 3).</summary>
    private static int Prio(MidiEvent e) => e switch { NoteOnEvent => 2, NoteOffEvent => 1, _ => 0 };
}
