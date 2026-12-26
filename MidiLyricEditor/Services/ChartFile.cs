using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MidiLyricEditor.Services;

/// <summary>
/// A Clone Hero <c>notes.chart</c> read into memory: song info, tempo map, global events
/// (sections, lyrics, phrases) and one note list per instrument track and difficulty.
/// Only what <see cref="ChartToMidi"/> needs; unknown lines are kept out of the way.
/// </summary>
public sealed class ChartFile
{
    public sealed record TempoEvent(long Tick, int BpmTimes1000);
    public sealed record TimeSigEvent(long Tick, int Numerator, int DenominatorPow2);
    public sealed record GlobalEvent(long Tick, string Text);
    public sealed record ChartNote(long Tick, int Fret, long Length);
    public sealed record ChartSpecial(long Tick, int Type, long Length);
    public sealed record TrackEvent(long Tick, string Name);

    public sealed class Track
    {
        public required string Instrument { get; init; }   // Single, DoubleBass, Drums, …
        public required string Difficulty { get; init; }   // Easy, Medium, Hard, Expert
        public List<ChartNote> Notes { get; } = [];
        public List<ChartSpecial> Specials { get; } = [];
        public List<TrackEvent> Events { get; } = [];
    }

    public string Name { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public string Charter { get; private set; } = "";
    public int Resolution { get; private set; } = 192;
    /// <summary>Chart delay relative to the audio, in seconds (the .chart "Offset").</summary>
    public double OffsetSeconds { get; private set; }
    public List<TempoEvent> Tempos { get; } = [];
    public List<TimeSigEvent> TimeSignatures { get; } = [];
    public List<GlobalEvent> Events { get; } = [];
    public List<Track> Tracks { get; } = [];

    public static readonly string[] Difficulties = ["Easy", "Medium", "Hard", "Expert"];

    /// <summary>Lyric syllables from the [Events] section grouped by phrase: (tick, text, phrase index).</summary>
    public List<(long Tick, string Text, int Phrase)> LyricSyllables
    {
        get
        {
            var result = new List<(long, string, int)>();
            int phrase = -1;
            bool open = false;
            foreach (var e in Events.OrderBy(e => e.Tick))
            {
                if (e.Text == "phrase_start") { phrase++; open = true; }
                else if (e.Text == "phrase_end") open = false;
                else if (e.Text.StartsWith("lyric ", StringComparison.Ordinal) || e.Text == "lyric")
                {
                    if (!open) { phrase++; open = true; }   // lyrics outside a phrase start their own line
                    var text = e.Text.Length > 6 ? e.Text[6..] : "";
                    result.Add((e.Tick, text, phrase));
                }
            }
            return result;
        }
    }

    /// <summary>Phrase boundaries from phrase_start / phrase_end, by phrase index.</summary>
    public List<(long Start, long End)> LyricPhrases
    {
        get
        {
            var result = new List<(long, long)>();
            long start = -1;
            foreach (var e in Events.OrderBy(e => e.Tick))
            {
                if (e.Text == "phrase_start") { if (start >= 0) result.Add((start, e.Tick)); start = e.Tick; }
                else if (e.Text == "phrase_end" && start >= 0) { result.Add((start, e.Tick)); start = -1; }
            }
            if (start >= 0) result.Add((start, long.MaxValue));
            return result;
        }
    }

    /// <summary>The lyrics as text, one line per phrase, syllables joined into words ("Dien-" + "te" → "Diente").</summary>
    public List<string> LyricLines
    {
        get
        {
            var lines = new List<string>();
            foreach (var group in LyricSyllables.GroupBy(s => s.Phrase).OrderBy(g => g.Key))
            {
                var words = new List<string>();
                var cur = new StringBuilder();
                foreach (var (_, raw, _) in group)
                {
                    var t = raw.Trim();
                    if (t.Length == 0 || t is "+" or "#" or "^") continue;
                    t = t.Replace("=", "-").Replace("§", " ");
                    t = Regex.Replace(t, "[#^*%$/]", "");
                    if (t.EndsWith('-')) { cur.Append(t, 0, t.Length - 1); continue; }
                    cur.Append(t);
                    if (cur.Length > 0) words.Add(cur.ToString());
                    cur.Clear();
                }
                if (cur.Length > 0) words.Add(cur.ToString());
                if (words.Count > 0) lines.Add(string.Join(' ', words));
            }
            return lines;
        }
    }

    // ── tick → time ───────────────────────────────────────────────────

    /// <summary>Seconds at a tick, following the tempo map (no Offset applied).</summary>
    public double TickToSeconds(long tick)
    {
        var tempos = Tempos.OrderBy(t => t.Tick).ToList();
        if (tempos.Count == 0 || tempos[0].Tick > 0) tempos.Insert(0, new TempoEvent(0, 120_000));
        double sec = 0;
        for (int i = 0; i < tempos.Count; i++)
        {
            long segStart = tempos[i].Tick;
            long segEnd = i + 1 < tempos.Count ? tempos[i + 1].Tick : long.MaxValue;
            double secPerTick = 60.0 / (tempos[i].BpmTimes1000 / 1000.0) / Resolution;
            if (tick <= segEnd) return sec + (tick - segStart) * secPerTick;
            sec += (segEnd - segStart) * secPerTick;
        }
        return sec;
    }

    // ── parsing ───────────────────────────────────────────────────────

    public static bool IsChartFile(string path) => path.EndsWith(".chart", StringComparison.OrdinalIgnoreCase);

    public static ChartFile Load(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        return Parse(text);
    }

    private static readonly Regex SectionRx = new(@"^\[(?<name>[^\]]+)\]\s*$", RegexOptions.Compiled);
    private static readonly Regex TrackRx = new(@"^(?<diff>Easy|Medium|Hard|Expert)(?<inst>[A-Za-z]+)$", RegexOptions.Compiled);

    public static ChartFile Parse(string text)
    {
        var chart = new ChartFile();
        string? section = null;
        Track? track = null;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim().TrimStart('﻿');
            if (line.Length == 0 || line == "{" || line == "}") continue;
            var m = SectionRx.Match(line);
            if (m.Success)
            {
                section = m.Groups["name"].Value.Trim();
                track = null;
                var tm = TrackRx.Match(section);
                if (tm.Success)
                {
                    track = new Track { Difficulty = tm.Groups["diff"].Value, Instrument = tm.Groups["inst"].Value };
                    chart.Tracks.Add(track);
                }
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            switch (section)
            {
                case "Song":
                    chart.ReadSongField(key, value);
                    break;
                case "SyncTrack":
                    if (long.TryParse(key, out var st)) chart.ReadSync(st, value);
                    break;
                case "Events":
                    if (long.TryParse(key, out var et) && value.StartsWith("E ", StringComparison.Ordinal))
                        chart.Events.Add(new GlobalEvent(et, Unquote(value[2..])));
                    break;
                default:
                    if (track is not null && long.TryParse(key, out var tt)) ReadTrackLine(track, tt, value);
                    break;
            }
        }
        chart.Tempos.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        chart.TimeSignatures.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        chart.Events.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        return chart;
    }

    private void ReadSongField(string key, string value)
    {
        switch (key)
        {
            case "Name": Name = Unquote(value); break;
            case "Artist": Artist = Unquote(value); break;
            case "Charter": Charter = Unquote(value); break;
            case "Resolution":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) && r > 0) Resolution = r;
                break;
            case "Offset":
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var o)) OffsetSeconds = o;
                break;
        }
    }

    private void ReadSync(long tick, string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return;
        switch (parts[0])
        {
            case "B" when int.TryParse(parts[1], out var bpm): Tempos.Add(new TempoEvent(tick, bpm)); break;
            case "TS" when int.TryParse(parts[1], out var num):
                int den = parts.Length > 2 && int.TryParse(parts[2], out var d) ? d : 2;
                TimeSignatures.Add(new TimeSigEvent(tick, num, den));
                break;
        }
    }

    private static void ReadTrackLine(Track track, long tick, string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return;
        switch (parts[0])
        {
            case "N" when parts.Length >= 3 && int.TryParse(parts[1], out var fret) && long.TryParse(parts[2], out var len):
                track.Notes.Add(new ChartNote(tick, fret, len));
                break;
            case "S" when parts.Length >= 3 && int.TryParse(parts[1], out var type) && long.TryParse(parts[2], out var slen):
                track.Specials.Add(new ChartSpecial(tick, type, slen));
                break;
            case "E":
                track.Events.Add(new TrackEvent(tick, Unquote(string.Join(' ', parts.Skip(1)))));
                break;
        }
    }

    private static string Unquote(string s)
    {
        s = s.Trim();
        return s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;
    }
}
