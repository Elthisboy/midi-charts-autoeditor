using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MidiLyricEditor.Services.VocalAi;

/// <summary>One word of a source and who sings it there: 1, 2, 3 (both) or 0 (it does not say).</summary>
public readonly record struct ClueWord(string Word, int Singer);

/// <summary>What came of a source that says who sings.</summary>
public enum CluesOutcome { Applied, NoSingers, OtherLyrics, NoPrints, TooFew, VoicesDisagree, AlreadyRight }

public sealed record CluesResult(CluesOutcome Outcome, IReadOnlyDictionary<int, int> Lines, int Changed);

/// <summary>
/// Sources that say who sings each part of a duet: a karaoke file with two singers, or lyrics with their names. They are
/// clues, not orders: the split of the detector is the starting point, a source is only believed when the two groups of
/// lines it makes also sound like two voices, and a line only changes when the voice agrees with it
/// (docs/PLAN-duetos-fuentes.md, with the measures the limits come from).
/// </summary>
public static class SingerClues
{
    private const int Needed = 3;
    private const double AgreeAtLeast = 0.85, ApartAtLeast = 0.1, LineLeast = 0.05, FillLeast = 0.15, ChangesAtLeast = 0.15;
    /// <summary>With fewer words in common than this it is another song or another version.</summary>
    private const double SameLyrics = 0.5;
    /// <summary>The same for a source nobody has looked at.</summary>
    public const double SameLyricsFound = 0.7;
    internal const int MostWords = 4000;

    // ── reading the sources ──

    /// <summary>The words of a karaoke file with two singers, in the order they are sung; what both sing at once comes once.</summary>
    public static List<ClueWord> FromUltraStar(UltraStarSong song)
    {
        if (!song.IsDuet) return [];
        var words = new List<(double Beat, StringBuilder Text, int Singer)>();
        foreach (var line in song.Lines)
        {
            bool open = false;
            foreach (var n in line.Notes)
            {
                var t = n.Text.Trim();
                if (t is "~" or "-") continue;
                if (!open || n.Text.StartsWith(' ')) words.Add((n.Beat, new StringBuilder(t), Math.Min(line.Player, 3)));
                else words[^1].Text.Append(t);
                open = !n.Text.EndsWith(' ');
            }
        }
        var result = new List<(double Beat, string Word, int Singer)>();
        foreach (var (beat, text, singer) in words.OrderBy(w => w.Beat))
        {
            var w = Norm(text.ToString());
            if (w.Length == 0) continue;
            int twin = -1;
            for (int i = result.Count - 1; i >= Math.Max(0, result.Count - 12) && twin < 0; i--)
                if (result[i].Word == w && Math.Abs(result[i].Beat - beat) <= 6 && result[i].Singer != singer) twin = i;
            if (twin >= 0) result[twin] = result[twin] with { Singer = 3 };
            else result.Add((beat, w, singer));
        }
        return result.Select(r => new ClueWord(r.Word, r.Singer)).ToList();
    }

    /// <summary>
    /// The words of some lyrics that name the singers: «[Verse 1: Ana]», «Ana: …», the name alone on a line, or V1: / V2:.
    /// Words in ( ) say nothing: lyrics sites use them for the backing vocals.
    /// </summary>
    public static List<ClueWord> FromText(string text, string artist = "")
    {
        var raw = LooseNames(text ?? "", artist).Replace("\r\n", "\n");
        var headers = raw.Split('\n').Select(l => LyricsCheck.IsHeader(l.Trim())).ToList();
        var (named, singers, changes) = LyricsVoices.ApplyWebSingers(raw);
        // the headers it understood stay in the text
        foreach (var c in changes) if (!c.From.EndsWith(':')) headers[c.Line] = true;
        var words = new List<ClueWord>();
        foreach (var line in LyricsVoices.Parse(named))
        {
            if (headers[line.SourceLine]) continue;
            foreach (var w in line.Words)
                if (Norm(w.Text) is { Length: > 0 } n)
                    words.Add(new(n, w.Part == LyricPart.Backing ? 0 : w.Part == LyricPart.Both ? 3 : line.Singer is 1 or 2 ? line.Singer.Value : 0));
        }
        if (words.Count > MostWords) words.RemoveRange(MostWords, words.Count - MostWords);     // a whole page was pasted
        return words.Any(w => w.Singer == 1) && words.Any(w => w.Singer == 2) ? words : [];
    }

    private static readonly Regex Name = new(@"^\p{Lu}[\p{L}\p{M}'’.\-]*(?: (?:\p{Lu}[\p{L}\p{M}'’.\-]*|de|la|del|y)){0,3}$", RegexOptions.CultureInvariant);
    private static readonly Regex Joined = new(@"\s*(?:,|&|\+|/|\b[Aa]nd\b|\b[Yy]\b|\b[Cc]on\b|\b[Ww]ith\b)\s*", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Everyone = new(StringComparer.OrdinalIgnoreCase)
        { "both", "all", "todos", "todas", "ambos", "ambas", "juntos", "juntas", "together" };

    /// <summary>
    /// «Ana» alone on a line (as the pages of musicals do) becomes a header with that name. Only when two different names
    /// do it, and they come more than once, are marked as a header or are in the artist: a word of the lyrics is not a singer.
    /// </summary>
    internal static string LooseNames(string text, string artist)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var found = new Dictionary<int, List<string>>();
        var times = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var opening = new HashSet<string>(StringComparer.OrdinalIgnoreCase);     // over a block of lyrics
        for (int i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            var bare = t.Trim('[', ']', '(', ')', '*', ' ').TrimEnd(':').Trim();
            if (bare.Length is < 2 or > 60 || LyricsCheck.IsHeader("[" + bare + "]")) continue;
            var names = Joined.Split(bare).Where(n => n.Length > 0).ToList();
            if (names.Count == 0 || names.Any(n => !Name.IsMatch(n) && !Everyone.Contains(n))) continue;
            found[i] = names;
            bool marked = bare.Length < t.Length || bare.Length > 2 && bare == bare.ToUpperInvariant();
            bool opens = (i == 0 || lines[i - 1].Trim().Length == 0) && i + 1 < lines.Length && lines[i + 1].Trim().Length > 0;
            foreach (var n in names)
            {
                if (opens) opening.Add(n);
                times[n] = times.GetValueOrDefault(n) + 1;
                if (marked || artist.Contains(n, StringComparison.OrdinalIgnoreCase)) sure.Add(n);
            }
        }
        var singers = times.Where(kv => !Everyone.Contains(kv.Key) && (kv.Value >= 2 || sure.Contains(kv.Key))).Select(kv => kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (singers.Count == 1) singers.UnionWith(times.Keys.Where(n => opening.Contains(n) && !Everyone.Contains(n)));   // a guest who sings one part
        if (singers.Count < 2) return text;
        foreach (var (i, names) in found)
            if (names.All(n => singers.Contains(n) || Everyone.Contains(n))) lines[i] = $"[Verse: {string.Join(" & ", names)}]";
        return string.Join('\n', lines);
    }

    // ── from the words of the source to the lines of the song ──

    /// <summary>Line → who sings it according to the source; the lines it does not cover or splits between singers are left out.</summary>
    /// <param name="lines">The lines of the song in the order they are sung.</param>
    /// <param name="common">Share of the song's words that the source has too, in the same order.</param>
    public static Dictionary<int, int> ByLine(IReadOnlyList<ClueWord> clues, IReadOnlyList<(int Line, string Text)> lines, out double common)
    {
        var words = lines.SelectMany(l => l.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => (l.Line, Word: Norm(w))).Where(w => w.Word.Length > 0)).ToList();
        var who = Match(words.Select(w => w.Word).ToList(), clues.Select(c => c.Word).ToList());
        common = words.Count == 0 ? 0 : who.Count(x => x >= 0) / (double)words.Count;
        var result = new Dictionary<int, int>();
        foreach (var g in words.Select((w, i) => (w.Line, Clue: who[i])).GroupBy(w => w.Line))
        {
            if (g.Count(w => w.Clue >= 0) * 2 < g.Count()) continue;
            var said = g.Where(w => w.Clue >= 0).Select(w => clues[w.Clue].Singer).Where(s => s > 0).ToList();
            foreach (var s in said.GroupBy(s => s)) if (s.Count() >= 0.8 * said.Count) result[g.Key] = s.Key;
        }
        return result;
    }

    /// <summary>For every word of <paramref name="a"/>, the word of <paramref name="b"/> it goes with (−1: none), both in order; runs win over loose words.</summary>
    internal static int[] Match(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        // best[i, j]: the words from i and j on; run[i, j]: the same when i and j go together
        int n = a.Count, m = b.Count;
        var best = new int[n + 1, m + 1];
        var run = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
            {
                run[i, j] = a[i] == b[j] ? 2 + Math.Max(best[i + 1, j + 1], run[i + 1, j + 1] > 0 ? run[i + 1, j + 1] + 1 : 0) : 0;
                best[i, j] = Math.Max(run[i, j], Math.Max(best[i + 1, j], best[i, j + 1]));
            }
        var with = new int[n];
        Array.Fill(with, -1);
        bool going = false;
        for (int i = 0, j = 0; i < n && j < m;)
        {
            if (run[i, j] > 0 && (going || run[i, j] == best[i, j]))
            {
                with[i] = j;
                going = run[i + 1, j + 1] > 0 && run[i + 1, j + 1] + 1 >= best[i + 1, j + 1];
                i++; j++;
            }
            else { going = false; if (best[i + 1, j] >= best[i, j + 1]) i++; else j++; }
        }
        return with;
    }

    internal static string Norm(string word)
    {
        var sb = new StringBuilder();
        foreach (var c in word.Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    // ── against the voices ──

    /// <param name="detected">Line → 1, 2 or 3 (both), as the detector left it.</param>
    /// <param name="fixedLines">What the user says: never changed.</param>
    /// <param name="clues">Line → who sings it according to the source.</param>
    /// <param name="prints">Line → voice-print.</param>
    /// <param name="longEnough">The line holds enough voice to tell who sings it.</param>
    public static CluesResult Apply(IReadOnlyDictionary<int, int> detected, IReadOnlyDictionary<int, int> fixedLines,
                                    IReadOnlyDictionary<int, int> clues, IReadOnlyDictionary<int, float[]> prints, Func<int, bool> longEnough)
    {
        var lines = new Dictionary<int, int>(detected);
        foreach (var (l, s) in fixedLines) lines[l] = s;
        CluesResult Keep(CluesOutcome why) => new(why, lines, 0);
        if (prints.Count == 0) return Keep(CluesOutcome.NoPrints);

        // the source's first singer is A or B: as the user's lines say, else as most of the detector's
        var said = clues;
        int Same(IReadOnlyDictionary<int, int> than) => clues.Where(c => c.Value is 1 or 2 && than.GetValueOrDefault(c.Key) is 1 or 2)
            .Sum(c => c.Value == than[c.Key] ? 1 : -1);
        int side = Same(fixedLines);
        if (side == 0) side = Same(detected);
        if (side < 0) said = clues.ToDictionary(c => c.Key, c => c.Value is 1 or 2 ? 3 - c.Value : c.Value);

        var unit = prints.ToDictionary(p => p.Key, p => SingerSamples.Unit(p.Value));
        var of = new[] { 1, 2 }.ToDictionary(k => k, k => said.Where(c => c.Value == k && unit.ContainsKey(c.Key) && longEnough(c.Key)).Select(c => c.Key).ToHashSet());
        if (of[1].Count < Needed || of[2].Count < Needed) return Keep(CluesOutcome.TooFew);
        var sum = of.ToDictionary(kv => kv.Key, kv => SingerSamples.Sum(kv.Value, unit));
        // > 0: it sounds like the first group, < 0: like the second; a line is not compared with itself
        double Lean(int line)
        {
            double Like(int k)
            {
                var c = of[k].Contains(line) ? sum[k].Zip(unit[line], (x, y) => x - y).ToArray() : sum[k];
                return SingerSamples.Dot(unit[line], c) / (Math.Sqrt(SingerSamples.Dot(c, c)) + 1e-9);
            }
            return Like(1) - Like(2);
        }
        var lean = unit.Keys.ToDictionary(l => l, Lean);
        double agree = (of[1].Count(l => lean[l] > 0) / (double)of[1].Count + of[2].Count(l => lean[l] <= 0) / (double)of[2].Count) / 2;
        var apart = of[1].Select(l => lean[l]).Concat(of[2].Select(l => -lean[l])).Order().ToList();
        double median = (apart[(apart.Count - 1) / 2] + apart[apart.Count / 2]) / 2;
        if (agree < AgreeAtLeast || median < ApartAtLeast) return Keep(CluesOutcome.VoicesDisagree);

        var open = unit.Keys.Where(l => detected.GetValueOrDefault(l, 1) != 3).ToList();
        var told = open.Where(l => said.GetValueOrDefault(l) is 1 or 2 && said[l] != detected.GetValueOrDefault(l, 1)
                                   && (said[l] == 1 ? lean[l] : -lean[l]) >= LineLeast).ToList();
        if (told.Count < ChangesAtLeast * Math.Max(1, open.Count)) return Keep(CluesOutcome.AlreadyRight);
        int changed = 0;
        void Set(int line, int singer)
        {
            if (fixedLines.ContainsKey(line)) return;
            lines[line] = singer;
            changed++;
        }
        foreach (var l in told) Set(l, said[l]);
        // the lines the source does not have, by the voice alone
        foreach (var l in open.Where(l => !said.ContainsKey(l) && Math.Abs(lean[l]) >= FillLeast))
            if ((lean[l] > 0 ? 1 : 2) is var s && s != detected.GetValueOrDefault(l, 1)) Set(l, s);
        return new(CluesOutcome.Applied, lines, changed);
    }

    /// <summary>The source has the words of this song.</summary>
    public static bool IsSameLyrics(double common) => common >= SameLyrics;
}
