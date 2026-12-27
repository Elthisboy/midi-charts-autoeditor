using System.IO;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// How the other chart's time becomes this song's time: target ms = (source ms − offset) / speed.
/// Offset and speed come from comparing the two recordings (<see cref="AudioAlign"/>): offset positive
/// = the other song's audio starts later; speed &gt; 1 = it runs slower.
/// </summary>
public sealed record PartTimeMap(double OffsetMs = 0, double Speed = 1.0)
{
    public bool IsIdentity => Math.Abs(OffsetMs) < 0.01 && Math.Abs(Speed - 1) < 1e-9;
    public double Map(double sourceMs) => (sourceMs - OffsetMs) / Speed;
}

/// <summary>What one part of the other chart holds (for the dialog).</summary>
public sealed record PartSummary(InstrumentType Instrument, string TrackName, int Expert, int Hard, int Medium, int Easy, int Phrases)
{
    public int Total => Expert + Hard + Medium + Easy;
}

public sealed class PartImportReport
{
    public List<string> Imported { get; } = [];
    public int Events { get; set; }
    public int Snapped { get; set; }
    /// <summary>Notes that would fall before the start of this song's audio (dropped).</summary>
    public int Dropped { get; set; }
    public bool TickExact { get; set; }
}

/// <summary>
/// Copies whole instrument tracks (PART GUITAR, PART DRUMS…) from another chart into this one,
/// replacing the ones it has. The track is copied event by event — notes, forced HOPO / strum, taps,
/// open notes, pro-drums toms, star power, solos, fills, rolls, trills, text and sysex events — and
/// every event is moved from the other chart's time to this song's: tick → ms on the other tempo map,
/// through the time map (the offset / speed between the two recordings), ms → tick on this tempo map.
/// When both charts share the same tempo map and the time map is the identity, ticks are copied
/// as they are (bit-exact).
/// </summary>
public static class PartImporter
{
    public static readonly (InstrumentType Inst, string Track)[] Parts =
    [
        (InstrumentType.Guitar, "PART GUITAR"), (InstrumentType.Bass, "PART BASS"),
        (InstrumentType.Drums, "PART DRUMS"), (InstrumentType.Keys, "PART KEYS"),
    ];

    /// <summary>A note this close (ms) to a line of this song's grid is put on it (1/64 or 1/48 of a quarter).</summary>
    public const double SnapMs = 12;

    /// <summary>The other chart as a MIDI file: notes.mid, or a .chart converted in memory.</summary>
    public static MidiFile LoadSource(string path)
    {
        if (ChartFile.IsChartFile(path))
            return ChartToMidi.Build(ChartFile.Load(path));
        return MidiFile.Read(path, MidiLyricService.ReadingSettings);
    }

    /// <summary>The chart file inside a song folder (notes.mid first, then notes.chart), or the path itself.</summary>
    public static string? ChartIn(string pathOrFolder)
    {
        if (File.Exists(pathOrFolder)) return pathOrFolder;
        if (!Directory.Exists(pathOrFolder)) return null;
        foreach (var name in new[] { "notes.mid", "notes.chart" })
        {
            var p = Path.Combine(pathOrFolder, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static TrackChunk? FindChunk(MidiFile file, string trackName) =>
        file.GetTrackChunks().FirstOrDefault(c => c.Events.OfType<SequenceTrackNameEvent>()
            .Any(e => string.Equals(e.Text?.Trim(), trackName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The instrument parts the other chart has, with their note counts.</summary>
    public static List<PartSummary> Summarize(MidiFile source)
    {
        var tracks = Parts.Select(p => new InstrumentTrack(p.Inst)).ToList();
        InstrumentMidiParser.PopulateTracks(source, tracks);
        return Parts.Zip(tracks)
            .Where(x => x.Second.NotesByDifficulty.Values.Any(c => c.Count > 0))
            .Select(x => new PartSummary(x.First.Inst, x.First.Track,
                x.Second.NotesByDifficulty[Difficulty.Expert].Count, x.Second.NotesByDifficulty[Difficulty.Hard].Count,
                x.Second.NotesByDifficulty[Difficulty.Medium].Count, x.Second.NotesByDifficulty[Difficulty.Easy].Count,
                x.Second.Phrases.Count))
            .ToList();
    }

    /// <summary>Same ticks per quarter, same tempo changes, same time signatures.</summary>
    public static bool SameTempoMap(MidiFile a, MidiFile b)
    {
        var ma = a.GetTempoMap();
        var mb = b.GetTempoMap();
        if (ma.TimeDivision is not TicksPerQuarterNoteTimeDivision ta || mb.TimeDivision is not TicksPerQuarterNoteTimeDivision tb
            || ta.TicksPerQuarterNote != tb.TicksPerQuarterNote) return false;
        static List<(long, long)> T(TempoMap m) =>
            [(0, m.GetTempoAtTime((MidiTimeSpan)0).MicrosecondsPerQuarterNote), .. m.GetTempoChanges().Select(c => (c.Time, c.Value.MicrosecondsPerQuarterNote))];
        static List<(long, int, int)> S(TempoMap m) =>
            [(0, m.GetTimeSignatureAtTime((MidiTimeSpan)0).Numerator, m.GetTimeSignatureAtTime((MidiTimeSpan)0).Denominator),
             .. m.GetTimeSignatureChanges().Select(c => (c.Time, c.Value.Numerator, c.Value.Denominator))];
        return T(ma).Distinct().SequenceEqual(T(mb).Distinct()) && S(ma).Distinct().SequenceEqual(S(mb).Distinct());
    }

    /// <summary>
    /// Replaces the given parts of <paramref name="target"/> with the other chart's (a part the other
    /// chart does not have is left alone). Nothing is written to disk.
    /// </summary>
    public static PartImportReport Import(MidiFile target, MidiFile source, IEnumerable<InstrumentType> parts, PartTimeMap map, bool snap = true)
    {
        var report = new PartImportReport();
        var conv = new TickConverter(source, target, map, snap);
        report.TickExact = conv.TickExact;
        long Convert(long srcTick, out bool snapped, out bool dropped) => conv.Convert(srcTick, out snapped, out dropped);

        foreach (var inst in parts.Distinct())
        {
            var name = Parts.First(p => p.Inst == inst).Track;
            var src = FindChunk(source, name);
            if (src is null) continue;

            var timed = new List<(long Tick, MidiEvent Ev, int Prio)>();
            long abs = 0;
            var open = new Dictionary<(int Channel, int Note), Stack<(long Tick, int At)>>();
            var empty = new HashSet<int>();     // zero-length star power / solo / fill markers: no span, no use
            foreach (var ev in src.Events)
            {
                abs += ev.DeltaTime;
                if (ev is EndOfTrackEvent) continue;
                var copy = ev.Clone();
                if (copy is SequenceTrackNameEvent)
                {
                    timed.Add((0, copy, 0));        // the name stays first, at tick 0, or the games skip the part
                    continue;
                }
                long tick = Convert(abs, out bool snapped, out bool dropped);
                if (dropped && ev is NoteOnEvent don && don.Velocity > 0)
                {
                    if ((int)don.NoteNumber is >= 60 and <= 101) report.Dropped++;      // a playable note, not a marker
                    continue;
                }
                if (snapped) report.Snapped++;
                switch (copy)
                {
                    case NoteOnEvent on when on.Velocity > 0:
                        var key = ((int)on.Channel, (int)on.NoteNumber);
                        if (!open.TryGetValue(key, out var st)) open[key] = st = new Stack<(long, int)>();
                        st.Push((tick, timed.Count));
                        timed.Add((tick, copy, 2));
                        break;
                    case NoteOffEvent or NoteOnEvent:
                        var n = (NoteEvent)copy;
                        var k = ((int)n.Channel, (int)n.NoteNumber);
                        if (!open.TryGetValue(k, out var s2) || s2.Count == 0) continue;   // its note-on was dropped
                        var (start, at) = s2.Pop();
                        if (tick <= start && (int)n.NoteNumber is 103 or 116 or (>= 120 and <= 124))
                        {
                            empty.Add(at);
                            continue;
                        }
                        // a note never ends before it starts; zero length only if it had none
                        timed.Add((Math.Max(tick, start), copy, tick <= start ? 3 : 1));
                        break;
                    default:
                        timed.Add((tick, copy, 2));
                        break;
                }
            }

            var chunk = new TrackChunk();
            long prev = 0;
            foreach (var (tick, ev, _) in timed.Select((t, i) => (t.Tick, t.Ev, t.Prio, i)).Where(t => !empty.Contains(t.i)).OrderBy(t => t.Tick).ThenBy(t => t.Prio).ThenBy(t => t.i)
                                              .Select(t => (t.Tick, t.Ev, t.Prio)))
            {
                ev.DeltaTime = tick - prev;
                prev = tick;
                chunk.Events.Add(ev);
            }
            if (!chunk.Events.OfType<SequenceTrackNameEvent>().Any())
                chunk.Events.Insert(0, new SequenceTrackNameEvent(name));

            var old = FindChunk(target, name);
            if (old is not null)
            {
                int at = target.Chunks.IndexOf(old);
                target.Chunks[at] = chunk;
            }
            else target.Chunks.Add(chunk);
            report.Imported.Add(name);
            report.Events += timed.Count;
        }
        return report;
    }

    /// <summary>One tick of the other chart → the tick of this chart where it sounds (see <see cref="Import"/>).</summary>
    private sealed class TickConverter
    {
        private readonly TempoMap _src, _tgt;
        private readonly PartTimeMap _map;
        private readonly bool _snap;
        private readonly int _tpq;
        public bool TickExact { get; }
        public TempoMap Target => _tgt;

        public TickConverter(MidiFile source, MidiFile target, PartTimeMap map, bool snap)
        {
            _src = source.GetTempoMap();
            _tgt = target.GetTempoMap();
            _map = map;
            _snap = snap;
            _tpq = (_tgt.TimeDivision as TicksPerQuarterNoteTimeDivision)?.TicksPerQuarterNote ?? 480;
            TickExact = map.IsIdentity && SameTempoMap(target, source);
        }

        public long Convert(long srcTick, out bool snapped, out bool dropped)
        {
            snapped = dropped = false;
            if (TickExact) return srcTick;
            double ms = _map.Map(TimeConverter.ConvertTo<MetricTimeSpan>(srcTick, _src).TotalMicroseconds / 1000.0);
            if (ms < 0) { dropped = true; return 0; }
            long tick = MidiTime.MsToTicks(_tgt, ms);
            if (!_snap) return tick;
            long best = tick;
            double bestDiff = double.MaxValue;
            foreach (int div in new[] { 16, 12 })                  // 1/64 and 1/48 notes
            {
                double step = _tpq / (double)div;
                long cand = (long)Math.Round(Math.Round(tick / step) * step);
                double diff = Math.Abs(TimeConverter.ConvertTo<MetricTimeSpan>(cand, _tgt).TotalMicroseconds / 1000.0 - ms);
                if (diff < bestDiff) { best = cand; bestDiff = diff; }
            }
            if (bestDiff <= SnapMs && best != tick) { snapped = true; return best; }
            return tick;
        }
    }

    /// <summary>
    /// Some difficulties only: the notes of those difficulties in <paramref name="targetTrack"/> are
    /// replaced by the other chart's (moved to this song's time, with their HOPO, tom, ghost and
    /// accent flags); its other difficulties, star power, solos and fills stay as they are. The
    /// tick each note lands on is kept, so saving writes it exactly there.
    /// </summary>
    public static PartImportReport ImportDifficulties(MidiFile target, MidiFile source, InstrumentTrack targetTrack,
                                                      IEnumerable<Difficulty> difficulties, PartTimeMap map, bool snap = true)
    {
        var report = new PartImportReport();
        var conv = new TickConverter(source, target, map, snap);
        report.TickExact = conv.TickExact;
        var from = new InstrumentTrack(targetTrack.Instrument);
        InstrumentMidiParser.PopulateTracks(source, [from]);
        foreach (var d in difficulties.Distinct())
        {
            var dest = targetTrack.NotesByDifficulty[d];
            dest.Clear();
            foreach (var n in from.NotesByDifficulty[d].OrderBy(n => n.StartMs).ThenBy(n => n.Lane))
            {
                long s = conv.Convert(n.SourceStartTick, out bool snapped, out bool dropped);
                if (dropped) { report.Dropped++; continue; }
                if (snapped) report.Snapped++;
                long e = Math.Max(s, conv.Convert(n.SourceEndTick, out _, out _));
                double sMs = MidiTime.TicksToMs(conv.Target, s), eMs = MidiTime.TicksToMs(conv.Target, e);
                dest.Add(new InstrumentNote
                {
                    StartMs = sMs, DurationMs = Math.Max(0, eMs - sMs), Lane = n.Lane,
                    IsHopo = n.IsHopo, IsTom = n.IsTom, IsGhost = n.IsGhost, Velocity = n.Velocity,
                    SourceHopo = !n.IsHopo,            // differs on purpose: this difficulty's HOPO markers are rewritten
                    IsStrum = n.IsStrum, SourceStrum = !n.IsStrum,
                    SourceTom = !n.IsTom,              // and the tom markers (they are shared by every difficulty)
                    SourceStartTick = s, SourceEndTick = e, SourceStartMs = sMs, SourceEndMs = eMs,
                });
                report.Events++;
            }
            report.Imported.Add($"{targetTrack.Name} {d}");
        }
        return report;
    }

    /// <summary>
    /// The song.ini keys that describe an imported part (its difficulty and, for drums, the kind of kit)
    /// copied from the other song: diff_guitar… and pro_drums / five_lane_drums.
    /// </summary>
    public static List<string> CopyIniKeys(SongIni from, SongIni to, IEnumerable<InstrumentType> parts)
    {
        var copied = new List<string>();
        foreach (var inst in parts)
        {
            var keys = inst switch
            {
                InstrumentType.Guitar => new[] { "diff_guitar" },
                InstrumentType.Bass => ["diff_bass"],
                InstrumentType.Keys => ["diff_keys"],
                InstrumentType.Drums => ["diff_drums", "diff_drums_real", "pro_drums", "five_lane_drums"],
                _ => [],
            };
            foreach (var k in keys)
                if (from.Get(k) is { } v && v.Trim().Length > 0)
                {
                    to.Set(k, v.Trim());
                    copied.Add(k);
                }
        }
        return copied;
    }
}
