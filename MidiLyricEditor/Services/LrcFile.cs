using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Karaoke lyrics (.lrc): one line per phrase with its time, the format every karaoke player and
/// most music apps read. Writing it lets the work done here be used outside the game; reading it
/// gives the AI generator a lyrics sheet without the timestamps.
/// </summary>
public static class LrcFile
{
    /// <summary>Builds the .lrc of one voice: a line per phrase, as the game shows it.</summary>
    public static string Build(IReadOnlyList<VocalNote> notes, IReadOnlyList<VocalPhrase> phrases,
                               VoiceId voice, string? title = null, string? artist = null, double offsetMs = 0)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(title)) sb.AppendLine($"[ti:{title.Trim()}]");
        if (!string.IsNullOrWhiteSpace(artist)) sb.AppendLine($"[ar:{artist.Trim()}]");
        sb.AppendLine($"[re:{Edition.AppName}]");

        var mine = notes.Where(n => n.Voice == voice).OrderBy(n => n.StartMs).ToList();
        var myPhrases = phrases.Where(p => p.Voice == voice).OrderBy(p => p.StartMs).ToList();

        if (myPhrases.Count == 0 && mine.Count > 0)
            myPhrases = VocalPhrase.Generate(mine, voice);

        foreach (var p in myPhrases)
        {
            var text = LineText(mine.Where(n => n.StartMs >= p.StartMs - 1 && n.StartMs <= p.EndMs + 1));
            if (text.Length == 0) continue;
            sb.AppendLine($"[{Stamp(p.StartMs + offsetMs)}]{text}");
        }
        // a final empty line marks the end for players that need it
        if (myPhrases.Count > 0) sb.AppendLine($"[{Stamp(myPhrases[^1].EndMs + offsetMs)}]");
        return sb.ToString();
    }

    public static void Write(string path, string content) => File.WriteAllText(path, content, new UTF8Encoding(false));

    /// <summary>Syllables of a phrase joined into readable words (the charting marks are dropped).</summary>
    public static string LineText(IEnumerable<VocalNote> notes)
    {
        var sb = new StringBuilder();
        foreach (var n in notes.OrderBy(n => n.StartMs))
        {
            string raw = (n.Text ?? "").Trim();
            if (raw.Length == 0 || raw == "+") continue;
            bool joins = raw.EndsWith('-') || raw.EndsWith('=');
            string word = raw.TrimEnd('#', '^', '*', '%', '$');
            if (word.EndsWith('=')) word = word[..^1] + "-";
            else if (word.EndsWith('-')) word = word[..^1];
            word = word.Replace("§", " ");
            sb.Append(word);
            if (!joins) sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    private static string Stamp(double ms)
    {
        if (ms < 0) ms = 0;
        int total = (int)Math.Round(ms / 10);        // hundredths
        int cents = total % 100, seconds = total / 100 % 60, minutes = total / 6000;
        return $"{minutes:00}:{seconds:00}.{cents:00}";
    }

    private static readonly Regex StampRe = new(@"\[\d{1,2}:\d{1,2}(?:[.:]\d{1,3})?\]", RegexOptions.Compiled);
    private static readonly Regex TagRe = new(@"^\s*\[(ti|ar|al|by|re|ve|offset|length|la):[^\]]*\]\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The plain lyrics of an .lrc: the timestamps and the header tags go away and what is left is
    /// one line per phrase, which is exactly what the generator wants.
    /// </summary>
    public static string ToPlainLyrics(string lrc)
    {
        var lines = new List<string>();
        foreach (var raw in lrc.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (TagRe.IsMatch(line)) continue;
            var text = StampRe.Replace(line, "").Trim();
            if (text.Length > 0) lines.Add(text);
        }
        return string.Join(Environment.NewLine, lines);
    }

    public static bool LooksLikeLrc(string text) => StampRe.IsMatch(text);
}
