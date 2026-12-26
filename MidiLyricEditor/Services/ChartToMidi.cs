using System.IO;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

namespace MidiLyricEditor.Services;

/// <summary>
/// Converts a Clone Hero <c>notes.chart</c> into a Rock Band / YARG style <c>notes.mid</c>:
/// tempo map and time signatures, EVENTS (sections, karaoke lyrics with phrases), and
/// PART GUITAR / BASS / RHYTHM / KEYS / DRUMS with star power, solos, forced HOPO / strum,
/// taps, open notes (ENHANCED_OPENS), pro-drum tom markers, 2x kick, fills, rolls and
/// dynamics. Ticks are kept 1:1 (the MIDI PPQ is the chart resolution).
/// </summary>
public static class ChartToMidi
{
    public sealed class Report
    {
        public List<string> Tracks { get; } = [];
        public List<string> Skipped { get; } = [];
        public int LyricCount { get; set; }
        public int SectionCount { get; set; }
        public double OffsetSeconds { get; set; }
    }

    private static readonly Dictionary<string, string> TrackNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Single"] = "PART GUITAR",
        ["DoubleGuitar"] = "PART GUITAR COOP",
        ["DoubleBass"] = "PART BASS",
        ["DoubleRhythm"] = "PART RHYTHM",
        ["Keyboard"] = "PART KEYS",
        ["Drums"] = "PART DRUMS",
    };

    private static readonly Dictionary<string, int> DiffBase = new()
    {
        ["Easy"] = 60, ["Medium"] = 72, ["Hard"] = 84, ["Expert"] = 96,
    };

    private const int SoloNote = 103, TapNote = 104, TomYellow = 110, TomBlue = 111, TomGreen = 112;
    private const int StarPowerNote = 116, FillFirst = 120, RollSingle = 126, RollDouble = 127;
    private const int ExpertKick2x = 95;

    /// <summary>Converts <paramref name="chartPath"/> and writes <paramref name="midiPath"/>.</summary>
    public static Report Convert(string chartPath, string midiPath)
    {
        var chart = ChartFile.Load(chartPath);
        var report = new Report { OffsetSeconds = chart.OffsetSeconds };
        var file = Build(chart, report);
        file.Write(midiPath, overwriteFile: true, format: MidiFileFormat.MultiTrack, settings: MidiLyricService.WritingSettings);
        return report;
    }

    public static MidiFile Build(ChartFile chart, Report? report = null)
    {
        report ??= new Report();
        int res = chart.Resolution;
        var file = new MidiFile { TimeDivision = new TicksPerQuarterNoteTimeDivision((short)Math.Clamp(res, 24, 32767)) };

        // ── track 0: name, tempo map, time signatures ────────────────
        var meta = new EventList();
        meta.Add(0, new SequenceTrackNameEvent(string.IsNullOrWhiteSpace(chart.Name) ? "notes" : chart.Name));
        if (chart.TimeSignatures.Count == 0 || chart.TimeSignatures[0].Tick > 0)
            meta.Add(0, new TimeSignatureEvent(4, 4));
        foreach (var ts in chart.TimeSignatures)
            meta.Add(ts.Tick, new TimeSignatureEvent((byte)Math.Clamp(ts.Numerator, 1, 255), (byte)Math.Clamp(1 << ts.DenominatorPow2, 1, 128)));
        if (chart.Tempos.Count == 0 || chart.Tempos[0].Tick > 0)
            meta.Add(0, new SetTempoEvent(500_000));
        foreach (var t in chart.Tempos)
            meta.Add(t.Tick, new SetTempoEvent((long)Math.Round(60_000_000_000.0 / Math.Max(1, t.BpmTimes1000))));
        file.Chunks.Add(meta.ToChunk());

        // ── EVENTS: sections + global (karaoke) lyrics ───────────────
        var events = new EventList();
        events.Add(0, new SequenceTrackNameEvent("EVENTS"));
        foreach (var e in chart.Events)
        {
            string text;
            if (e.Text.StartsWith("section ", StringComparison.Ordinal)) { text = "[section " + e.Text[8..] + "]"; report.SectionCount++; }
            else if (e.Text.StartsWith("lyric ", StringComparison.Ordinal) || e.Text == "lyric") { text = "[lyric " + (e.Text.Length > 6 ? e.Text[6..] : "") + "]"; report.LyricCount++; }
            else if (e.Text is "phrase_start" or "phrase_end" or "end") text = "[" + e.Text + "]";
            else if (e.Text.StartsWith("prc_", StringComparison.Ordinal)) text = "[" + e.Text + "]";
            else continue;
            events.Add(e.Tick, new TextEvent(text));
        }
        file.Chunks.Add(events.ToChunk());

        // ── instruments ──────────────────────────────────────────────
        foreach (var group in chart.Tracks.GroupBy(t => t.Instrument, StringComparer.OrdinalIgnoreCase))
        {
            if (!TrackNames.TryGetValue(group.Key, out var name))
            {
                report.Skipped.Add(group.Key);
                continue;
            }
            var chunk = group.Key.Equals("Drums", StringComparison.OrdinalIgnoreCase)
                ? BuildDrums(name, group.ToList(), res)
                : BuildFiveFret(name, group.ToList(), res);
            if (chunk is null) continue;
            file.Chunks.Add(chunk);
            report.Tracks.Add(name);
        }
        return file;
    }

    // ── 5-fret (guitar / bass / rhythm / keys) ───────────────────────

    private static TrackChunk? BuildFiveFret(string name, List<ChartFile.Track> diffs, int res)
    {
        var ev = new EventList();
        ev.Add(0, new SequenceTrackNameEvent(name));
        long markerLen = Math.Max(1, res / 8);
        long hopoThreshold = 65L * res / 192;   // Clone Hero's natural-HOPO distance
        bool anyOpen = false, anyNotes = false;
        var taps = new Dictionary<long, long>();     // tick → marker length
        var spans = new List<(int Note, long Tick, long Len)>();

        foreach (var d in diffs)
        {
            if (!DiffBase.TryGetValue(d.Difficulty, out int b)) continue;
            var groups = d.Notes.GroupBy(n => n.Tick).OrderBy(g => g.Key).ToList();
            ChartFile.ChartNote[]? prevFrets = null;
            long prevTick = -1;
            for (int gi = 0; gi < groups.Count; gi++)
            {
                var g = groups[gi];
                long tick = g.Key;
                var frets = g.Where(n => n.Fret is >= 0 and <= 4 or 7).ToArray();
                bool forced = g.Any(n => n.Fret == 5);
                bool tap = g.Any(n => n.Fret == 6);
                if (frets.Length == 0) { continue; }
                anyNotes = true;
                long nextTick = gi + 1 < groups.Count ? groups[gi + 1].Key : tick + res;
                long mlen = Math.Max(1, Math.Min(markerLen, nextTick - tick - 1));

                // notes
                foreach (var n in frets)
                {
                    int note = n.Fret == 7 ? b - 1 : b + n.Fret;
                    if (n.Fret == 7) anyOpen = true;
                    ev.AddNote(tick, Math.Max(1, n.Length == 0 ? Math.Min(markerLen, Math.Max(1, nextTick - tick)) : n.Length), note, 100);
                }

                // HOPO state the way Clone Hero computes it, then an explicit marker (101 / 102) so
                // the MIDI plays the same regardless of the game's own natural-HOPO threshold.
                bool isChord = frets.Length > 1;
                bool natural = false;
                if (!isChord && prevFrets is not null)
                {
                    bool prevChord = prevFrets.Length > 1;
                    if (prevChord || prevFrets[0].Fret != frets[0].Fret)
                        natural = tick - prevTick <= hopoThreshold;
                }
                bool isOpen = frets.Any(n => n.Fret == 7);
                bool isTap = tap && !isOpen;
                bool hopo = natural ^ forced;
                if (isTap)
                {
                    if (!taps.ContainsKey(tick)) taps[tick] = mlen;
                }
                else if (hopo)
                    ev.AddNote(tick, mlen, b + 5, 100);
                else if (natural)
                    ev.AddNote(tick, mlen, b + 6, 100);

                prevFrets = frets;
                prevTick = tick;
            }

            foreach (var s in d.Specials)
                if (s.Type == 2) spans.Add((StarPowerNote, s.Tick, Math.Max(1, s.Length)));

            AddSolos(d, spans, res);
        }
        if (!anyNotes) return null;

        if (anyOpen) ev.Add(0, new TextEvent("[ENHANCED_OPENS]"));
        foreach (var (tick, len) in taps) ev.AddNote(tick, len, TapNote, 100);
        foreach (var (note, tick, len) in Merge(spans)) ev.AddNote(tick, len, note, 100);
        return ev.ToChunk();
    }

    // ── drums ────────────────────────────────────────────────────────

    private static TrackChunk? BuildDrums(string name, List<ChartFile.Track> diffs, int res)
    {
        var ev = new EventList();
        ev.Add(0, new SequenceTrackNameEvent(name));
        long markerLen = Math.Max(1, res / 8);
        bool anyNotes = false, dynamics = false;
        var toms = new Dictionary<(int Lane, long Tick), long>();
        var spans = new List<(int Note, long Tick, long Len)>();

        foreach (var d in diffs)
        {
            if (!DiffBase.TryGetValue(d.Difficulty, out int b)) continue;
            var groups = d.Notes.GroupBy(n => n.Tick).OrderBy(g => g.Key).ToList();
            for (int gi = 0; gi < groups.Count; gi++)
            {
                var g = groups[gi];
                long tick = g.Key;
                long nextTick = gi + 1 < groups.Count ? groups[gi + 1].Key : tick + res;
                long mlen = Math.Max(1, Math.Min(markerLen, nextTick - tick - 1));
                var cymbal = new HashSet<int>(g.Where(n => n.Fret is 66 or 67 or 68).Select(n => n.Fret - 64));   // 2, 3, 4
                var accent = new HashSet<int>(g.Where(n => n.Fret is >= 34 and <= 38).Select(n => n.Fret - 33));
                var ghost = new HashSet<int>(g.Where(n => n.Fret is >= 40 and <= 44).Select(n => n.Fret - 39));
                foreach (var n in g)
                {
                    if (n.Fret is >= 0 and <= 5)
                    {
                        anyNotes = true;
                        int vel = accent.Contains(n.Fret) ? 127 : ghost.Contains(n.Fret) ? 1 : 100;
                        if (vel != 100) dynamics = true;
                        long len = n.Length == 0 ? Math.Min(markerLen, Math.Max(1, nextTick - tick)) : n.Length;
                        ev.AddNote(tick, Math.Max(1, len), b + n.Fret, vel);
                        // .chart pads are toms unless flagged as cymbals; MIDI pads are cymbals unless marked as toms
                        if (n.Fret is 2 or 3 or 4 && !cymbal.Contains(n.Fret))
                            toms.TryAdd((n.Fret, tick), mlen);
                    }
                    else if (n.Fret == 32 && b == 96)
                    {
                        anyNotes = true;
                        ev.AddNote(tick, Math.Max(1, Math.Min(markerLen, Math.Max(1, nextTick - tick))), ExpertKick2x, 100);
                    }
                }
            }
            foreach (var s in d.Specials)
            {
                long len = Math.Max(1, s.Length);
                switch (s.Type)
                {
                    case 2: spans.Add((StarPowerNote, s.Tick, len)); break;
                    case 64: for (int k = 0; k < 5; k++) spans.Add((FillFirst + k, s.Tick, len)); break;
                    case 65: spans.Add((RollSingle, s.Tick, len)); break;
                    case 66: spans.Add((RollDouble, s.Tick, len)); break;
                }
            }
            AddSolos(d, spans, res);
        }
        if (!anyNotes) return null;

        if (dynamics) ev.Add(0, new TextEvent("[ENABLE_CHART_DYNAMICS]"));
        foreach (var ((lane, tick), len) in toms) ev.AddNote(tick, len, TomYellow + (lane - 2), 100);
        foreach (var (note, tick, len) in Merge(spans)) ev.AddNote(tick, len, note, 100);
        return ev.ToChunk();
    }

    private static void AddSolos(ChartFile.Track d, List<(int Note, long Tick, long Len)> spans, int res)
    {
        long? start = null;
        foreach (var e in d.Events.OrderBy(e => e.Tick))
        {
            if (e.Name == "solo") start = e.Tick;
            else if (e.Name == "soloend" && start is not null) { spans.Add((SoloNote, start.Value, Math.Max(1, e.Tick - start.Value))); start = null; }
        }
        if (start is not null) spans.Add((SoloNote, start.Value, res));
    }

    /// <summary>Same marker from several difficulties → one note (overlapping spans are merged).</summary>
    private static IEnumerable<(int Note, long Tick, long Len)> Merge(List<(int Note, long Tick, long Len)> spans)
    {
        foreach (var g in spans.GroupBy(s => s.Note))
        {
            long? curStart = null, curEnd = null;
            foreach (var s in g.OrderBy(s => s.Tick))
            {
                if (curStart is null) { curStart = s.Tick; curEnd = s.Tick + s.Len; continue; }
                if (s.Tick <= curEnd) { curEnd = Math.Max(curEnd.Value, s.Tick + s.Len); continue; }
                yield return (g.Key, curStart.Value, curEnd!.Value - curStart.Value);
                curStart = s.Tick; curEnd = s.Tick + s.Len;
            }
            if (curStart is not null) yield return (g.Key, curStart.Value, curEnd!.Value - curStart.Value);
        }
    }

    // ── absolute-time event list → track chunk ───────────────────────

    private sealed class EventList
    {
        private readonly List<(long Tick, int Order, MidiEvent Event)> _events = [];

        public void Add(long tick, MidiEvent e) => _events.Add((Math.Max(0, tick), e is NoteOffEvent ? 0 : e is NoteOnEvent ? 2 : 1, e));

        public void AddNote(long tick, long length, int note, int velocity)
        {
            if (note is < 0 or > 127) return;
            var n = (SevenBitNumber)note;
            Add(tick, new NoteOnEvent(n, (SevenBitNumber)Math.Clamp(velocity, 1, 127)));
            Add(tick + Math.Max(1, length), new NoteOffEvent(n, (SevenBitNumber)0));
        }

        public TrackChunk ToChunk()
        {
            var chunk = new TrackChunk();
            long last = 0;
            foreach (var (tick, _, e) in _events.OrderBy(x => x.Tick).ThenBy(x => x.Order))
            {
                e.DeltaTime = tick - last;
                last = tick;
                chunk.Events.Add(e);
            }
            return chunk;
        }
    }

    /// <summary>The notes.mid next to a notes.chart, converting when needed. Returns null if there is nothing to convert.</summary>
    public static string? EnsureMidiFor(string chartPath, out Report? report, bool overwrite = false)
    {
        report = null;
        var folder = Path.GetDirectoryName(chartPath) ?? ".";
        var midi = Path.Combine(folder, "notes.mid");
        if (File.Exists(midi) && !overwrite) return midi;
        report = Convert(chartPath, midi);
        return midi;
    }
}
