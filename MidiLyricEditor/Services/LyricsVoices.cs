using System.Text.RegularExpressions;

namespace MidiLyricEditor.Services;

/// <summary>Who sings a word, from the marks of the lyrics (same meaning as parse_lyrics in tools/vocalai/vocalai.py).</summary>
public enum LyricPart
{
    /// <summary>Plain words: the main voice (or the singer of the line in a duet).</summary>
    Lead,
    /// <summary>(texto): coros / the other singer, never the main voice.</summary>
    Backing,
    /// <summary>[texto] or a «V1+V2:» line: both at once, each with its own note.</summary>
    Both,
    /// <summary>{texto}: the second voice sings this over the main one.</summary>
    Over,
    /// <summary>{3: texto} or &lt;texto&gt;: the third voice over the others.</summary>
    Over3,
}

public sealed record LyricWord(string Text, LyricPart Part);

/// <summary>One sung line: <see cref="SourceLine"/> is the 0-based line of the text; <see cref="Singer"/> 1 / 2 / 3 from «V1:» / «V2:» / «A:»…</summary>
public sealed record LyricLine(int SourceLine, int? Singer, bool BothLine, IReadOnlyList<LyricWord> Words);

/// <summary>A singer name found in the section headers of a lyrics site and the voice it got.</summary>
public sealed record WebSinger(string Name, int Voice);

public static class LyricsVoices
{
    private static readonly Regex BothPrefix = new(@"^(?:V?([123])\s*\+\s*V?[123]|([AB])\s*\+\s*[AB])\s*:\s*", RegexOptions.IgnoreCase);
    private static readonly Regex OnePrefix = new(@"^(?:V?([123])|([AB]))\s*:\s*", RegexOptions.IgnoreCase);

    /// <summary>The lines and words of the lyrics with who sings each word; empty lines and «//» lines are left out.</summary>
    public static List<LyricLine> Parse(string text)
    {
        var lines = new List<LyricLine>();
        var raw = (text ?? "").Replace("\r\n", "\n").Split('\n');
        for (int li = 0; li < raw.Length; li++)
        {
            var line = raw[li].Trim();
            if (line.Length == 0 || line.StartsWith("//")) continue;
            int? singer = null;
            bool bothLine = false;
            var m = BothPrefix.Match(line);
            if (m.Success)
            {
                bothLine = true;
                line = line[m.Length..];
            }
            else
            {
                m = OnePrefix.Match(line);
                if (m.Success)
                {
                    singer = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : m.Groups[2].Value.ToUpperInvariant() == "A" ? 1 : 2;
                    line = line[m.Length..];
                }
            }

            var words = new List<LyricWord>();
            var stack = new List<LyricPart>();
            foreach (var t in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var tok = t;
                if (tok is "+" or "#" or "^") continue;
                while (tok.Length > 0 && "([{<".Contains(tok[0]))
                {
                    char c = tok[0];
                    tok = tok[1..];
                    if (c == '(') stack.Add(LyricPart.Backing);
                    else if (c == '[') stack.Add(LyricPart.Both);
                    else if (c == '<') stack.Add(LyricPart.Over3);
                    else
                    {
                        var ctx = LyricPart.Over;
                        if (tok.StartsWith("3:")) { tok = tok[2..]; ctx = LyricPart.Over3; }
                        else if (tok.StartsWith("2:")) tok = tok[2..];
                        stack.Add(ctx);
                    }
                }
                if (tok is "3:" or "2:")              // «{3: texto}» written with a space
                {
                    if (stack.Count > 0 && tok == "3:") stack[^1] = LyricPart.Over3;
                    continue;
                }
                int closes = 0;
                while (tok.Length > 0 && ")]}>".Contains(tok[^1])) { tok = tok[..^1]; closes++; }
                if (tok.Length > 0)
                    words.Add(new(tok, stack.Count > 0 ? stack[^1] : bothLine ? LyricPart.Both : LyricPart.Lead));
                for (int k = 0; k < closes && stack.Count > 0; k++) stack.RemoveAt(stack.Count - 1);
            }
            if (words.Count > 0) lines.Add(new(li, singer, bothLine, words));
        }
        return lines;
    }

    // ── section headers of lyrics sites: «[Verse 1: Ana]», «[Chorus: Ana & Luis]» ──

    private static readonly Regex SectionWithSingers = new(
        @"^\s*[\[\(\{]\s*(?<sec>[^\]\)\}:]*?)\s*:\s*(?<who>[^\]\)\}]+?)\s*[\]\)\}]\s*$", RegexOptions.CultureInvariant);

    private static readonly Regex NameSplit = new(@"\s*(?:,|&|\+|/|\band\b|\by\b|\bwith\b|\bcon\b|\bfeat\.?|\bft\.?|\bx\b)\s*", RegexOptions.IgnoreCase);

    private static readonly HashSet<string> Everyone = new(StringComparer.OrdinalIgnoreCase)
    {
        "both", "all", "todos", "ambos", "ambas", "todas", "together", "juntos", "juntas", "everyone", "everybody", "tutti",
    };

    // «Ana:» at the start of a line, the way some sites mark duets
    private static readonly Regex NamePrefix = new(@"^\s*(?<name>\p{Lu}[\p{L}'.]*(?:\s+\p{Lu}[\p{L}'.]*){0,2})\s*:\s+(?=\S)", RegexOptions.CultureInvariant);

    private static IEnumerable<string> Names(string who) =>
        NameSplit.Split(Regex.Replace(who, @"\([^)]*\)", " "))    // «Ana (Luis)»: Luis only does backing vocals there
            .Select(n => n.Trim().Trim('*', '"', '«', '»'))
            .Where(n => n.Length > 0);

    /// <summary>
    /// When the section headers name two (or more) singers, every line of a section gets «V1:», «V2:» or
    /// «V1+V2:» (first singer named = A = V1, second = B = V2) — the headers are then removed by the
    /// fixer as usual. Also «Ana: texto» line prefixes when two names take turns that way. Returns the
    /// singers it used; with a single singer (or none) the text comes back as it was.
    /// </summary>
    public static (string Text, IReadOnlyList<WebSinger> Singers, List<LyricFix> Changes) ApplyWebSingers(string text)
    {
        text ??= "";
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var changes = new List<LyricFix>();

        // 1) headers with names
        var order = new List<string>();
        var heads = new Dictionary<int, List<string>>();
        for (int i = 0; i < lines.Length; i++)
        {
            var m = SectionWithSingers.Match(lines[i]);
            if (!m.Success || !LyricsCheck.IsHeader(lines[i].Trim()) && !LooksLikeSection(m.Groups["sec"].Value)) continue;
            var names = Names(m.Groups["who"].Value).ToList();
            if (names.Count == 0) continue;
            heads[i] = names;
            foreach (var n in names)
                if (!Everyone.Contains(n) && !order.Contains(n, StringComparer.OrdinalIgnoreCase)) order.Add(n);
        }

        // 2) or «Ana:» prefixes
        var prefixed = new Dictionary<int, (string Name, int Len)>();
        if (order.Count < 2)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < lines.Length; i++)
            {
                var m = NamePrefix.Match(lines[i]);
                if (!m.Success || OnePrefix.IsMatch(lines[i].Trim()) || BothPrefix.IsMatch(lines[i].Trim())) continue;
                var name = m.Groups["name"].Value;
                prefixed[i] = (name, m.Length);
                counts[name] = counts.GetValueOrDefault(name) + 1;
            }
            var real = counts.Where(kv => kv.Value >= 2 || Everyone.Contains(kv.Key)).Select(kv => kv.Key).ToList();
            if (real.Count(n => !Everyone.Contains(n)) >= 2)
            {
                order = prefixed.OrderBy(kv => kv.Key).Select(kv => kv.Value.Name)
                    .Where(n => real.Contains(n, StringComparer.OrdinalIgnoreCase) && !Everyone.Contains(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                heads.Clear();
            }
            else prefixed.Clear();
        }
        else prefixed.Clear();

        if (order.Count < 2) return (text, [], changes);

        var singers = order.Select((n, i) => new WebSinger(n, i == 0 ? 1 : i == 1 ? 2 : 3)).ToList();
        int VoiceOf(string n) => singers.FirstOrDefault(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase))?.Voice ?? 0;
        string? PrefixFor(IEnumerable<string> names)
        {
            var list = names.ToList();
            if (list.Any(n => Everyone.Contains(n))) return "V1+V2: ";
            var v = list.Select(VoiceOf).Where(x => x is 1 or 2).Distinct().OrderBy(x => x).ToList();
            return v.Count switch { 0 => null, 1 => $"V{v[0]}: ", _ => "V1+V2: " };
        }

        if (prefixed.Count > 0)
        {
            foreach (var (i, (name, len)) in prefixed)
            {
                var p = PrefixFor([name]);
                if (p is null) continue;
                var old = lines[i];
                lines[i] = p + old[len..].TrimStart();
                changes.Add(new(i, name + ":", p.Trim()));
            }
        }
        else
        {
            string? current = null;
            for (int i = 0; i < lines.Length; i++)
            {
                var t = lines[i].Trim();
                if (heads.TryGetValue(i, out var names))
                {
                    current = PrefixFor(names);
                    changes.Add(new(i, t, current is null ? "" : $"{string.Join(" + ", names)} → {current.Trim()}"));
                    continue;
                }
                if (LyricsCheck.IsHeader(t)) { current = null; continue; }   // «[Chorus]» with no names: nobody in particular
                if (current is null || t.Length == 0 || t.StartsWith("//") || OnePrefix.IsMatch(t) || BothPrefix.IsMatch(t)) continue;
                var lead = lines[i].Length - lines[i].TrimStart().Length;
                lines[i] = lines[i][..lead] + current + lines[i][lead..];
            }
        }
        return (string.Join(nl, lines), singers, changes);
    }

    private static bool LooksLikeSection(string sec) =>
        LyricsCheck.IsHeader("[" + sec + "]");
}
