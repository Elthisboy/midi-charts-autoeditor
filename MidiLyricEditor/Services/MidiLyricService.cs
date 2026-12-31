using System.Text;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Owns the loaded <see cref="MidiFile"/> and handles reading/writing the vocal tracks
/// (PART VOCALS, HARM1, HARM2) in Clone Hero / YARG / Rock Band convention.
///
/// Vocal track layout:
///   36–84   sung notes (one lyric text event at each note-on tick)
///   96/97   percussion
///   105/106 phrase markers (lyrics are only shown inside a phrase)
///   116     overdrive (star power)
///   [text]  bracketed text events are track markers, not lyrics
///
/// The instrument parser/writer operate on the same <see cref="MidiFile"/> instance
/// (see <see cref="File"/>) so a single <see cref="Write"/> persists everything.
/// </summary>
public class MidiLyricService
{
    // Latin-1 (ISO-8859-1): single-byte encoding that covers ñ, á, é, í, ó, ú.
    // Clone Hero and YARG expect this encoding for MIDI text events.
    private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

    /// <summary>
    /// How every notes.mid is read: text as Latin-1 (what the games and charting tools write), so
    /// «canción» keeps its «ó». DryWetMidi's default is ASCII, which turns every accent into «?»
    /// when the file is written back.
    /// </summary>
    public static ReadingSettings ReadingSettings => new()
    {
        TextEncoding = Latin1,
        InvalidChunkSizePolicy = InvalidChunkSizePolicy.Ignore,
        NotEnoughBytesPolicy = NotEnoughBytesPolicy.Ignore,
        NoHeaderChunkPolicy = NoHeaderChunkPolicy.Ignore,
        InvalidChannelEventParameterValuePolicy = InvalidChannelEventParameterValuePolicy.SnapToLimits,
        InvalidMetaEventParameterValuePolicy = InvalidMetaEventParameterValuePolicy.SnapToLimits,
        UnknownChunkIdPolicy = UnknownChunkIdPolicy.ReadAsUnknownChunk,
    };

    /// <summary>How every notes.mid is written (Latin-1 text, see <see cref="ReadingSettings"/>).</summary>
    public static WritingSettings WritingSettings => new() { TextEncoding = Latin1 };

    public const int VocalPitchMin = 36;
    public const int VocalPitchMax = 84;
    public const int PhrasePitch   = 105;
    public const int PhrasePitch2  = 106;
    public const int OverdrivePitch = 116;

    /// <summary>Star power spans to write on every vocal track (null = keep the file's 116 notes as they are).</summary>
    private IReadOnlyList<VocalPhrase>? _overdriveToWrite;

    private MidiFile? _midiFile;
    private TrackChunk? _lyricTrack;
    private string? _filePath;

    /// <summary>
    /// Harmony tracks detected during Load. Null entries = track not found.
    /// Index: 0=HARM1, 1=HARM2, 2=HARM3.
    /// </summary>
    private readonly TrackChunk?[] _harmonyTracks = new TrackChunk?[3];

    /// <summary>True if the MIDI file contains at least one HARM track.</summary>
    public bool HasHarmonyTracks =>
        _harmonyTracks[0] is not null ||
        _harmonyTracks[1] is not null ||
        _harmonyTracks[2] is not null;

    /// <summary>The loaded file, shared with the instrument parser/writer. Null before Load.</summary>
    public MidiFile? File => _midiFile;

    public bool IsLoaded => _midiFile is not null;

    public void Load(string filePath)
    {
        var file = MidiFile.Read(filePath, ReadingSettings);     // unreadable: the open song stays as it was
        _ = file.GetTempoMap();          // junk is read as a file with no time division: that fails here too
        _filePath = filePath;
        _midiFile = file;
        _lyricTrack = DetectLyricTrack();
        DetectHarmonyTracks();
    }

    public string? GetLoadedFilePath() => _filePath;

    /// <summary>Forgets the open chart (back to the start screen); the file on disk is not touched.</summary>
    public void Unload()
    {
        _filePath = null;
        _midiFile = null;
        _lyricTrack = null;
        Array.Clear(_harmonyTracks);
    }

    public TempoMap? GetTempoMap() => _midiFile?.GetTempoMap();

    /// <summary>
    /// Tempo (BPM) at the start of the song, from the tempo map. 120 when unknown.
    /// </summary>
    public double GetInitialBpm()
    {
        var map = GetTempoMap();
        if (map is null) return 120.0;
        var tempo = map.GetTempoAtTime((MidiTimeSpan)0);
        return tempo.BeatsPerMinute;
    }

    /// <summary>Beats per bar at the start of the song. 4 when unknown.</summary>
    public int GetInitialBeatsPerBar()
    {
        var map = GetTempoMap();
        if (map is null) return 4;
        return map.GetTimeSignatureAtTime((MidiTimeSpan)0).Numerator;
    }

    // ── Time conversion ───────────────────────────────────────────────

    public long MsToTicks(double ms)
    {
        if (_midiFile is null) throw new InvalidOperationException(L.T("No MIDI file loaded."));
        return MidiTime.MsToTicks(_midiFile.GetTempoMap(), ms);
    }

    public double TicksToMs(long ticks)
    {
        if (_midiFile is null) throw new InvalidOperationException(L.T("No MIDI file loaded."));
        return TimeConverter.ConvertTo<MetricTimeSpan>(ticks, _midiFile.GetTempoMap()).TotalMicroseconds / 1000.0;
    }

    /// <summary>Converts a metric time string (M:SS.mmm) to absolute MIDI ticks.</summary>
    public long MetricToAbsolute(string formatted)
    {
        var parts = formatted.Split(':', '.');
        if (parts.Length != 3
            || !int.TryParse(parts[0], out var minutes)
            || !int.TryParse(parts[1], out var seconds)
            || !int.TryParse(parts[2], out var millis))
        {
            throw new FormatException(L.F($"Invalid time format: '{formatted}'. Expected M:SS.mmm"));
        }
        return MsToTicks(minutes * 60_000.0 + seconds * 1000.0 + millis);
    }

    public static string FormatMs(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)t.TotalMinutes}:{t.Seconds:D2}.{t.Milliseconds:D3}";
    }

    // ── Reading ───────────────────────────────────────────────────────

    /// <summary>
    /// Loads lyric events from all voices (PART VOCALS + HARM1/2/3), tagged with VoiceId.
    /// Bracketed marker events ("[idle]", "[play]") are excluded.
    /// </summary>
    public List<LyricEntry> GetAllVoiceLyricEvents()
    {
        var all = new List<LyricEntry>();
        if (_midiFile is null) return all;
        var tempoMap = _midiFile.GetTempoMap();

        if (_lyricTrack is not null)
            all.AddRange(ExtractEventsFromTrack(_lyricTrack, tempoMap, VoiceId.Main));
        if (_harmonyTracks[0] is { } h1)
            all.AddRange(ExtractEventsFromTrack(h1, tempoMap, VoiceId.Harmony1));
        if (_harmonyTracks[1] is { } h2)
            all.AddRange(ExtractEventsFromTrack(h2, tempoMap, VoiceId.Harmony2));
        if (_harmonyTracks[2] is { } h3)
            all.AddRange(ExtractEventsFromTrack(h3, tempoMap, VoiceId.Harmony3));

        return all;
    }

    /// <summary>Gets sung notes (36–84) from all voices, each paired with its lyric text.</summary>
    public List<VocalNote> GetAllVoiceVocalNotes()
    {
        var all = new List<VocalNote>();
        if (_midiFile is null) return all;
        var tempoMap = _midiFile.GetTempoMap();

        if (_lyricTrack is not null)
            all.AddRange(ExtractNotesFromTrack(_lyricTrack, tempoMap, VoiceId.Main));
        if (_harmonyTracks[0] is { } h1)
            all.AddRange(ExtractNotesFromTrack(h1, tempoMap, VoiceId.Harmony1));
        if (_harmonyTracks[1] is { } h2)
            all.AddRange(ExtractNotesFromTrack(h2, tempoMap, VoiceId.Harmony2));
        if (_harmonyTracks[2] is { } h3)
            all.AddRange(ExtractNotesFromTrack(h3, tempoMap, VoiceId.Harmony3));

        return all;
    }

    /// <summary>Phrase markers (105/106) of every voice, as model objects with source ticks.</summary>
    public List<VocalPhrase> GetPhrases()
    {
        var result = new List<VocalPhrase>();
        if (_midiFile is null) return result;

        void Collect(TrackChunk? track, VoiceId voice)
        {
            if (track is null) return;
            foreach (var n in track.GetNotes().OrderBy(n => n.Time))
            {
                if ((int)n.NoteNumber is not (PhrasePitch or PhrasePitch2)) continue;
                double s = TicksToMs(n.Time), e = TicksToMs(n.EndTime);
                result.Add(new VocalPhrase
                {
                    Voice = voice, StartMs = s, EndMs = e, Pitch = n.NoteNumber, Velocity = n.Velocity,
                    SourceStartTick = n.Time, SourceEndTick = n.EndTime, SourceStartMs = s, SourceEndMs = e,
                });
            }
        }

        Collect(_lyricTrack, VoiceId.Main);
        Collect(_harmonyTracks[0], VoiceId.Harmony1);
        Collect(_harmonyTracks[1], VoiceId.Harmony2);
        Collect(_harmonyTracks[2], VoiceId.Harmony3);
        return result;
    }

    /// <summary>The star power (overdrive) spans of PART VOCALS, as <see cref="VocalPhrase"/> with pitch 116.</summary>
    public List<VocalPhrase> GetOverdrive()
    {
        var result = new List<VocalPhrase>();
        if (_lyricTrack is null) return result;
        foreach (var n in _lyricTrack.GetNotes().OrderBy(n => n.Time))
        {
            if (n.NoteNumber != OverdrivePitch) continue;
            double s = TicksToMs(n.Time), e = TicksToMs(n.EndTime);
            result.Add(new VocalPhrase
            {
                Voice = VoiceId.Main, StartMs = s, EndMs = e, Pitch = OverdrivePitch, Velocity = n.Velocity,
                SourceStartTick = n.Time, SourceEndTick = n.EndTime, SourceStartMs = s, SourceEndMs = e,
            });
        }
        return result;
    }

    // ── Writing ───────────────────────────────────────────────────────

    /// <summary>
    /// Replaces the sung notes and lyric events of every vocal track with
    /// <paramref name="notes"/>. Everything else on the tracks (phrase markers,
    /// overdrive, percussion, bracketed markers, track name) is preserved.
    /// Tracks that don't exist yet are created when a voice has notes.
    /// If a track has no phrase markers at all, phrases are auto-generated so
    /// the game actually displays the lyrics.
    /// Does not write to disk — call <see cref="Write"/>.
    /// </summary>
    public void ApplyVocals(IReadOnlyList<VocalNote> notes, IReadOnlyList<VocalPhrase>? phrases = null,
                            IReadOnlySet<VoiceId>? deletedVoices = null, IReadOnlyList<VocalPhrase>? overdrive = null)
    {
        if (_midiFile is null) throw new InvalidOperationException(L.T("No MIDI file loaded."));
        _overdriveToWrite = overdrive;

        var byVoice = notes.GroupBy(n => n.Voice).ToDictionary(g => g.Key, g => g.ToList());
        var phrasesByVoice = (phrases ?? GetPhrases()).GroupBy(p => p.Voice).ToDictionary(g => g.Key, g => g.ToList());

        // A harmony the user deleted (no notes, no phrases left) disappears from the file, so the
        // game stops offering that part. PART VOCALS itself is always kept.
        if (deletedVoices is not null)
            foreach (var v in deletedVoices)
            {
                int k = v switch { VoiceId.Harmony1 => 0, VoiceId.Harmony2 => 1, VoiceId.Harmony3 => 2, _ => -1 };
                if (k < 0 || _harmonyTracks[k] is not { } chunk) continue;
                if (byVoice.TryGetValue(v, out var nn) && nn.Count > 0) continue;
                if (phrasesByVoice.TryGetValue(v, out var pp) && pp.Count > 0) continue;
                _midiFile.Chunks.Remove(chunk);
                _harmonyTracks[k] = null;
            }

        ApplyVoice(VoiceId.Main,     byVoice, phrasesByVoice, () => _lyricTrack,       t => _lyricTrack = t,       "PART VOCALS");
        ApplyVoice(VoiceId.Harmony1, byVoice, phrasesByVoice, () => _harmonyTracks[0], t => _harmonyTracks[0] = t, "HARM1");
        ApplyVoice(VoiceId.Harmony2, byVoice, phrasesByVoice, () => _harmonyTracks[1], t => _harmonyTracks[1] = t, "HARM2");
        ApplyVoice(VoiceId.Harmony3, byVoice, phrasesByVoice, () => _harmonyTracks[2], t => _harmonyTracks[2] = t, "HARM3");
    }

    private void ApplyVoice(VoiceId voice, Dictionary<VoiceId, List<VocalNote>> byVoice,
        Dictionary<VoiceId, List<VocalPhrase>> phrasesByVoice,
        Func<TrackChunk?> getTrack, Action<TrackChunk> setTrack, string trackName)
    {
        byVoice.TryGetValue(voice, out var voiceNotes);
        voiceNotes ??= [];
        phrasesByVoice.TryGetValue(voice, out var voicePhrases);
        voicePhrases ??= [];

        var track = getTrack();
        if (track is null)
        {
            if (voiceNotes.Count == 0) return;   // nothing to write and no track — skip
            track = new TrackChunk(new SequenceTrackNameEvent(trackName));
            _midiFile!.Chunks.Add(track);
            setTrack(track);
        }

        RebuildVocalTrack(track, voiceNotes, voicePhrases);
    }

    private void RebuildVocalTrack(TrackChunk track, List<VocalNote> notes, List<VocalPhrase> phrases)
    {
        var eventType = DetectEventType(track);

        // Ticks that had a sung note-on in the original track. Lyric events that are NOT on
        // one of them (e.g. "+" pitch-bend markers) are not part of the note model and are
        // preserved verbatim. A track with no notes at all had its lyrics adopted as notes
        // by the editor, so in that case every lyric is rebuilt from the model instead.
        var origNoteTicks = new Dictionary<long, int>();   // tick → sung note-ons there
        {
            long t = 0;
            foreach (var evt in track.Events)
            {
                t += evt.DeltaTime;
                if (evt is NoteOnEvent on && on.Velocity > 0 && on.NoteNumber >= VocalPitchMin && on.NoteNumber <= VocalPitchMax)
                    origNoteTicks[t] = origNoteTicks.GetValueOrDefault(t) + 1;
            }
        }
        bool preserveOrphans = origNoteTicks.Count > 0;

        // 1. Keep everything that is not a sung note or a lyric text.
        //    One lyric per note at a tick is the notes' text (rebuilt from the model);
        //    any further text at the same tick is a chart quirk we keep untouched.
        var kept = new List<(long tick, MidiEvent evt, int prio)>();
        var lyricSeenAt = new Dictionary<long, int>();
        bool hasPhrases = false;
        long abs = 0;
        foreach (var evt in track.Events)
        {
            abs += evt.DeltaTime;
            switch (evt)
            {
                case NoteOnEvent on when on.NoteNumber >= VocalPitchMin && on.NoteNumber <= VocalPitchMax:
                case NoteOffEvent off when off.NoteNumber >= VocalPitchMin && off.NoteNumber <= VocalPitchMax:
                    continue;
                case NoteOnEvent pon when (int)pon.NoteNumber is PhrasePitch or PhrasePitch2:
                case NoteOffEvent poff when (int)poff.NoteNumber is PhrasePitch or PhrasePitch2:
                    hasPhrases = true;
                    continue;                                                   // phrases → rebuilt from the model
                case NoteOnEvent oon when oon.NoteNumber == OverdrivePitch && _overdriveToWrite is not null:
                case NoteOffEvent ooff when ooff.NoteNumber == OverdrivePitch && _overdriveToWrite is not null:
                    continue;                                                   // star power → rebuilt from the model
                case BaseTextEvent text when evt.EventType is MidiEventType.Lyric or MidiEventType.Text:
                    if (text.Text.StartsWith('[')) break;                       // marker → keep
                    if (preserveOrphans && !origNoteTicks.ContainsKey(abs)) break; // orphan → keep
                    lyricSeenAt[abs] = lyricSeenAt.GetValueOrDefault(abs) + 1;
                    if (lyricSeenAt[abs] > origNoteTicks.GetValueOrDefault(abs)) break;   // more texts than notes → keep
                    continue;                                                   // real lyric → rebuilt below
            }
            kept.Add((abs, evt, Prio(evt)));
        }

        // 2. Add notes + lyrics.
        var ordered = notes.OrderBy(n => n.StartMs).ToList();
        foreach (var n in ordered)
        {
            var map    = _midiFile!.GetTempoMap();
            long start = MidiTime.TicksFor(map, n.StartMs, n.SourceStartMs, n.SourceTick);
            long end   = MidiTime.TicksFor(map, n.EndMs, n.SourceEndMs, n.SourceEndTick);
            // Unedited zero-length notes round-trip as-is; edited/new ones get at least 1 tick.
            if (end < start || (end == start && n.SourceEndTick < 0)) end = start + 1;
            var pitch  = (SevenBitNumber)Math.Clamp(n.MidiPitch, VocalPitchMin, VocalPitchMax);
            var vel    = (SevenBitNumber)Math.Clamp(n.Velocity, 1, 127);

            // Write the lyric when there is text, or when the file had a (possibly empty)
            // lyric event on this note — keeps unedited charts byte-for-byte.
            var text = NormalizeText(n.Text ?? "");
            if (text.Length > 0 || lyricSeenAt.ContainsKey(start))
            {
                MidiEvent lyric = eventType == MidiEventType.Lyric
                    ? new LyricEvent(text) : new TextEvent(text);
                kept.Add((start, lyric, 0));
            }
            kept.Add((start, new NoteOnEvent(pitch, vel), 2));
            // Zero-length notes must keep NoteOn before NoteOff at the same tick.
            kept.Add((end, new NoteOffEvent(pitch, (SevenBitNumber)0), end == start ? 3 : 1));
        }

        // 3. Phrases from the model. A brand-new track (no sung notes before) without any
        //    phrases gets them generated so the game actually shows the lyrics.
        var phraseList = phrases;
        if (phraseList.Count == 0 && !hasPhrases && !preserveOrphans && ordered.Count > 0)
            phraseList = VocalPhrase.Generate(ordered, ordered[0].Voice);
        foreach (var p in phraseList.OrderBy(p => p.StartMs))
        {
            var map = _midiFile!.GetTempoMap();
            long ps = MidiTime.TicksFor(map, p.StartMs, p.SourceStartMs, p.SourceStartTick);
            long pe = MidiTime.TicksFor(map, p.EndMs, p.SourceEndMs, p.SourceEndTick);
            if (pe < ps || (pe == ps && p.SourceEndTick < 0)) pe = ps + 1;
            var pp = (SevenBitNumber)Math.Clamp(p.Pitch, PhrasePitch, PhrasePitch2);
            kept.Add((ps, new NoteOnEvent(pp, (SevenBitNumber)Math.Clamp(p.Velocity, 1, 127)), 2));
            kept.Add((pe, new NoteOffEvent(pp, (SevenBitNumber)0), pe == ps ? 3 : 1));
        }

        // 3b. Star power spans (the same on every vocal track, like the game expects)
        if (_overdriveToWrite is not null)
            foreach (var p in _overdriveToWrite.OrderBy(p => p.StartMs))
            {
                var map = _midiFile!.GetTempoMap();
                long ps = MidiTime.TicksFor(map, p.StartMs, p.SourceStartMs, p.SourceStartTick);
                long pe = Math.Max(ps + 1, MidiTime.TicksFor(map, p.EndMs, p.SourceEndMs, p.SourceEndTick));
                kept.Add((ps, new NoteOnEvent((SevenBitNumber)OverdrivePitch, (SevenBitNumber)Math.Clamp(p.Velocity, 1, 127)), 2));
                kept.Add((pe, new NoteOffEvent((SevenBitNumber)OverdrivePitch, (SevenBitNumber)0), 1));
            }

        // 4. Stable sort by tick; at equal ticks: text/meta → note-off → note-on
        //    so a note-off never lands after the next note-on at the same tick
        //    (except a zero-length note's own note-off, which must follow its note-on).
        var sorted = kept
            .Select((x, i) => (x.tick, x.evt, x.prio, i))
            .OrderBy(x => x.tick)
            .ThenBy(x => x.prio)
            .ThenBy(x => x.i)
            .ToList();

        // Make sure the end-of-track stays last (DryWetMidi writes it automatically,
        // but a stale one inside the list would truncate the track).
        sorted.RemoveAll(x => x.evt is EndOfTrackEvent);

        track.Events.Clear();
        long prev = 0;
        foreach (var (tick, evt, _, _) in sorted)
        {
            evt.DeltaTime = tick - prev;
            track.Events.Add(evt);
            prev = tick;
        }
    }

    /// <summary>Writes the in-memory file to disk. Creates a .bak of the target first.</summary>
    public void Write(string? outputPath = null)
    {
        if (_midiFile is null) throw new InvalidOperationException(L.T("No MIDI file loaded."));
        var savePath = outputPath ?? _filePath!;

        if (System.IO.File.Exists(savePath))
        {
            try { System.IO.File.Copy(savePath, savePath + ".bak", overwrite: true); }
            catch { /* backup is best-effort */ }
        }

        PinTrackNames(_midiFile);
        _midiFile.Write(savePath, overwriteFile: true, settings: WritingSettings);
        _filePath = savePath;
    }

    /// <summary>Writes the file somewhere else (export) without changing which file is "open".</summary>
    public void WriteCopy(string outputPath)
    {
        if (_midiFile is null) throw new InvalidOperationException(L.T("No MIDI file loaded."));
        PinTrackNames(_midiFile);
        _midiFile.Write(outputPath, overwriteFile: true, settings: WritingSettings);
    }

    /// <summary>
    /// Puts each track's name first, at tick 0: YARG and Clone Hero only recognise a part
    /// («PART DRUMS»…) by a name at the very start and skip the whole track otherwise.
    /// Every other event keeps its time.
    /// </summary>
    public static void PinTrackNames(MidiFile file)
    {
        foreach (var chunk in file.GetTrackChunks())
        {
            int i = chunk.Events.ToList().FindIndex(e => e is SequenceTrackNameEvent);
            if (i < 0 || (i == 0 && chunk.Events[0].DeltaTime == 0)) continue;
            var name = chunk.Events[i];
            if (i + 1 < chunk.Events.Count) chunk.Events[i + 1].DeltaTime += name.DeltaTime;
            chunk.Events.RemoveAt(i);
            name.DeltaTime = 0;
            chunk.Events.Insert(0, name);
        }
    }

    // ── Extraction helpers ────────────────────────────────────────────

    private List<LyricEntry> ExtractEventsFromTrack(TrackChunk track, TempoMap tempoMap, VoiceId voice)
    {
        var events = new List<LyricEntry>();
        long absoluteTime = 0;

        foreach (var midiEvent in track.Events)
        {
            absoluteTime += midiEvent.DeltaTime;
            if (midiEvent is not BaseTextEvent textEvent) continue;
            if (midiEvent.EventType is not (MidiEventType.Lyric or MidiEventType.Text)) continue;
            if (textEvent.Text.StartsWith('[')) continue;

            var ms = TimeConverter.ConvertTo<MetricTimeSpan>(absoluteTime, tempoMap).TotalMicroseconds / 1000.0;
            events.Add(new LyricEntry
            {
                AbsoluteTime = absoluteTime,
                Text = textEvent.Text,
                FormattedTime = FormatMs(ms),
                Voice = voice
            });
        }
        return events;
    }

    private static List<VocalNote> ExtractNotesFromTrack(TrackChunk track, TempoMap tempoMap, VoiceId voice)
    {
        var notes = track.GetNotes()
            .Where(n => n.NoteNumber >= VocalPitchMin && n.NoteNumber <= VocalPitchMax)
            .OrderBy(n => n.Time).ToList();
        if (notes.Count == 0) return [];

        // Build tick → lyric texts lookup (several notes on one tick each take the next text)
        var lyricTexts = new Dictionary<long, Queue<string>>();
        long absTime = 0;
        foreach (var midiEvent in track.Events)
        {
            absTime += midiEvent.DeltaTime;
            if (midiEvent is BaseTextEvent textEvent &&
                midiEvent.EventType is MidiEventType.Lyric or MidiEventType.Text &&
                !textEvent.Text.StartsWith('['))
            {
                if (!lyricTexts.TryGetValue(absTime, out var q)) lyricTexts[absTime] = q = new Queue<string>();
                q.Enqueue(textEvent.Text);
            }
        }

        var result = new List<VocalNote>();
        foreach (var note in notes)
        {
            double startMs = TimeConverter.ConvertTo<MetricTimeSpan>(note.Time,    tempoMap).TotalMicroseconds / 1000.0;
            double endMs   = TimeConverter.ConvertTo<MetricTimeSpan>(note.EndTime, tempoMap).TotalMicroseconds / 1000.0;
            string? text = null;
            if (lyricTexts.TryGetValue(note.Time, out var texts) && texts.Count > 0)
                text = texts.Count > 1 ? texts.Dequeue() : texts.Peek();   // the last text stays for any extra note on the tick

            result.Add(new VocalNote
            {
                StartMs = startMs,
                EndMs = endMs,
                MidiPitch = note.NoteNumber,
                Text = text ?? "",
                Voice = voice,
                Velocity = note.Velocity,
                SourceTick = note.Time,
                SourceEndTick = note.EndTime,
                SourceStartMs = startMs,
                SourceEndMs = endMs,
            });
        }
        return result;
    }

    // ── Track detection ───────────────────────────────────────────────

    private void DetectHarmonyTracks()
    {
        if (_midiFile is null) return;
        _harmonyTracks[0] = _harmonyTracks[1] = _harmonyTracks[2] = null;

        foreach (var track in _midiFile.GetTrackChunks())
        {
            var trackName = track.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text?.Trim();
            switch (trackName)
            {
                case "HARM1" or "PART HARM1": _harmonyTracks[0] = track; break;
                case "HARM2" or "PART HARM2": _harmonyTracks[1] = track; break;
                case "HARM3" or "PART HARM3": _harmonyTracks[2] = track; break;
            }
        }
    }

    private TrackChunk? DetectLyricTrack()
    {
        if (_midiFile is null) return null;

        foreach (var track in _midiFile.GetTrackChunks())
        {
            var trackName = track.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text?.Trim();
            if (trackName is "PART VOCALS" or "Vocals")
                return track;
        }

        // Fallback: first track with real (non-bracketed) lyric/text events that is not
        // an instrument, harmony or EVENTS track.
        foreach (var track in _midiFile.GetTrackChunks())
        {
            var trackName = track.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text?.Trim() ?? "";
            if (trackName.StartsWith("HARM") || trackName.StartsWith("PART ") || trackName == "EVENTS") continue;
            bool hasLyrics = track.Events.Any(e =>
                e.EventType is MidiEventType.Lyric or MidiEventType.Text
                && e is BaseTextEvent t && !t.Text.StartsWith('[') && t.Text.Trim().Length > 0);
            if (hasLyrics) return track;
        }
        return null;
    }

    /// <summary>
    /// Normalizes Unicode text to NFC form so composed characters (e.g. ñ as single codepoint)
    /// survive the Latin-1 round-trip.
    /// </summary>
    public static string NormalizeText(string text) => text.Normalize(NormalizationForm.FormC);

    private static MidiEventType DetectEventType(TrackChunk track)
    {
        var first = track.Events.FirstOrDefault(e =>
            e.EventType is MidiEventType.Lyric or MidiEventType.Text
            && e is BaseTextEvent t && !t.Text.StartsWith('['));
        return first?.EventType ?? MidiEventType.Lyric;
    }


    /// <summary>Sort priority at equal ticks: text/meta → note-off → note-on (zero-length note-off = 3).</summary>
    private static int Prio(MidiEvent e) => e switch { NoteOnEvent => 2, NoteOffEvent => 1, _ => 0 };
}
