using System.IO;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

namespace MidiLyricEditor.Services;

/// <summary>
/// A song folder started from nothing but an audio file: an empty <c>notes.mid</c> (tempo map,
/// EVENTS with <c>[end]</c>, empty PART VOCALS) and a <c>song.ini</c> next to it, so the editor
/// and the game both recognise the folder and the chart can be built from scratch.
/// </summary>
public static class SongProject
{
    /// <summary>Audio the editor plays or converts (.opus is converted to .ogg on load).</summary>
    public static readonly string[] AudioExtensions = [".ogg", ".mp3", ".wav", ".opus"];

    /// <summary>Stem names Clone Hero / YARG look for; anything else must be renamed to play in the game.</summary>
    private static readonly HashSet<string> GameAudioNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "song", "guitar", "rhythm", "bass", "keys", "vocals", "vocals_1", "vocals_2", "drums", "drums_1", "drums_2", "drums_3", "drums_4", "crowd", "preview",
    };

    public static bool IsAudioFile(string path) => AudioExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static List<string> AudioFiles(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder).Where(IsAudioFile).OrderBy(f => Path.GetFileName(f).StartsWith("song", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(f => f).ToList()
            : [];

    public static bool HasChart(string folder) =>
        Directory.Exists(folder) &&
        (Directory.GetFiles(folder, "*.mid").Length > 0 || Directory.GetFiles(folder, "*.midi").Length > 0 || Directory.GetFiles(folder, "*.chart").Length > 0);

    /// <summary>Can the editor write in this folder? (a song opened inside Program Files cannot).</summary>
    public static bool IsWritable(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            var probe = Path.Combine(folder, ".mle-escritura.tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>A folder with audio and no chart at all: the case for starting a song from scratch.</summary>
    public static bool IsAudioOnlyFolder(string folder) => !HasChart(folder) && AudioFiles(folder).Count > 0;

    /// <summary>The game only plays audio with its stem names: true when the file already has one.</summary>
    public static bool HasGameAudioName(string path) => GameAudioNames.Contains(Path.GetFileNameWithoutExtension(path));

    /// <summary>"Artist - Title" from a folder or file name, else the name as the title.</summary>
    public static (string Artist, string Title) GuessCredits(string name)
    {
        name = name.Trim();
        int dash = name.IndexOf(" - ", StringComparison.Ordinal);
        return dash > 0 ? (name[..dash].Trim(), name[(dash + 3)..].Trim()) : ("", name);
    }

    /// <summary>Length of a playable audio file in ms (null for .opus or unreadable files).</summary>
    public static long? AudioLengthMs(string path)
    {
        try
        {
            if (Path.GetExtension(path).Equals(".opus", StringComparison.OrdinalIgnoreCase)) return null;
            using var r = WaveformService.OpenReader(path);
            var ms = (long)r.TotalTime.TotalMilliseconds;
            return ms > 0 ? ms : null;
        }
        catch { return null; }
    }

    public sealed class Options
    {
        public required string Folder { get; init; }
        public string Title { get; init; } = "";
        public string Artist { get; init; } = "";
        public string Charter { get; init; } = "";
        public string Genre { get; init; } = "";
        public string Year { get; init; } = "";
        public double Bpm { get; init; } = 120;
        /// <summary>The UltraStar .txt whose voice is imported right after the project is created.</summary>
        public string? UltraStarPath { get; init; }
        /// <summary>Where the first beat falls in the audio: a short lead-in tempo puts beat 1 of the grid on it.</summary>
        public double FirstBeatMs { get; init; }
        /// <summary>
        /// Every beat (and downbeat) heard in the audio, in ms: when given, the tempo map follows them
        /// beat by beat and the bars start on the downbeats, instead of one BPM for the whole song.
        /// </summary>
        public IReadOnlyList<double>? BeatsMs { get; init; }
        public IReadOnlyList<double>? DownbeatsMs { get; init; }
        /// <summary>Audio to copy into the folder as <c>song.&lt;ext&gt;</c> when it is not there with a game name yet.</summary>
        public string? AudioPath { get; init; }
        public int TicksPerBeat { get; init; } = 480;
    }

    public sealed class Result
    {
        public required string Folder { get; init; }
        public required string MidiPath { get; init; }
        public required string IniPath { get; init; }
        public string? CopiedAudio { get; init; }
        public long? SongLengthMs { get; init; }
        /// <summary>Set when the song was started from a karaoke file: its voice is imported on load.</summary>
        public string? UltraStarPath { get; init; }
    }

    /// <summary>
    /// Creates the folder if needed, copies the audio in as <c>song.ext</c> when it is not a
    /// game-named file inside the folder already, and writes notes.mid + song.ini. Never overwrites
    /// an existing notes.mid / song.ini.
    /// </summary>
    public static Result Create(Options o)
    {
        Directory.CreateDirectory(o.Folder);
        var midi = Path.Combine(o.Folder, "notes.mid");
        var ini = Path.Combine(o.Folder, "song.ini");
        if (File.Exists(midi)) throw new InvalidOperationException(L.X("Ya existe notes.mid en {0}", o.Folder));

        string? copied = null;
        if (o.AudioPath is { } audio && File.Exists(audio))
        {
            bool inside = string.Equals(Path.GetDirectoryName(Path.GetFullPath(audio)), Path.GetFullPath(o.Folder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
            if (!(inside && HasGameAudioName(audio)))
            {
                var dest = Path.Combine(o.Folder, "song" + Path.GetExtension(audio).ToLowerInvariant());
                if (!File.Exists(dest))
                {
                    File.Copy(audio, dest);
                    copied = dest;
                }
            }
        }

        long? length = AudioFiles(o.Folder).Select(AudioLengthMs).Where(l => l is not null).DefaultIfEmpty(null).Max();
        var file = o.BeatsMs is { Count: >= 8 } beats
            ? BuildBeatMappedMidi(beats, o.DownbeatsMs ?? [], o.TicksPerBeat, length, o.Title)
            : BuildEmptyMidi(o.Bpm, o.TicksPerBeat, length, o.Title, o.FirstBeatMs);
        file.Write(midi, true, settings: MidiLyricService.WritingSettings);

        if (!File.Exists(ini))
        {
            var s = new SongIni();
            s.Set("name", o.Title.Trim().Length > 0 ? o.Title.Trim() : Path.GetFileName(o.Folder.TrimEnd('\\', '/')));
            s.Set("artist", o.Artist.Trim().Length > 0 ? o.Artist.Trim() : L.T("Desconocido"));
            s.Set("album", "");
            s.Set("genre", o.Genre.Trim());
            s.Set("year", o.Year.Trim());
            s.Set("charter", o.Charter.Trim());
            s.Set("song_length", (length ?? 0).ToString());
            s.Set("delay", "0");
            s.Set("preview_start_time", "-1");
            s.Set("diff_band", "-1");
            s.Set("diff_vocals", "-1");
            s.Set("diff_guitar", "-1");
            s.Set("diff_bass", "-1");
            s.Set("diff_drums", "-1");
            s.Set("diff_keys", "-1");
            s.Set("loading_phrase", "");
            s.Save(ini);
        }
        return new Result
        {
            Folder = o.Folder, MidiPath = midi, IniPath = ini, CopiedAudio = copied,
            SongLengthMs = length, UltraStarPath = o.UltraStarPath,
        };
    }

    /// <summary>
    /// Tempo track (bpm, 4/4), EVENTS with [music_start] and [end] at the audio length, empty PART
    /// VOCALS. With a first-beat offset the first beat of the grid is stretched to that length (a
    /// lead-in tempo, the way charters align a grid to audio that does not start on the beat).
    /// </summary>
    /// <summary>
    /// The empty chart on a beat-mapped grid: one tempo per detected beat (the grid follows a band that
    /// speeds up and slows down), a lead-in before the first beat, and bars that start on the detected
    /// downbeats (a bar of 3 or 5 beats gets its own time signature). Measured on the bench
    /// (tools/bench/tempo.py, 8 songs): 79 % of the official bar lines land within 70 ms, against 5–8 %
    /// for one BPM for the whole song.
    /// </summary>
    public static MidiFile BuildBeatMappedMidi(IReadOnlyList<double> beatsMs, IReadOnlyList<double> downbeatsMs, int ticksPerBeat,
                                               long? lengthMs, string name)
    {
        int tpb = Math.Clamp(ticksPerBeat, 24, 32767);
        // beats closer than 150 ms are a stutter of the detector
        var beats = new List<double>();
        foreach (var b in beatsMs.OrderBy(x => x))
            if (beats.Count == 0 || b - beats[^1] >= 150) beats.Add(b);
        var gaps = beats.Zip(beats.Skip(1), (a, b) => b - a).OrderBy(x => x).ToList();
        double typical = gaps.Count > 0 ? gaps[gaps.Count / 2] : 500;

        // lead-in: from 0 to the first beat, in whole beats of about the song's length
        int lead = beats[0] < 40 ? 0 : Math.Max(1, (int)Math.Round(beats[0] / typical));
        var tempos = new List<(long Tick, long Us)>();
        if (lead > 0) tempos.Add((0, (long)Math.Round(beats[0] / lead * 1000.0)));
        for (int k = 0; k < beats.Count; k++)
        {
            double len = k + 1 < beats.Count ? beats[k + 1] - beats[k] : typical;
            tempos.Add(((long)(lead + k) * tpb, (long)Math.Round(Math.Clamp(len, 150, 3000) * 1000.0)));
        }

        // bars: the beat each downbeat falls on (within 70 ms), as global beat indices
        var starts = new List<int>();
        foreach (var d in downbeatsMs.OrderBy(x => x))
        {
            int k = beats.BinarySearch(d);
            if (k < 0) k = ~k;
            int best = k < beats.Count && (k == 0 || beats[k] - d < d - beats[k - 1]) ? k : k - 1;
            if (best >= 0 && best < beats.Count && Math.Abs(beats[best] - d) <= 70 && (starts.Count == 0 || lead + best > starts[^1]))
                starts.Add(lead + best);
        }
        var sigs = new List<(long Tick, int Num)>();
        void Bars(int from, int to)
        {
            int n = to - from;
            while (n > 0)
            {
                int bar = n > 7 ? 4 : n;
                if (bar == 1 && sigs.Count > 0) break;                       // a stray beat: it joins the previous bar
                if (sigs.Count == 0 || sigs[^1].Num != bar) sigs.Add(((long)from * tpb, bar));
                from += bar;
                n -= bar;
            }
        }
        int at = 0;
        foreach (var s in starts.Where(s => s > 0))
        {
            Bars(at, s);
            at = s;
        }
        if (sigs.Count == 0 || sigs[^1].Num != 4) sigs.Add(((long)at * tpb, 4));

        var file = new MidiFile { TimeDivision = new TicksPerQuarterNoteTimeDivision((short)tpb) };
        var timed = new List<(long Tick, MidiEvent Ev)>();
        foreach (var (tick, num) in sigs) timed.Add((tick, new TimeSignatureEvent((byte)Math.Clamp(num, 1, 15), 4)));
        foreach (var (tick, us) in tempos) timed.Add((tick, new SetTempoEvent(us)));
        var tempo = new TrackChunk(new SequenceTrackNameEvent(string.IsNullOrWhiteSpace(name) ? "notes" : name.Trim()));
        long prev = 0;
        foreach (var (tick, ev) in timed.OrderBy(t => t.Tick).ThenBy(t => t.Ev is TimeSignatureEvent ? 0 : 1))
        {
            ev.DeltaTime = tick - prev;
            prev = tick;
            tempo.Events.Add(ev);
        }
        file.Chunks.Add(tempo);

        // [end] at the audio's length on this map
        long endTick;
        if (lengthMs is { } ms)
        {
            double lastMs = beats[^1];
            endTick = ms <= lastMs
                ? (long)(lead + Math.Max(0, beats.FindLastIndex(b => b <= ms))) * tpb
                : (long)(lead + beats.Count - 1) * tpb + (long)Math.Round((ms - lastMs) / typical * tpb);
        }
        else endTick = (long)(lead + beats.Count) * tpb;
        var events = new TrackChunk(
            new SequenceTrackNameEvent("EVENTS"),
            new TextEvent("[music_start]") { DeltaTime = tpb * 2 },
            new TextEvent("[end]") { DeltaTime = Math.Max(1, endTick - tpb * 2) });
        file.Chunks.Add(events);
        file.Chunks.Add(new TrackChunk(new SequenceTrackNameEvent("PART VOCALS")));
        return file;
    }

    public static MidiFile BuildEmptyMidi(double bpm, int ticksPerBeat, long? lengthMs, string name, double firstBeatMs = 0)
    {
        bpm = Math.Clamp(bpm, 20, 400);
        var file = new MidiFile { TimeDivision = new TicksPerQuarterNoteTimeDivision((short)Math.Clamp(ticksPerBeat, 24, 32767)) };
        var tempo = new TrackChunk(
            new SequenceTrackNameEvent(string.IsNullOrWhiteSpace(name) ? "notes" : name.Trim()),
            new TimeSignatureEvent(4, 4));
        double leadMs = firstBeatMs >= 40 && firstBeatMs <= 5000 ? firstBeatMs : 0;
        if (leadMs > 0)
        {
            // beat 0 → first audio beat lasts leadMs, then the real tempo from beat 1 on
            tempo.Events.Add(new SetTempoEvent((long)Math.Round(leadMs * 1000.0)));
            tempo.Events.Add(new SetTempoEvent((long)Math.Round(60_000_000.0 / bpm)) { DeltaTime = ticksPerBeat });
        }
        else
            tempo.Events.Add(new SetTempoEvent((long)Math.Round(60_000_000.0 / bpm)));
        file.Chunks.Add(tempo);

        long endTick = lengthMs is { } ms
            ? (long)Math.Round(Math.Max(0, ms - leadMs) / 1000.0 * bpm / 60.0 * ticksPerBeat) + (leadMs > 0 ? ticksPerBeat : 0)
            : ticksPerBeat * 4L * 60;
        var events = new TrackChunk(
            new SequenceTrackNameEvent("EVENTS"),
            new TextEvent("[music_start]") { DeltaTime = ticksPerBeat * 2 },
            new TextEvent("[end]") { DeltaTime = Math.Max(1, endTick - ticksPerBeat * 2) });
        file.Chunks.Add(events);

        file.Chunks.Add(new TrackChunk(new SequenceTrackNameEvent("PART VOCALS")));
        return file;
    }
}
