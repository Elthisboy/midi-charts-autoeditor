using System.Text;
using System.Text.RegularExpressions;

namespace MidiLyricEditor.Services;

public enum LyricIssueKind { Header, Repeat, Marks, Long, Word }

/// <summary>Something in a pasted lyrics text that the generator would sing wrong. <see cref="Line"/> is the 0-based text line.</summary>
public sealed record LyricIssue(int Line, LyricIssueKind Kind, string Message)
{
    public string Label => L.F($"Línea {Line + 1}: {Message}");
}

/// <summary>
/// Checks the lyrics given to «Generar voz con IA» before the (slow) generation: section headers
/// copied from a lyrics site ([Coro], Verse 1:) that would be sung as words, «x2» repeats, marks
/// ( ) [ ] { } &lt; &gt; left open (the engine resets them at the end of each line), lines too long
/// for one phrase and words it cannot split into syllables. Also guesses the language.
/// </summary>
public static class LyricsCheck
{
    public const int LongSyllables = 24;

    private const string SectionWords =
        "coro|estribillo|pre-?coro|post-?coro|verso|estrofa|puente|intro|outro|final|solo|instrumental|interludio|" +
        "chorus|pre-?chorus|post-?chorus|verse|bridge|hook|refrain|interlude|breakdown|drop|rap|spoken|hablado";

    // "[Coro]", "[Verse 1: Artist]", "(Chorus x2)", "Estribillo:", "CORO 2", "Intro" — the whole line, nothing sung
    private static readonly Regex Header = new(
        $@"^\s*(?:[\[\(\{{<]\s*(?:{SectionWords})\b[^\]\)\}}>]*[\]\)\}}>]|(?:{SectionWords})(?:\s*\d+)?\s*(?:x\s*\d+)?\s*:?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "x2", "(x3)", "×2", "[Repetir]", "(bis)" — alone or at the end of a line
    private static readonly Regex Repeat = new(
        @"(?:[\(\[]\s*(?:[x×]\s*\d+|\d+\s*[x×]|bis|repetir|repeat)\s*[\)\]]|(?:^|\s)(?:[x×]\s?\d+|\d+[x×]))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Prefix = new(@"^\s*(?:V?[123]\s*\+\s*V?[123]|[AB]\s*\+\s*[AB]|V?[123]|[AB])\s*:\s*", RegexOptions.IgnoreCase);

    public static bool IsHeader(string line) => Header.IsMatch(line);

    public static List<LyricIssue> Check(string text, string lang = "en")
    {
        var issues = new List<LyricIssue>();
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
        var syl = lang == "es" ? SyllableLanguage.Spanish : SyllableLanguage.English;
        for (int i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].Trim();
            if (raw.Length == 0 || raw.StartsWith("//")) continue;
            if (IsHeader(raw))
            {
                issues.Add(new(i, LyricIssueKind.Header, L.F($"«{Short(raw)}» parece un encabezado de sección: se cantaría como letra. Bórralo (o pulsa «Arreglar letra»).")));
                continue;
            }
            if (Repeat.IsMatch(raw))
                issues.Add(new(i, LyricIssueKind.Repeat, L.T("marca de repetición («x2», «bis»): escribe la línea tantas veces como se canta.")));

            var body = Prefix.Replace(raw, "", 1);
            var marks = UnbalancedMarks(body);
            if (marks is not null) issues.Add(new(i, LyricIssueKind.Marks, marks));

            var plain = Regex.Replace(body, @"[\(\)\[\]\{\}<>]|\b[23]:", " ");
            int n;
            try { n = Syllabifier.Count(plain, syl); } catch { n = 0; }
            if (n > LongSyllables)
                issues.Add(new(i, LyricIssueKind.Long, L.F($"frase muy larga ({n} sílabas): en el juego se lee mejor partida en dos líneas.")));

            var odd = OddWord(plain);
            if (odd is not null) issues.Add(new(i, LyricIssueKind.Word, odd));
        }
        return issues;
    }

    /// <summary>Marks are per line in the engine: one left open covers the rest of the line, a stray closer is ignored.</summary>
    private static string? UnbalancedMarks(string line)
    {
        var stack = new Stack<char>();
        foreach (var c in line)
        {
            switch (c)
            {
                case '(' or '[' or '{' or '<': stack.Push(c); break;
                case ')' or ']' or '}' or '>':
                    char open = c switch { ')' => '(', ']' => '[', '}' => '{', _ => '<' };
                    if (stack.Count == 0) return L.F($"«{c}» cierra algo que no se abrió en esta línea (las marcas no pasan de una línea a otra).");
                    if (stack.Peek() != open) return L.F($"«{stack.Peek()}» se cierra con «{c}»: las marcas no cuadran.");
                    stack.Pop();
                    break;
            }
        }
        if (stack.Count > 0)
        {
            char o = stack.Peek();
            char close = o switch { '(' => ')', '[' => ']', '{' => '}', _ => '>' };
            return L.F($"falta cerrar «{o}» con «{close}»: la marca seguiría hasta el final de la línea.");
        }
        return null;
    }

    private static string? OddWord(string line)
    {
        foreach (var tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok is "+" or "#" or "^" or "-" or "&") continue;
            var w = tok.Trim(".,;:!?¡¿\"'«»“”‘’…—–".ToCharArray());
            if (w.Length == 0) continue;
            if (w.Any(char.IsDigit))
                return L.F($"«{Short(w)}» lleva cifras: escríbelo con letras como se canta (o pulsa «Arreglar letra»).");
            if (w.Contains("--") || w.StartsWith('-') || w.EndsWith('-'))
                return L.F($"«{Short(w)}»: guion suelto o doble; los guiones van entre sílabas («can-tan-do»).");
            if (w.Contains('-') && w.Split('-').Any(p => p.Length > 0 && !p.Any(IsVowel)))
                return L.F($"«{Short(w)}»: hay una sílaba sin vocal; revisa dónde van los guiones.");
            var letters = w.Replace("-", "").Replace("'", "");
            if (letters.Length >= 3 && !letters.Any(IsVowel) && letters.All(char.IsLetter) && !IsKnownNoVowel(letters))
                return L.F($"«{Short(w)}» no tiene vocales: ¿una sigla o una errata?");
            if (!w.Contains('-') && letters.Length > 18)
                return L.F($"«{Short(w)}» es muy larga: ¿faltan espacios?");
            if (w.IndexOfAny(['*', '/', '\\', '=', '_', '@', '$', '%']) >= 0)
                return L.F($"«{Short(w)}» lleva símbolos que no se cantan.");
        }
        return null;
    }

    private static bool IsKnownNoVowel(string w) => w.ToLowerInvariant() is "hmm" or "mmm" or "shh" or "psst" or "brr" or "grr" or "hmmm" or "mmmm" or "nth";

    private static bool IsVowel(char c) => "aeiouyáéíóúüàèìòùâêîôûäëïöAEIOUYÁÉÍÓÚÜÀÈÌÒÙ".IndexOf(c) >= 0;

    private static string Short(string s) => s.Length <= 40 ? s : s[..40] + "…";

    /// <summary>The text without the section-header lines (and with trailing «x2» marks dropped); blank lines stay.</summary>
    public static string StripHeaders(string text)
    {
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var keep = new List<string>();
        foreach (var l in lines)
        {
            if (IsHeader(l.Trim())) continue;
            var t = Repeat.IsMatch(l) ? Repeat.Replace(l, "").TrimEnd() : l;
            if (t.Trim().Length == 0 && l.Trim().Length > 0) continue;   // the line was only «x2»
            keep.Add(t);
        }
        // a header usually stood between two blank lines: do not leave runs of blanks behind
        var sb = new StringBuilder();
        int blanks = 0;
        foreach (var l in keep)
        {
            blanks = l.Trim().Length == 0 ? blanks + 1 : 0;
            if (blanks > 1) continue;
            sb.Append(l).Append(nl);
        }
        return sb.ToString().TrimStart('\r', '\n').TrimEnd() + (text.EndsWith('\n') ? nl : "");
    }

    private static readonly HashSet<string> SpanishWords =
    [
        "de", "la", "que", "el", "en", "y", "los", "se", "del", "las", "un", "por", "con", "no", "una", "su", "para", "es", "al",
        "lo", "como", "más", "mas", "pero", "sus", "le", "ya", "o", "porque", "muy", "sin", "sobre", "también", "me", "hasta",
        "donde", "quien", "desde", "nos", "mi", "tu", "te", "yo", "ti", "amor", "corazón", "vida", "quiero", "eres", "soy",
        "estoy", "cuando", "todo", "nada", "siempre", "nunca", "tus", "mis", "esta", "este", "voy", "hay", "sé", "qué", "cómo",
    ];

    private static readonly HashSet<string> EnglishWords =
    [
        "the", "and", "you", "i", "to", "a", "of", "it", "in", "my", "me", "is", "that", "your", "on", "for", "we", "be", "all",
        "do", "so", "but", "with", "love", "know", "just", "can", "what", "this", "don't", "i'm", "it's", "like", "baby", "oh",
        "are", "was", "when", "got", "get", "never", "want", "now", "one", "go", "heart", "night", "time", "feel", "she", "he",
    ];

    /// <summary>"es" / "en" from the common words of the text (and the Spanish letters), or null when it cannot tell.</summary>
    public static string? DetectLanguage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        int es = 0, en = 0;
        foreach (Match m in Regex.Matches(text.ToLowerInvariant(), @"[\p{L}']+"))
        {
            var w = m.Value;
            if (SpanishWords.Contains(w)) es++;
            if (EnglishWords.Contains(w)) en++;
            if (w.IndexOfAny(['ñ', 'á', 'é', 'í', 'ó', 'ú']) >= 0) es += 2;
        }
        es += 3 * text.Count(c => c is '¿' or '¡');
        if (es + en < 4) return null;
        if (es >= 1.5 * en) return "es";
        if (en >= 1.5 * es) return "en";
        return null;
    }
}
