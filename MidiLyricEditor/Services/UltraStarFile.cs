using System.Globalization;
using System.IO;
using System.Text;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>How UltraStar wrote the note: ':' normal, '*' golden, 'F' freestyle, 'R'/'G' rap.</summary>
public enum UltraStarNoteKind { Normal, Golden, Freestyle, Rap, RapGolden }

/// <summary>One note of an UltraStar .txt: a beat, a length in beats, a pitch and a piece of text.</summary>
public sealed class UltraStarNote
{
    public UltraStarNoteKind Kind { get; init; }
    /// <summary>1 or 2 in a duet file; 1 when the file has no P lines.</summary>
    public int Player { get; init; } = 1;
    public double Beat { get; init; }
    public double Length { get; init; }
    /// <summary>UltraStar pitch: 0 = C4 (MIDI 60).</summary>
    public int Pitch { get; init; }
    /// <summary>The syllable as written, leading space and all (the space is what starts a word).</summary>
    public string Text { get; init; } = "";

    /// <summary>Golden notes are the bonus notes of the karaoke game (they become Star Power here).</summary>
    public bool IsGolden => Kind is UltraStarNoteKind.Golden or UltraStarNoteKind.RapGolden;
    /// <summary>Freestyle and rap are not scored on pitch: the spoken syllables of the chart.</summary>
    public bool IsSpoken => Kind is UltraStarNoteKind.Freestyle or UltraStarNoteKind.Rap or UltraStarNoteKind.RapGolden;
}

/// <summary>A lyric line: the notes between two '-' line breaks. It becomes a phrase.</summary>
public sealed class UltraStarLine
{
    public int Player { get; init; } = 1;
    public List<UltraStarNote> Notes { get; } = [];
    /// <summary>Beat of the '-' that closes the line; NaN for the last line of the file.</summary>
    public double BreakBeat { get; set; } = double.NaN;
    public bool HasGolden => Notes.Any(n => n.IsGolden);
    public string Text => string.Concat(Notes.Select(n => n.Text)).Replace("~", "").Trim();
}

/// <summary>
/// An UltraStar / UltraStar WorldParty song file (.txt): header tags plus one line per note.
/// It is a full vocal chart — syllables, pitches and line breaks — so it imports straight into a
/// voice. Times are beats: <c>ms = GAP + beat · 60000 / (BPM · 4)</c>.
/// </summary>
public sealed class UltraStarSong
{
    public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<UltraStarNote> Notes { get; } = [];
    public List<UltraStarLine> Lines { get; } = [];
    /// <summary>Mid-song tempo changes ("B beat bpm" lines); the header BPM is the first one.</summary>
    public List<(double Beat, double Bpm)> TempoChanges { get; } = [];
    public List<string> Warnings { get; } = [];

    public string Title => Tags.GetValueOrDefault("TITLE", "").Trim();
    public string Artist => Tags.GetValueOrDefault("ARTIST", "").Trim();
    public string Creator => Tags.GetValueOrDefault("CREATOR", Tags.GetValueOrDefault("AUTHOR", "")).Trim();
    public string Genre => Tags.GetValueOrDefault("GENRE", "").Trim();
    public string Year => Tags.GetValueOrDefault("YEAR", "").Trim();
    public string Language => Tags.GetValueOrDefault("LANGUAGE", "").Trim();
    public string AudioName => Tags.GetValueOrDefault("MP3", Tags.GetValueOrDefault("AUDIO", "")).Trim();
    public string CoverName => Tags.GetValueOrDefault("COVER", "").Trim();

    /// <summary>The BPM as written in the file (its beats are quarters of this).</summary>
    public double Bpm { get; private set; } = 120;
    /// <summary>Where beat 0 falls in the audio, in milliseconds.</summary>
    public double GapMs { get; private set; }
    /// <summary>Old files can write beats relative to the start of each line.</summary>
    public bool Relative { get; private set; }
    /// <summary>The path it was read from, when it was read from disk.</summary>
    public string Path { get; private set; } = "";

    public List<int> Players => Notes.Select(n => n.Player).Distinct().OrderBy(p => p).ToList();
    public bool IsDuet => Players.Count > 1;

    /// <summary>The name of a duet singer as the file declares it ("P1" when it does not).</summary>
    public string PlayerName(int player)
    {
        foreach (var key in new[] { $"DUETSINGERP{player}", $"P{player}" })
            if (Tags.TryGetValue(key, out var v) && v.Trim().Length > 0) return v.Trim();
        return $"P{player}";
    }

    /// <summary>Milliseconds of one beat at a given tempo (UltraStar counts four beats per BPM unit).</summary>
    public static double BeatMs(double bpm) => 60000.0 / (Math.Max(1e-6, bpm) * 4.0);

    /// <summary>When a beat happens in the audio, following the file's tempo changes.</summary>
    public double BeatToMs(double beat)
    {
        double ms = GapMs, from = 0, bpm = Bpm;
        foreach (var (at, next) in TempoChanges)
        {
            if (at >= beat) break;
            if (at > from) { ms += (at - from) * BeatMs(bpm); from = at; }
            bpm = next;
        }
        return ms + (beat - from) * BeatMs(bpm);
    }

    public double FirstNoteMs => Notes.Count == 0 ? 0 : BeatToMs(Notes.Min(n => n.Beat));
    public double LastNoteMs => Notes.Count == 0 ? 0 : Notes.Max(n => BeatToMs(n.Beat + n.Length));

    /// <summary>
    /// A musical tempo for the chart's grid: the file's BPM folded into a normal range (karaoke
    /// files often write it doubled or halved, which moves no note but makes an unusable grid).
    /// </summary>
    public double SuggestedSongBpm()
    {
        double b = Bpm;
        while (b > 190) b /= 2;
        while (b > 0 && b < 60) b *= 2;
        return Math.Round(b, 2);
    }

    /// <summary>Where the first beat of that grid falls, so the bars line up with the karaoke beats.</summary>
    public double SuggestedFirstBeatMs()
    {
        double quarter = 60000.0 / Math.Max(1e-6, SuggestedSongBpm());
        if (GapMs <= 0 || quarter <= 0) return 0;
        double lead = GapMs - Math.Floor(GapMs / quarter) * quarter;
        return lead < 40 ? lead + quarter : lead;   // SongProject ignores a lead-in under 40 ms
    }

    // ── Reading ───────────────────────────────────────────────────────

    /// <summary>Reads a .txt from disk (UTF-8 with or without BOM, otherwise Windows-1252).</summary>
    public static UltraStarSong Load(string path)
    {
        var song = Parse(ReadText(path));
        song.Path = path;
        return song;
    }

    /// <summary>True when the file starts like an UltraStar chart, without reading all of it.</summary>
    public static bool LooksLikeUltraStar(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (!System.IO.Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase)) return false;
            using var r = new StreamReader(path, Encoding.Latin1);
            for (int i = 0; i < 30; i++)
            {
                var line = r.ReadLine();
                if (line is null) return false;
                line = line.TrimStart('﻿', ' ');
                if (line.StartsWith("#BPM:", StringComparison.OrdinalIgnoreCase)) return true;
                if (line.Length > 0 && !line.StartsWith('#')) return false;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>Every UltraStar .txt of a folder (a song often ships a solo one and a [MULTI] duet).</summary>
    public static List<string> FindAllIn(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return [];
            return Directory.GetFiles(folder, "*.txt").OrderBy(f => f).Where(LooksLikeUltraStar).ToList();
        }
        catch { return []; }
    }

    /// <summary>
    /// The karaoke file of a folder. With several, the one with the most singers wins (the
    /// "[MULTI]" duet version holds everything the solo one has, split between its two singers).
    /// </summary>
    public static string? FindIn(string folder)
    {
        var all = FindAllIn(folder);
        if (all.Count <= 1) return all.FirstOrDefault();

        string? best = null;
        int bestPlayers = -1, bestLength = int.MaxValue;
        foreach (var file in all)
        {
            int players, length = System.IO.Path.GetFileName(file).Length;
            try { players = Load(file).Players.Count; } catch { continue; }
            if (players > bestPlayers || (players == bestPlayers && length < bestLength))
                (best, bestPlayers, bestLength) = (file, players, length);
        }
        return best ?? all[0];
    }

    /// <summary>The audio the chart was timed against (#MP3), when it is there next to the .txt.</summary>
    public string? AudioFile()
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (dir is null || dir.Length == 0) return null;
        if (AudioName.Length > 0)
        {
            var named = System.IO.Path.Combine(dir, AudioName);
            if (File.Exists(named)) return named;
        }
        return SongProject.AudioFiles(dir).FirstOrDefault();
    }

    /// <summary>Karaoke .txt files are Windows-1252 unless they carry a BOM or decode as UTF-8.</summary>
    public static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes);
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (ArgumentException) { return Cp1252(bytes); }
    }

    /// <summary>Latin-1 plus the few Windows-1252 characters that live where Latin-1 has controls.</summary>
    private static string Cp1252(byte[] bytes)
    {
        const string high = "€\u0081‚ƒ„…†‡ˆ‰Š‹Œ\u008dŽ\u008f\u0090‘’“”•–—˜™š›œ\u009džŸ";
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
            sb.Append(b is >= 0x80 and <= 0x9F ? high[b - 0x80] : (char)b);
        return sb.ToString();
    }

    public static UltraStarSong Parse(string text)
        => Parse(text.Split('\n').Select(l => l.TrimEnd('\r')));

    public static UltraStarSong Parse(IEnumerable<string> lines)
    {
        var song = new UltraStarSong();
        var current = new UltraStarLine();
        int player = 1;
        double relative = 0;
        bool ended = false;
        // read before the notes: a relative file adds up its line breaks as it goes
        bool isRelative = false;

        foreach (var rawLine in lines)
        {
            if (ended) break;
            var line = rawLine.TrimStart('﻿');
            if (line.Trim().Length == 0) continue;

            if (line[0] == '#')
            {
                int colon = line.IndexOf(':');
                if (colon > 1)
                {
                    var key = line[1..colon].Trim();
                    var value = line[(colon + 1)..].Trim();
                    song.Tags[key] = value;
                    if (key.Equals("RELATIVE", StringComparison.OrdinalIgnoreCase))
                        isRelative = value.StartsWith("y", StringComparison.OrdinalIgnoreCase);
                }
                continue;
            }

            switch (char.ToUpperInvariant(line[0]))
            {
                case 'E':
                    ended = true;
                    break;

                case 'P':   // "P1" / "P 2": everything that follows belongs to that singer
                {
                    var n = line[1..].Trim();
                    player = int.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 10 ? p : player;
                    if (current.Notes.Count > 0) { song.Lines.Add(current); }
                    current = new UltraStarLine { Player = player };
                    relative = 0;
                    break;
                }

                case 'B':   // tempo change: "B <beat> <bpm>"
                {
                    var f = Fields(line[1..], 2);
                    if (f.Count == 2 && TryNum(f[0], out var atBeat) && TryNum(f[1], out var newBpm) && newBpm > 0)
                        song.TempoChanges.Add((atBeat + relative, newBpm));
                    break;
                }

                case '-':   // line break: "- <beat>" or, in relative files, "- <end> <next start>"
                {
                    var f = Fields(line[1..], 2);
                    if (f.Count > 0 && TryNum(f[0], out var at)) current.BreakBeat = at + relative;
                    if (current.Notes.Count > 0) song.Lines.Add(current);
                    current = new UltraStarLine { Player = player };
                    if (isRelative)
                    {
                        if (f.Count > 1 && TryNum(f[1], out var next)) relative += next;
                        else if (f.Count > 0 && TryNum(f[0], out var same)) relative += same;
                    }
                    break;
                }

                case ':' or '*' or 'F' or 'R' or 'G':
                {
                    var note = ParseNote(line, player, relative, song);
                    if (note is null) break;
                    song.Notes.Add(note);
                    current.Notes.Add(note);
                    break;
                }

                default:
                    song.Warnings.Add(L.F($"Línea no reconocida: «{Trim(line)}»"));
                    break;
            }
        }
        if (current.Notes.Count > 0) song.Lines.Add(current);

        song.Relative = isRelative;
        song.Bpm = song.Tags.TryGetValue("BPM", out var bpm) && TryNum(bpm, out var b) && b > 0 ? b : 120;
        song.GapMs = song.Tags.TryGetValue("GAP", out var gap) && TryNum(gap, out var g) ? g : 0;
        song.TempoChanges.Sort((x, y) => x.Beat.CompareTo(y.Beat));

        if (song.Relative && song.Lines.Count > 1)
            song.Warnings.Add(L.T("El archivo usa tiempos relativos (#RELATIVE): comprueba la sincronización antes de guardar."));
        return song;
    }

    /// <summary>
    /// "&lt;type&gt; &lt;beat&gt; &lt;length&gt; &lt;pitch&gt; &lt;text&gt;" — the text keeps its leading
    /// spaces, which is how UltraStar marks the start of a word.
    /// </summary>
    private static UltraStarNote? ParseNote(string line, int player, double relative, UltraStarSong song)
    {
        var kind = char.ToUpperInvariant(line[0]) switch
        {
            '*' => UltraStarNoteKind.Golden,
            'F' => UltraStarNoteKind.Freestyle,
            'R' => UltraStarNoteKind.Rap,
            'G' => UltraStarNoteKind.RapGolden,
            _   => UltraStarNoteKind.Normal,
        };

        int i = 1;
        var numbers = new double[3];
        for (int k = 0; k < 3; k++)
        {
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
            int start = i;
            while (i < line.Length && line[i] != ' ' && line[i] != '\t') i++;
            if (i == start || !TryNum(line[start..i], out numbers[k]))
            {
                song.Warnings.Add(L.F($"Nota ilegible: «{Trim(line)}»"));
                return null;
            }
        }
        if (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;   // one separator space; the rest is the syllable

        return new UltraStarNote
        {
            Kind = kind,
            Player = player,
            Beat = numbers[0] + relative,
            Length = Math.Max(0, numbers[1]),
            Pitch = (int)Math.Round(numbers[2]),
            Text = i <= line.Length ? line[i..] : "",
        };
    }

    private static List<string> Fields(string s, int max)
        => s.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Take(max).ToList();

    /// <summary>Karaoke files write decimals with a comma or a dot depending on who made them.</summary>
    private static bool TryNum(string s, out double value)
        => double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string Trim(string s) => s.Length <= 40 ? s : s[..40] + "…";
}
