using System.IO;
using System.Text;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using NAudio.Wave;

namespace MidiLyricEditor.Services;

/// <summary>One note-bearing track of an external MIDI file, as shown in the import dialog.</summary>
public sealed record ImportTrackInfo(int Index, string Name, int NoteCount, int LyricCount,
                                     double FirstNoteMs, double LastNoteMs, int MinPitch, int MaxPitch)
{
    public string Display =>
        $"{Index + 1}. {Name} — {NoteCount} notas" +
        (LyricCount > 0 ? $", {LyricCount} con letra" : "") +
        $" · {LyricEntryPitch(MinPitch)}–{LyricEntryPitch(MaxPitch)}" +
        $" · {MidiLyricService.FormatMs(FirstNoteMs)} → {MidiLyricService.FormatMs(LastNoteMs)}";

    private static string LyricEntryPitch(int p) => ViewModels.LyricEntryViewModel.PitchName(p);
    public override string ToString() => Display;
}

/// <summary>
/// Reads an external MIDI file (a melody exported from a DAW, a MIDI made by a pitch
/// detector, another chart…) and turns one of its tracks into <see cref="VocalNote"/>s
/// for a voice of the current song.
///
/// Two ways to place the notes in time:
///   • absolute: the external file's own tempo map gives each note a time in ms
///     (right when the MIDI was recorded against the song's audio);
///   • song grid: ticks are re-read with the song's tempo map (right when the MIDI was
///     made on the same tempo map as notes.mid, e.g. exported from a chart editor).
/// An offset in ms is added on top; <see cref="VocalSync"/> can estimate it from the
/// vocal stem.
/// </summary>
public sealed class VocalMidiImporter
{
    private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

    private readonly MidiFile _file;
    private readonly TempoMap _ownMap;
    private readonly List<TrackChunk> _tracks = [];

    public VocalMidiImporter(string path)
    {
        Path = path;
        _file = MidiFile.Read(path, new ReadingSettings
        {
            TextEncoding = Latin1,
            InvalidChunkSizePolicy = InvalidChunkSizePolicy.Ignore,
            NotEnoughBytesPolicy = NotEnoughBytesPolicy.Ignore,
            NoHeaderChunkPolicy = NoHeaderChunkPolicy.Ignore,
            InvalidChannelEventParameterValuePolicy = InvalidChannelEventParameterValuePolicy.SnapToLimits,
            InvalidMetaEventParameterValuePolicy = InvalidMetaEventParameterValuePolicy.SnapToLimits,
            UnknownChunkIdPolicy = UnknownChunkIdPolicy.ReadAsUnknownChunk,
        });
        _ownMap = _file.GetTempoMap();

        foreach (var chunk in _file.GetTrackChunks())
        {
            string name = chunk.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text?.Trim() ?? "";
            var notes = chunk.GetNotes().Where(n => IsMelodyNote(n, name)).ToList();
            if (notes.Count == 0) continue;
            int lyrics = CountLyrics(chunk, notes);
            if (name.Length == 0) name = $"Pista {_tracks.Count + 1}";
            Tracks.Add(new ImportTrackInfo(_tracks.Count, name, notes.Count, lyrics,
                MidiTime.TicksToMs(_ownMap, notes.Min(n => n.Time)),
                MidiTime.TicksToMs(_ownMap, notes.Max(n => n.EndTime)),
                notes.Min(n => (int)n.NoteNumber), notes.Max(n => (int)n.NoteNumber)));
            _tracks.Add(chunk);
        }
    }

    public string Path { get; }
    public List<ImportTrackInfo> Tracks { get; } = [];

    /// <summary>True when the file carries its own tempo changes (not just the 120 BPM default).</summary>
    public bool HasOwnTempo => _file.GetTrackChunks().SelectMany(t => t.Events).OfType<SetTempoEvent>().Any();
    public double InitialBpm => _ownMap.GetTempoAtTime((MidiTimeSpan)0).BeatsPerMinute;
    public short TicksPerQuarter => (_file.TimeDivision as TicksPerQuarterNoteTimeDivision)?.TicksPerQuarterNote ?? 480;

    /// <summary>Index of the track that looks most like a vocal line (PART VOCALS name, else the most notes in the sung range).</summary>
    public int SuggestTrack()
    {
        if (Tracks.Count == 0) return -1;
        var named = Tracks.FirstOrDefault(t => t.Name.Contains("VOCAL", StringComparison.OrdinalIgnoreCase)
                                            || t.Name.Contains("HARM", StringComparison.OrdinalIgnoreCase)
                                            || t.Name.Contains("VOZ", StringComparison.OrdinalIgnoreCase));
        if (named is not null) return named.Index;
        return Tracks.OrderByDescending(t => t.NoteCount).First().Index;
    }

    /// <summary>
    /// Builds the notes of a track for a voice.
    /// <paramref name="songMap"/> = null → absolute timing with the file's own tempo map;
    /// otherwise the ticks are re-read on the song's grid (scaled if the PPQ differs).
    /// </summary>
    public List<VocalNote> GetNotes(int trackIndex, VoiceId voice, TempoMap? songMap, double offsetMs,
                                   bool importLyrics, bool fitToRange)
    {
        var result = new List<VocalNote>();
        if (trackIndex < 0 || trackIndex >= _tracks.Count) return result;
        var chunk = _tracks[trackIndex];

        var lyricTexts = new Dictionary<long, string>();
        long abs = 0;
        foreach (var ev in chunk.Events)
        {
            abs += ev.DeltaTime;
            if (ev is BaseTextEvent te && ev.EventType is MidiEventType.Lyric or MidiEventType.Text && !te.Text.StartsWith('['))
                lyricTexts.TryAdd(abs, te.Text);
        }

        double ppqScale = 1.0;
        if (songMap is not null && songMap.TimeDivision is TicksPerQuarterNoteTimeDivision songDiv)
            ppqScale = (double)songDiv.TicksPerQuarterNote / TicksPerQuarter;

        double Ms(long tick) => songMap is null
            ? MidiTime.TicksToMs(_ownMap, tick)
            : MidiTime.TicksToMs(songMap, (long)Math.Round(tick * ppqScale));

        string trackName = Tracks[trackIndex].Name;
        foreach (var n in chunk.GetNotes().Where(n => IsMelodyNote(n, trackName)).OrderBy(n => n.Time))
        {
            double s = Ms(n.Time) + offsetMs, e = Ms(n.EndTime) + offsetMs;
            if (e <= 0) continue;
            if (s < 0) s = 0;
            if (e - s < 10) e = s + 10;
            int pitch = n.NoteNumber;
            if (fitToRange)
            {
                while (pitch < MidiLyricService.VocalPitchMin) pitch += 12;
                while (pitch > MidiLyricService.VocalPitchMax) pitch -= 12;
            }
            string text = importLyrics && lyricTexts.TryGetValue(n.Time, out var t) ? t : "";
            result.Add(new VocalNote
            {
                StartMs = s, EndMs = e, MidiPitch = pitch, Text = text, Voice = voice, Velocity = n.Velocity,
            });
        }

        // Sung notes never overlap in a voice: trim each note to the start of the next.
        for (int i = 0; i + 1 < result.Count; i++)
            if (result[i].EndMs > result[i + 1].StartMs)
                result[i].EndMs = Math.Max(result[i].StartMs + 10, result[i + 1].StartMs);

        return result;
    }

    /// <summary>
    /// Sung notes only: chart markers are skipped — range/lyric shift (0–1), phrases
    /// (105–106) and, on vocal tracks, the percussion notes (96–97). Nothing below C0 is a melody.
    /// </summary>
    private static bool IsMelodyNote(Melanchall.DryWetMidi.Interaction.Note n, string trackName)
    {
        int p = n.NoteNumber;
        if (p < 12 || p >= MidiLyricService.PhrasePitch) return false;
        bool vocalTrack = trackName.Contains("VOCAL", StringComparison.OrdinalIgnoreCase) || trackName.Contains("HARM", StringComparison.OrdinalIgnoreCase);
        if (vocalTrack && p is 96 or 97) return false;
        return true;
    }

    private static int CountLyrics(TrackChunk chunk, List<Melanchall.DryWetMidi.Interaction.Note> notes)
    {
        var ticks = new HashSet<long>();
        long abs = 0;
        foreach (var ev in chunk.Events)
        {
            abs += ev.DeltaTime;
            if (ev is BaseTextEvent te && ev.EventType is MidiEventType.Lyric or MidiEventType.Text && !te.Text.StartsWith('['))
                ticks.Add(abs);
        }
        return notes.Count(n => ticks.Contains(n.Time));
    }
}

/// <summary>
/// Estimates the offset that lines a set of vocal notes up with the sung audio:
/// slides the notes over the loudness envelope of the vocal stem and keeps the offset
/// where the notes cover the most energy and their starts match energy onsets.
/// It is a heuristic — always listen and fine-tune by ear.
/// </summary>
public static class VocalSync
{
    public const int StepMs = 5;

    /// <summary>Loudness envelope (RMS per <see cref="StepMs"/>, normalised 0–1) of an audio file.</summary>
    public static float[] Envelope(string audioPath)
    {
        using var reader = WaveformService.OpenReader(audioPath);
        var provider = reader.ToSampleProvider();
        int channels = provider.WaveFormat.Channels;
        int rate = provider.WaveFormat.SampleRate;
        // each step is exactly StepMs long: at 44.1 kHz that is 220.5 frames, so the steps take 220
        // or 221 frames in turn (a fixed 220 made the envelope 0.23 % short — 137 ms a minute)
        double framesPerStep = rate * StepMs / 1000.0;

        var env = new List<float>();
        var buffer = new float[((int)Math.Ceiling(framesPerStep) + 1) * channels];
        int read;
        for (long step = 0; ; step++)
        {
            int want = (int)(Math.Round((step + 1) * framesPerStep) - Math.Round(step * framesPerStep));
            read = ReadFull(provider, buffer, Math.Max(1, want) * channels);
            if (read <= 0) break;
            double sum = 0; int frames = read / channels;
            for (int i = 0; i < read; i += channels)
            {
                float m = 0;
                for (int c = 0; c < channels; c++) m += buffer[i + c];
                m /= channels;
                sum += m * m;
            }
            env.Add(frames > 0 ? (float)Math.Sqrt(sum / frames) : 0f);
        }

        var arr = env.ToArray();
        if (arr.Length == 0) return arr;
        // normalise to the 95th percentile so a few peaks don't squash everything
        var sorted = (float[])arr.Clone(); Array.Sort(sorted);
        float norm = sorted[(int)(sorted.Length * 0.95)];
        if (norm <= 1e-6f) norm = sorted[^1];
        if (norm <= 1e-6f) return arr;
        for (int i = 0; i < arr.Length; i++) arr[i] = Math.Min(1f, arr[i] / norm);
        // light smoothing (±1 step)
        var sm = new float[arr.Length];
        for (int i = 0; i < arr.Length; i++)
        {
            float a = arr[i], b = i > 0 ? arr[i - 1] : a, c = i + 1 < arr.Length ? arr[i + 1] : a;
            sm[i] = (a * 2 + b + c) / 4f;
        }
        return sm;
    }

    private static int ReadFull(NAudio.Wave.ISampleProvider p, float[] buffer) => ReadFull(p, buffer, buffer.Length);

    private static int ReadFull(NAudio.Wave.ISampleProvider p, float[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = p.Read(buffer, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>
    /// Offset (ms, to add to the notes) that best aligns them with the envelope, searched in
    /// ±<paramref name="searchMs"/>. Also returns a 0–1 confidence.
    ///
    /// The score looks at phrase boundaries (groups of notes separated by a gap): at a
    /// phrase start the audio should go from quiet to loud, at a phrase end from loud to
    /// quiet. Plain "energy inside the notes" is biased late (vowels and reverb outlast the
    /// notes), so it only gets a small weight.
    /// </summary>
    public static (double OffsetMs, double Confidence) EstimateOffset(float[] env, IReadOnlyList<VocalNote> notes, double searchMs = 6000)
    {
        if (env.Length == 0 || notes.Count == 0) return (0, 0);

        // prefix sums for O(1) window means
        var cum = new double[env.Length + 1];
        for (int i = 0; i < env.Length; i++) cum[i + 1] = cum[i] + env[i];
        double Mean(int a, int b)   // [a, b) clipped
        {
            a = Math.Max(0, a); b = Math.Min(env.Length, b);
            return b <= a ? 0 : (cum[b] - cum[a]) / (b - a);
        }

        // phrase boundaries from gaps between notes
        const double GapMs = 350;
        var sorted = notes.OrderBy(n => n.StartMs).ToList();
        var starts = new List<int>(); var ends = new List<int>();
        double phraseStart = sorted[0].StartMs, phraseEnd = sorted[0].EndMs;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].StartMs - phraseEnd > GapMs)
            {
                starts.Add((int)Math.Round(phraseStart / StepMs)); ends.Add((int)Math.Round(phraseEnd / StepMs));
                phraseStart = sorted[i].StartMs;
            }
            phraseEnd = Math.Max(phraseEnd, sorted[i].EndMs);
        }
        starts.Add((int)Math.Round(phraseStart / StepMs)); ends.Add((int)Math.Round(phraseEnd / StepMs));
        var spans = sorted.Select(n => ((int)Math.Round(n.StartMs / StepMs), (int)Math.Round(n.EndMs / StepMs))).ToList();

        int win = 200 / StepMs;          // 200 ms each side of a boundary
        float mean = env.Average();

        double Score(int off)
        {
            double step = 0;
            foreach (int s in starts) step += Mean(s + off, s + off + win) - Mean(s + off - win, s + off);
            foreach (int e in ends)   step += 0.5 * (Mean(e + off - win, e + off) - Mean(e + off, e + off + win));
            double act = 0;
            foreach (var (a, b) in spans) act += (Mean(a + off, b + off) - mean) * (b - a);
            return step + 0.02 * act / Math.Max(1, spans.Count);
        }

        int maxShift = (int)(searchMs / StepMs);
        double best = double.NegativeInfinity, bestOff = 0, sum = 0, sumSq = 0; int count = 0;
        for (int off = -maxShift; off <= maxShift; off += 2)
        {
            double sc = Score(off);
            sum += sc; sumSq += sc * sc; count++;
            if (sc > best) { best = sc; bestOff = off; }
        }
        int centre = (int)bestOff;
        for (int off = centre - 3; off <= centre + 3; off++)
        {
            double sc = Score(off);
            if (sc > best) { best = sc; bestOff = off; }
        }

        double m = count > 0 ? sum / count : 0;
        double sd = count > 1 ? Math.Sqrt(Math.Max(0, sumSq / count - m * m)) : 0;
        double conf = sd > 0 ? Math.Clamp((best - m) / (sd * 4.0), 0, 1) : 0;
        return (bestOff * StepMs, conf);
    }
}
