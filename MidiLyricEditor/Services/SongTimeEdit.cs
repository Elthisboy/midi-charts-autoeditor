using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace MidiLyricEditor.Services;

/// <summary>What to cut off the song, in the times of the chart as it is now.</summary>
public sealed class SongTimeEditOptions
{
    /// <summary>
    /// Time removed from the front of the song. Negative = that much time is *inserted* before it
    /// (what a replacement audio with a longer intro needs).
    /// </summary>
    public double CutStartMs { get; init; }

    /// <summary>Everything after this point goes away (null = the end is left alone).</summary>
    public double? CutEndMs { get; init; }

    /// <summary>
    /// Move the cut to the nearest bar line. The grid then stays exactly as it was (no lead-in
    /// bar), which is what a chart wants; the audio is cut at the very same millisecond.
    /// </summary>
    public bool SnapToBar { get; init; } = true;
}

public sealed class SongTimeEditReport
{
    /// <summary>What was really cut from the front (after snapping to the bar).</summary>
    public double CutStartMs { get; set; }
    public double? CutEndMs { get; set; }
    /// <summary>Length of the lead-in bar inserted at the start (0 when the cut landed on a bar line).</summary>
    public double LeadInMs { get; set; }
    public int DroppedNotes { get; set; }
    public int KeptNotes { get; set; }
    public int DroppedMarkers { get; set; }
    /// <summary>Time of the last event once the edit is applied.</summary>
    public double NewLengthMs { get; set; }

    public string Text
    {
        get
        {
            var parts = new List<string>();
            if (CutStartMs > 0.5) parts.Add(L.F($"{CutStartMs / 1000.0:0.##} s menos al inicio"));
            if (CutStartMs < -0.5) parts.Add(L.F($"{-CutStartMs / 1000.0:0.##} s más antes de empezar"));
            if (CutEndMs is not null) parts.Add(L.F($"final en {CutEndMs.Value / 1000.0:0.##} s"));
            if (DroppedNotes > 0) parts.Add(L.F($"{DroppedNotes} notas fuera"));
            if (LeadInMs > 0.5) parts.Add(L.F($"compás de entrada de {LeadInMs:0} ms"));
            return parts.Count > 0 ? string.Join(" · ", parts) : L.T("sin cambios");
        }
    }
}

/// <summary>
/// Moves or cuts a whole chart in time: every track, the tempo map and the time signatures at
/// once, so the notes keep landing on the same music after the audio was cut or replaced.
///
/// How it works: the cut point is put on a bar line (or, when it is not, the leftover of that bar
/// becomes a short "lead-in" bar, the way charters align a grid to audio that does not start on
/// the beat). Everything from the bar line on keeps its ticks — shifted by the same amount — so
/// the beats, bars and tempo changes of the song survive untouched; only the start moves.
/// </summary>
public static class SongTimeEdit
{
    /// <summary>MIDI stores a tempo as microseconds per quarter note in 24 bits.</summary>
    private const long MaxMicrosecondsPerQuarter = 0xFFFFFF;

    /// <summary>A cut this close to a bar line is treated as being on it.</summary>
    private const double BarTolerance = 25.0;

    public static SongTimeEditReport Apply(MidiFile file, SongTimeEditOptions o)
    {
        var map = file.GetTempoMap();
        int tpb = (file.TimeDivision as TicksPerQuarterNoteTimeDivision)?.TicksPerQuarterNote ?? 480;
        double totalMs = LengthMs(file);
        var grid = TempoGrid.FromTempoMap(map, totalMs);
        var report = new SongTimeEditReport();

        // ── 1. Where does the new song start? ─────────────────────────
        double cut = o.CutStartMs;
        double lead = 0;
        double quartersPerBar;
        if (cut > 0)
        {
            var bar = grid.BarAt(cut);
            quartersPerBar = bar.QuartersPerBar;
            if (o.SnapToBar)
                cut = cut - bar.StartMs <= bar.NextMs - cut ? bar.StartMs : bar.NextMs;
            else if (cut - bar.StartMs < BarTolerance) cut = bar.StartMs;
            else if (bar.NextMs - cut < BarTolerance) cut = bar.NextMs;
            else lead = bar.NextMs - cut;
        }
        else
        {
            quartersPerBar = grid.BarAt(0).QuartersPerBar;
            lead = -cut;                       // the inserted time is the lead-in itself
        }

        long anchorTick = lead > 0 && cut > 0
            ? (long)Math.Round(grid.MsToQuarters(cut + lead) * tpb)
            : cut > 0 ? (long)Math.Round(grid.MsToQuarters(cut) * tpb) : 0;

        // the lead-in gets whole bars, as many as a legal tempo value needs
        long leadTicks = 0;
        long leadTempo = 0;
        if (lead > 0.5)
        {
            double quarters = quartersPerBar;
            while (lead * 1000.0 / quarters > MaxMicrosecondsPerQuarter) quarters += quartersPerBar;
            leadTicks = Math.Max(1, (long)Math.Round(quarters * tpb));
            leadTempo = Math.Clamp((long)Math.Round(lead * 1000.0 / quarters), 1, MaxMicrosecondsPerQuarter);
        }
        else lead = 0;

        report.CutStartMs = cut;
        report.LeadInMs = lead;

        long? MapTick(long t)
        {
            if (t >= anchorTick) return t - anchorTick + leadTicks;
            if (lead <= 0) return null;
            double ms = MidiTime.TicksToMs(map, t);
            if (ms < cut - 0.5) return null;
            return (long)Math.Round(leadTicks * (ms - cut) / lead);
        }

        // ── 2. Where does it end? ─────────────────────────────────────
        long? maxTick = null;
        if (o.CutEndMs is { } rawEnd && rawEnd > cut)
        {
            double endMs = rawEnd;
            if (o.SnapToBar)
            {
                var bar = grid.BarAt(endMs);
                endMs = endMs - bar.StartMs <= bar.NextMs - endMs ? bar.StartMs : bar.NextMs;
            }
            if (endMs > cut + 100)
            {
                long endTick = MidiTime.MsToTicks(map, endMs);
                maxTick = MapTick(endTick) ?? 0;
                report.CutEndMs = endMs;
            }
        }

        // ── 3. Every track, event by event ────────────────────────────
        var tracks = file.GetTrackChunks().ToList();
        var tempoTrack = tracks.FirstOrDefault(t => t.Events.Any(e => e is SetTempoEvent)) ?? tracks.FirstOrDefault();

        foreach (var track in tracks)
        {
            var kept = new List<(long Tick, MidiEvent Event, int Prio)>();
            var notes = ReadNotes(track, out var others);

            foreach (var n in notes)
            {
                long? on = MapTick(n.On);
                long? off = MapTick(n.Off);
                if (off is null) { report.DroppedNotes++; continue; }         // ends before the cut
                long start = on ?? 0;                                        // started before it: clamp
                long end = off.Value;
                if (maxTick is { } limit)
                {
                    if (start >= limit) { report.DroppedNotes++; continue; }
                    if (end > limit) end = limit;
                }
                if (end < start) end = start;
                report.KeptNotes++;
                kept.Add((start, n.OnEvent, 2));
                kept.Add((end, n.OffEvent, end == start ? 3 : 1));
            }

            // the tempo, the time signature and the last marker in force at the cut have to be
            // stated again at the start of the new timeline, or the song would start with the
            // values of whatever event happens to survive
            MidiEvent? carryTempo = null, carrySignature = null, carryMarker = null;
            MidiEvent? name = null;
            var carrySetup = new List<MidiEvent>();

            foreach (var (tick, evt) in others)
            {
                if (evt is EndOfTrackEvent) continue;
                if (evt is SequenceTrackNameEvent) { name = evt; continue; }

                // the lead-in bar runs at its own single tempo: a tempo or time signature that
                // changed inside the cut bar would stretch it (the chart then moved less than the cut)
                if (lead > 0 && cut > 0 && tick < anchorTick && evt is SetTempoEvent or TimeSignatureEvent)
                {
                    if (evt is SetTempoEvent) carryTempo = evt; else carrySignature = evt;
                    continue;
                }

                long? at = MapTick(tick);
                if (at is null)
                {
                    switch (evt)
                    {
                        case SetTempoEvent: carryTempo = evt; break;
                        case TimeSignatureEvent: carrySignature = evt; break;
                        case BaseTextEvent text when text.Text.StartsWith('['): carryMarker = evt; report.DroppedMarkers++; break;
                        case ProgramChangeEvent or ControlChangeEvent: carrySetup.Add(evt); break;
                        default: report.DroppedMarkers++; break;
                    }
                    continue;
                }
                if (maxTick is { } lim && at.Value > lim) { report.DroppedMarkers++; continue; }
                if (at.Value == leadTicks)
                {
                    // something already states it right where the song restarts
                    if (evt is SetTempoEvent) carryTempo = null;
                    if (evt is TimeSignatureEvent) carrySignature = null;
                }
                kept.Add((at.Value, evt, 0));
            }

            if (name is not null) kept.Add((0, name, -2));
            foreach (var setup in carrySetup) kept.Add((0, setup, -1));
            if (carrySignature is not null) kept.Add((leadTicks, carrySignature, -1));
            if (carryTempo is not null) kept.Add((leadTicks, carryTempo, -1));
            if (carryMarker is not null) kept.Add((leadTicks, carryMarker, 0));

            // the lead-in bar: one tempo that lasts exactly the leftover of the cut bar
            if (leadTicks > 0 && ReferenceEquals(track, tempoTrack))
            {
                kept.Add((0, new SetTempoEvent(leadTempo), -1));
                if (carryTempo is null && !kept.Any(k => k.Tick == leadTicks && k.Event is SetTempoEvent))
                    kept.Add((leadTicks, new SetTempoEvent(TempoAt(map, anchorTick)), -1));
            }

            WriteTrack(track, kept);
        }

        report.NewLengthMs = LengthMs(file);
        return report;
    }

    /// <summary>
    /// Puts the <c>[end]</c> marker of the EVENTS track at <paramref name="endMs"/> (the game reads
    /// it as the end of the song) and adds <c>[music_start]</c> back when the cut took it away.
    /// </summary>
    public static void SetEndMarker(MidiFile file, double endMs)
    {
        var tracks = file.GetTrackChunks().ToList();
        var events = tracks.FirstOrDefault(t => t.Events.OfType<SequenceTrackNameEvent>().Any(n => n.Text.Equals("EVENTS", StringComparison.OrdinalIgnoreCase)))
                     ?? tracks.FirstOrDefault(t => t.Events.OfType<BaseTextEvent>().Any(e => e.Text.Contains("[end]")));
        if (events is null) return;

        var map = file.GetTempoMap();
        long tick = MidiTime.MsToTicks(map, Math.Max(0, endMs));
        var kept = new List<(long Tick, MidiEvent Event, int Prio)>();
        bool hasMusicStart = false;
        long abs = 0;
        foreach (var evt in events.Events)
        {
            abs += evt.DeltaTime;
            if (evt is EndOfTrackEvent) continue;
            if (evt is BaseTextEvent text)
            {
                if (text.Text.Contains("[end]")) continue;                      // rewritten below
                if (text.Text.Contains("[music_start]")) hasMusicStart = true;
            }
            kept.Add((abs, evt, evt is SequenceTrackNameEvent ? -2 : 0));
        }
        if (!hasMusicStart) kept.Add((0, new TextEvent("[music_start]"), -1));
        kept.Add((Math.Max(1, tick), new TextEvent("[end]"), 9));
        WriteTrack(events, kept);
    }

    /// <summary>Time of the last event of the file in ms.</summary>
    public static double LengthMs(MidiFile file)
    {
        long last = 0;
        foreach (var track in file.GetTrackChunks())
        {
            long abs = 0;
            foreach (var evt in track.Events) abs += evt.DeltaTime;
            last = Math.Max(last, abs);
        }
        return last > 0 ? MidiTime.TicksToMs(file.GetTempoMap(), last) : 0;
    }

    private static long TempoAt(TempoMap map, long tick)
        => map.GetTempoAtTime((MidiTimeSpan)Math.Max(0, tick)).MicrosecondsPerQuarterNote;

    private readonly record struct NoteSpan(long On, long Off, MidiEvent OnEvent, MidiEvent OffEvent);

    /// <summary>Splits a track into note pairs and everything else, all with absolute ticks.</summary>
    private static List<NoteSpan> ReadNotes(TrackChunk track, out List<(long Tick, MidiEvent Event)> others)
    {
        var notes = new List<NoteSpan>();
        var rest = new List<(long Tick, MidiEvent Event)>();
        var open = new Dictionary<(int Channel, int Note), Queue<(long Tick, MidiEvent Event)>>();
        long abs = 0;
        foreach (var evt in track.Events)
        {
            abs += evt.DeltaTime;
            switch (evt)
            {
                case NoteOnEvent on when on.Velocity > 0:
                {
                    var key = ((int)on.Channel, (int)on.NoteNumber);
                    if (!open.TryGetValue(key, out var queue)) open[key] = queue = new Queue<(long, MidiEvent)>();
                    queue.Enqueue((abs, evt));
                    break;
                }
                case NoteOnEvent zero:
                {
                    Close(((int)zero.Channel, (int)zero.NoteNumber), abs, evt);
                    break;
                }
                case NoteOffEvent off:
                {
                    Close(((int)off.Channel, (int)off.NoteNumber), abs, evt);
                    break;
                }
                default:
                    rest.Add((abs, evt));
                    break;
            }
        }
        // a note-on the file never closed: give it one tick so it is not lost
        foreach (var ((channel, note), queue) in open)
            while (queue.Count > 0)
            {
                var (tick, on) = queue.Dequeue();
                notes.Add(new NoteSpan(tick, tick + 1, on, new NoteOffEvent((SevenBitNumber)note, (SevenBitNumber)0) { Channel = (FourBitNumber)channel }));
            }
        notes.Sort((a, b) => a.On.CompareTo(b.On));
        others = rest;
        return notes;

        void Close((int Channel, int Note) key, long tick, MidiEvent evt)
        {
            if (open.TryGetValue(key, out var queue) && queue.Count > 0)
            {
                var (start, on) = queue.Dequeue();
                notes.Add(new NoteSpan(start, tick, on, evt));
            }
            else rest.Add((tick, evt));        // an orphan note-off: keep it where it was
        }
    }

    /// <summary>Sorts by tick (text/meta → note-off → note-on at the same tick) and rewrites the delta times.</summary>
    private static void WriteTrack(TrackChunk track, List<(long Tick, MidiEvent Event, int Prio)> kept)
    {
        var sorted = kept
            .Select((x, i) => (x.Tick, x.Event, x.Prio, Index: i))
            .OrderBy(x => x.Tick)
            .ThenBy(x => x.Prio)
            .ThenBy(x => x.Index)
            .ToList();

        track.Events.Clear();
        long prev = 0;
        foreach (var (tick, evt, _, _) in sorted)
        {
            evt.DeltaTime = Math.Max(0, tick - prev);
            track.Events.Add(evt);
            prev = Math.Max(prev, tick);
        }
    }
}
