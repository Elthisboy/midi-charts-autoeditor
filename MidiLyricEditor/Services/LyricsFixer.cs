using System.Text;
using System.Text.RegularExpressions;

namespace MidiLyricEditor.Services;

/// <summary>One change made by <see cref="LyricsFixer"/>: <see cref="Line"/> is the 0-based line of the original text.</summary>
public sealed record LyricFix(int Line, string From, string To)
{
    public string Label => To.Length == 0 ? L.F($"Línea {Line + 1}: quitado «{From}»") : L.F($"Línea {Line + 1}: «{From}» → «{To}»");
}

public sealed record LyricsFixResult(string Text, IReadOnlyList<LyricFix> Changes)
{
    public bool Changed => Changes.Count > 0;
    /// <summary>The singers named in the section headers («[Verse 1: Ana]»), when there were two or more: a duet.</summary>
    public IReadOnlyList<WebSinger> Singers { get; init; } = [];
}

/// <summary>
/// Rewrites a pasted lyrics text the way it is sung, so every syllable gets its note: numbers become words
/// in the language of the song («21 años» → «veintiún años», «1999» → «nineteen ninety nine»), with
/// ordinals, years, decades, times, percentages and money; chat spellings («2nite», «xq»), a lone «&amp;»,
/// typographic apostrophes and doubled spaces; and (optionally) the section headers and «x2» marks.
/// </summary>
public static class LyricsFixer
{
    public static LyricsFixResult Fix(string text, string lang, bool stripHeaders = true)
    {
        text ??= "";
        bool es = lang == "es";
        var changes = new List<LyricFix>();
        IReadOnlyList<WebSinger> singers = [];
        if (stripHeaders)
        {
            // «[Verse 1: Ana]» / «[Chorus: Ana & Luis]»: the names say who sings each part → V1: / V2: / V1+V2:
            var web = LyricsVoices.ApplyWebSingers(text);
            text = web.Text;
            singers = web.Singers;
            changes.AddRange(web.Changes);
        }
        var reported = changes.Select(c => c.Line).ToHashSet();
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n").Split('\n');
        bool cap = LinesCapitalised(lines);

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("//")) continue;
            if (stripHeaders && LyricsCheck.IsHeader(line.Trim())) continue;   // removed below, no point fixing it
            lines[i] = FixLine(line, es, cap, i, changes);
        }

        var result = string.Join(nl, lines);
        if (stripHeaders)
        {
            for (int i = 0; i < lines.Length; i++)
            {
                var t = lines[i].Trim();
                if (t.Length > 0 && !t.StartsWith("//") && LyricsCheck.IsHeader(t) && !reported.Contains(i)) changes.Add(new(i, t, ""));
            }
            var stripped = LyricsCheck.StripHeaders(result);
            if (stripped != result)
            {
                // the «x2» marks at the end of a line: report them too
                foreach (var (i, mark) in RepeatMarks(lines)) changes.Add(new(i, mark, ""));
                result = stripped;
            }
        }
        changes.Sort((a, b) => a.Line.CompareTo(b.Line));
        return new(result, changes) { Singers = singers };
    }

    private static IEnumerable<(int, string)> RepeatMarks(string[] lines)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t.Length == 0 || LyricsCheck.IsHeader(t)) continue;
            var m = RepeatMark.Match(t);
            if (m.Success) yield return (i, m.Value.Trim());
        }
    }

    private static readonly Regex RepeatMark = new(
        @"(?:[\(\[]\s*(?:[x×]\s*\d+|\d+\s*[x×]|bis|repetir|repeat)\s*[\)\]]|(?:^|\s)(?:[x×]\s?\d+|\d+[x×]))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // ── one line ──────────────────────────────────────────────────────

    // the alternatives are tried left to right at each position: the longer forms first
    private static readonly Regex Token = new(
        @"(?<time>(?<![\w:])(?<h>\d{1,2}):(?<mm>\d{2})(?![\w:]))" +
        @"|(?<slash>(?<![\w/])(?<a>\d{1,3})/(?<b>\d{1,3})(?![\w/]))" +
        @"|(?<money>(?<cur>[$€£])\s?(?<mv>\d[\d.,]*\d|\d))" +
        @"|(?<pct>(?<![\w])(?<pv>\d[\d.,]*\d|\d)\s?%)" +
        @"|(?<decade>(?<![\w'’])['’]?(?<dv>(?:1[0-9]|20)?\d0)['’]?s\b)" +
        @"|(?<ordEn>(?<![\w])(?<oe>\d+)(?<suf>st|nd|rd|th)\b)" +
        @"|(?<ordEs>(?<![\w])(?<os>\d+)(?<sufEs>[ºª°]|\.[ºª]|er|ro|ra|do|da|to|ta|vo|va|no|na|mo|ma)(?![\p{L}\d]))" +
        // not «{3: texto}» (a voice mark)
        @"|(?<num>(?<![\w.,])(?<int>\d{1,3}(?:[.,]\d{3})+|\d+)(?:(?<dsep>[.,])(?<dec>\d+))?(?![\w]|[.,]\d|\s*:))" +
        @"|(?<word>(?<![\w'])[\p{L}\d]*\d[\p{L}\d]*(?![\w']))" +
        @"|(?<amp>(?<=^|\s)&(?=\s|$))" +
        @"|(?<chat>(?<![\w'])(?:xq|pq|xfa|xa|tmb|tb|q|k|x)(?=\s+\p{L})(?![\w']))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // «V1:», «V1+V2:», «A:» at the start of a line say who sings it: they are not lyrics
    private static readonly Regex VoicePrefix = new(@"^\s*(?:V?[123]\s*\+\s*V?[123]|[AB]\s*\+\s*[AB]|V?[123]|[AB])\s*:\s*", RegexOptions.IgnoreCase);

    private static string FixLine(string line, bool es, bool capLines, int index, List<LyricFix> changes)
    {
        var prefix = VoicePrefix.Match(line);
        if (prefix.Success && prefix.Length > 0)
            return line[..prefix.Length] + FixLine(line[prefix.Length..], es, capLines, index, changes);

        // typographic apostrophes: the syllabifier and the engine know «don't», not «don’t»
        var s = line.Replace('’', '\'').Replace('‘', '\'').Replace('`', '\'');
        if (s != line && s.Contains('\''))
        {
            foreach (Match m in Regex.Matches(line, @"[\p{L}]*[’‘`][\p{L}]*"))
                if (m.Value.Length > 1) changes.Add(new(index, m.Value, m.Value.Replace('’', '\'').Replace('‘', '\'').Replace('`', '\'')));
        }

        var sb = new StringBuilder();
        int last = 0;
        foreach (Match m in Token.Matches(s))
        {
            var rep = Replace(m, s, es);
            if (rep is null || rep == m.Value) continue;
            // a line that starts with the number keeps its capital
            if (s[..m.Index].Trim().Length == 0 && rep.Length > 0 && capLines)
                rep = char.ToUpper(rep[0]) + rep[1..];
            else if (m.Value.Length > 0 && char.IsLetter(m.Value[0]) && char.IsUpper(m.Value[0]))
                rep = char.ToUpper(rep[0]) + rep[1..];
            sb.Append(s, last, m.Index - last).Append(rep);
            last = m.Index + m.Length;
            changes.Add(new(index, m.Value.Trim(), rep));
        }
        sb.Append(s, last, s.Length - last);
        var outLine = sb.ToString();

        // doubled spaces and tabs inside the line, spaces at the end
        var tidy = Regex.Replace(outLine, @"(?<=\S)[ \t]{2,}(?=\S)", " ").TrimEnd();
        return tidy;
    }

    // do the lines of this text start with a capital? (then a line that starts with «2» gets «Dos»)
    private static bool LinesCapitalised(string[] lines)
    {
        int up = 0, low = 0;
        foreach (var l in lines)
        {
            var t = VoicePrefix.Replace(l, "", 1).TrimStart('¿', '¡', '(', '[', '{', '"', '«', ' ', '\t');
            if (t.Length == 0 || !char.IsLetter(t[0])) continue;
            if (char.IsUpper(t[0])) up++; else low++;
        }
        return up > low;
    }

    private static string? Replace(Match m, string line, bool es)
    {
        var next = NextWord(line, m.Index + m.Length);
        if (m.Groups["time"].Success)
        {
            int h = int.Parse(m.Groups["h"].Value), mm = int.Parse(m.Groups["mm"].Value);
            if (h > 24 || mm > 59) return null;
            if (es)
            {
                var hs = Spanish(h, fem: true, apocope: false);
                return mm switch { 0 => hs, 15 => hs + " y cuarto", 30 => hs + " y media", _ => hs + " y " + Spanish(mm, false, false) };
            }
            var he = English(h);
            return mm switch { 0 => he + " o'clock", < 10 => he + " oh " + English(mm), _ => he + " " + English(mm) };
        }
        if (m.Groups["slash"].Success)    // «24/7», «9/11»
        {
            long a = long.Parse(m.Groups["a"].Value), b = long.Parse(m.Groups["b"].Value);
            return es ? Spanish(a, false, false) + " " + Spanish(b, false, false) : English(a) + " " + English(b);
        }
        if (m.Groups["money"].Success)
        {
            if (!TryParseAmount(m.Groups["mv"].Value, es, out var whole, out var dec)) return null;
            var cur = m.Groups["cur"].Value;
            bool one = whole == 1 && dec is null;
            string unit = es
                ? cur switch { "$" => one ? "dólar" : "dólares", "€" => one ? "euro" : "euros", _ => one ? "libra" : "libras" }
                : cur switch { "$" => one ? "dollar" : "dollars", "€" => one ? "euro" : "euros", _ => one ? "pound" : "pounds" };
            bool fem = cur == "£";
            var n = es ? Spanish(whole, fem, apocope: true) : English(whole);
            if (es && whole >= 1_000_000 && whole % 1_000_000 == 0) n += " de";
            var rest = dec is null ? "" : es ? " con " + Spanish(dec.Value, false, false) : " and " + English(dec.Value) + (dec == 1 ? " cent" : " cents");
            return n + " " + unit + rest;
        }
        if (m.Groups["pct"].Success)
        {
            if (!TryParseAmount(m.Groups["pv"].Value, es, out var whole, out var dec, decimals: true)) return null;
            var n = Amount(whole, dec, m.Groups["pv"].Value, es);
            return es ? n + " por ciento" : n + " percent";
        }
        if (m.Groups["decade"].Success)
        {
            var dv = m.Groups["dv"].Value;
            int d = int.Parse(dv);
            if (dv.Length == 2)
                return d == 0 ? null : es ? Spanish(d, false, false) : Plural(English(d));
            if (d < 1000) return null;
            return es ? Spanish(d, false, false) : d == 2000 ? "two thousands" : Plural(EnglishYear(d));
        }
        if (m.Groups["ordEn"].Success)
        {
            if (es) return null;
            var n = long.Parse(m.Groups["oe"].Value);
            return EnglishOrdinal(n);
        }
        if (m.Groups["ordEs"].Success)
        {
            if (!es) return null;
            var n = int.Parse(m.Groups["os"].Value);
            var suf = m.Groups["sufEs"].Value.TrimStart('.');
            bool fem = suf is "ª" or "ra" or "da" or "ta" or "va" or "na" or "ma" || (suf is "º" or "°" && IsFeminine(next));
            bool apoc = suf == "er" || (!fem && IsNounLike(next));
            return SpanishOrdinal(n, fem, apoc);
        }
        if (m.Groups["num"].Success)
        {
            var intPart = m.Groups["int"].Value;
            string? decPart = m.Groups["dec"].Success ? m.Groups["dec"].Value : null;
            var dsep = m.Groups["dsep"].Value;
            // «1.000» / «1,000» are thousands in both languages; «3.5» is decimal in English, «3,5» in Spanish
            var digits = Regex.Replace(intPart, @"[.,]", "");
            if (digits.Length > 12 || (digits.Length > 1 && digits[0] == '0' && intPart.IndexOfAny(['.', ',']) < 0))
                return DigitByDigit(digits + (decPart ?? ""), es);   // «007», a phone number
            long n = long.Parse(digits);
            string words;
            if (!es && decPart is null && digits.Length == 4 && intPart.Length == 4 && n >= 1100 && n <= 2099 && n % 1000 != 0)
                words = EnglishYear(n);
            else if (es)
                words = Spanish(n, IsFeminine(next), IsNounLike(next));
            else
                words = English(n);
            if (decPart is not null)
                words += es ? " coma " + DecimalsSpanish(decPart) : " point " + DigitByDigit(decPart, false);
            return words;
        }
        if (m.Groups["word"].Success)
        {
            var w = m.Value;
            return !es && ChatEn.TryGetValue(w.ToLowerInvariant(), out var r) ? r : null;
        }
        if (m.Groups["amp"].Success)
            return es ? (Regex.IsMatch(next, @"^(?:i|hi(?!e))", RegexOptions.IgnoreCase) ? "e" : "y") : "and";
        if (m.Groups["chat"].Success)
        {
            if (!es) return null;
            return m.Value.ToLowerInvariant() switch
            {
                "xq" or "pq" => "porque", "q" or "k" => "que", "tmb" or "tb" => "también", "x" => "por", "xa" => "para", "xfa" => "por favor", _ => null,
            };
        }
        return null;
    }

    private static string NextWord(string line, int from)
    {
        var m = Regex.Match(line[from..], @"^[\s\-]*([\p{L}']+)");
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
    }

    private static string Amount(long whole, long? dec, string raw, bool es)
    {
        var w = es ? Spanish(whole, false, false) : English(whole);
        if (dec is null) return w;
        var decDigits = Regex.Match(raw, @"[.,](\d{1,2})$").Groups[1].Value;
        return es ? w + " coma " + DecimalsSpanish(decDigits) : w + " point " + DigitByDigit(decDigits, false);
    }

    private static bool TryParseAmount(string raw, bool es, out long whole, out long? dec, bool decimals = true)
    {
        whole = 0; dec = null;
        var m = Regex.Match(raw, @"^(\d{1,3}(?:[.,]\d{3})+|\d+)(?:[.,](\d{1,2}))?$");
        if (!m.Success) return false;
        whole = long.Parse(Regex.Replace(m.Groups[1].Value, @"[.,]", ""));
        if (m.Groups[2].Success && decimals) dec = long.Parse(m.Groups[2].Value.PadRight(2, '0'));
        return whole < 1_000_000_000_000;
    }

    private static string DigitByDigit(string digits, bool es) =>
        string.Join(" ", digits.Where(char.IsDigit).Select(c => es ? Spanish(c - '0', false, false) : English(c - '0')));

    private static string DecimalsSpanish(string d) =>
        d.StartsWith('0') ? DigitByDigit(d, true) : Spanish(long.Parse(d), false, false);

    // ── chat spellings ────────────────────────────────────────────────

    private static readonly Dictionary<string, string> ChatEn = new()
    {
        ["2nite"] = "tonight", ["2night"] = "tonight", ["2day"] = "today", ["2morrow"] = "tomorrow", ["2moro"] = "tomorrow",
        ["2gether"] = "together", ["4ever"] = "forever", ["4get"] = "forget", ["4got"] = "forgot", ["b4"] = "before",
        ["gr8"] = "great", ["l8"] = "late", ["l8r"] = "later", ["w8"] = "wait", ["h8"] = "hate", ["m8"] = "mate",
        ["some1"] = "someone", ["any1"] = "anyone", ["every1"] = "everyone", ["no1"] = "no one",
    };

    // ── Spanish ───────────────────────────────────────────────────────

    private static readonly string[] EsUnits =
    [
        "cero", "uno", "dos", "tres", "cuatro", "cinco", "seis", "siete", "ocho", "nueve", "diez", "once", "doce", "trece",
        "catorce", "quince", "dieciséis", "diecisiete", "dieciocho", "diecinueve", "veinte", "veintiuno", "veintidós",
        "veintitrés", "veinticuatro", "veinticinco", "veintiséis", "veintisiete", "veintiocho", "veintinueve",
    ];
    private static readonly string[] EsTens = ["", "", "", "treinta", "cuarenta", "cincuenta", "sesenta", "setenta", "ochenta", "noventa"];
    private static readonly string[] EsHundreds =
        ["", "ciento", "doscientos", "trescientos", "cuatrocientos", "quinientos", "seiscientos", "setecientos", "ochocientos", "novecientos"];

    /// <summary>The number in Spanish words. <paramref name="fem"/>: «una», «doscientas»; <paramref name="apocope"/>: «un», «veintiún» before a noun.</summary>
    public static string Spanish(long n, bool fem, bool apocope)
    {
        if (n < 0) return "menos " + Spanish(-n, fem, apocope);
        if (n == 0) return "cero";
        var parts = new List<string>();
        long millions = n / 1_000_000, thousands = n / 1000 % 1000, rest = n % 1000;
        if (millions > 0)
        {
            if (millions >= 1_000_000) return DigitByDigit(n.ToString(), true);
            parts.Add(millions == 1 ? "un millón" : SpanishBelowMillion(millions, false, true) + " millones");
        }
        if (thousands > 0) parts.Add(thousands == 1 ? "mil" : Below1000Es(thousands, fem, apocope: true) + " mil");
        if (rest > 0) parts.Add(Below1000Es(rest, fem, apocope));
        return string.Join(" ", parts);
    }

    private static string SpanishBelowMillion(long n, bool fem, bool apocope)
    {
        long th = n / 1000, rest = n % 1000;
        var parts = new List<string>();
        if (th > 0) parts.Add(th == 1 ? "mil" : Below1000Es(th, fem, true) + " mil");
        if (rest > 0) parts.Add(Below1000Es(rest, fem, apocope));
        return string.Join(" ", parts);
    }

    private static string Below1000Es(long n, bool fem, bool apocope)
    {
        var parts = new List<string>();
        long h = n / 100, r = n % 100;
        if (h > 0)
        {
            var hw = h == 1 && r == 0 ? "cien" : EsHundreds[h];
            if (fem && h > 1) hw = hw.Replace("ientos", "ientas");
            parts.Add(hw);
        }
        if (r > 0)
        {
            string rw;
            if (r < 30) rw = EsUnits[r];
            else rw = EsTens[r / 10] + (r % 10 == 0 ? "" : " y " + EsUnits[r % 10]);
            if (r % 10 == 1 && r != 11)
            {
                // «uno» / «una» / «un», «veintiuno» / «veintiuna» / «veintiún»
                if (fem) rw = rw[..^1] + "a";
                else if (apocope) rw = r == 21 ? "veintiún" : rw[..^1];
            }
            parts.Add(rw);
        }
        return string.Join(" ", parts);
    }

    private static readonly string[] EsOrdinals =
        ["", "primero", "segundo", "tercero", "cuarto", "quinto", "sexto", "séptimo", "octavo", "noveno", "décimo"];

    private static string SpanishOrdinal(int n, bool fem, bool apocope)
    {
        if (n < 1 || n > 10) return Spanish(n, fem, apocope);
        var w = EsOrdinals[n];
        if (fem) return w[..^1] + "a";
        if (apocope && n is 1 or 3) return w[..^1];
        return w;
    }

    // words that join a number without being the thing counted: «el 1 de mayo», «2 y 3»
    private static readonly HashSet<string> NotNouns =
    [
        "de", "del", "y", "e", "o", "u", "a", "al", "en", "por", "con", "que", "para", "sin", "como", "más", "mas", "menos",
        "es", "son", "era", "fue", "solo", "sólo", "no", "ni", "pero", "si", "sí", "ya", "hasta", "desde",
        "entre", "contra", "sobre", "tras", "le", "lo", "la", "los", "las", "me", "te", "se", "nos", "les", "mi", "tu", "su",
    ];

    private static bool IsNounLike(string next) => next.Length > 0 && !NotNouns.Contains(next);

    private static readonly HashSet<string> MasculineA =
    [
        "día", "días", "dia", "dias", "mapa", "mapas", "problema", "problemas", "tema", "temas", "sistema", "sistemas",
        "planeta", "planetas", "poema", "poemas", "idioma", "idiomas", "programa", "programas", "clima", "drama", "dramas",
        "fantasma", "fantasmas", "papá", "papás", "sofá", "sofás", "cometa", "cometas", "poeta", "poetas", "profeta", "pijama",
    ];

    private static readonly HashSet<string> FeminineOther =
    [
        "vez", "veces", "noche", "noches", "mujer", "mujeres", "razón", "razones", "calle", "calles", "gente", "mano", "manos",
        "flor", "flores", "luz", "luces", "mente", "mentes", "muerte", "suerte", "tarde", "tardes", "nube", "nubes", "fuente",
        "llave", "llaves", "nave", "naves", "clase", "clases", "parte", "partes", "piel", "miel", "sal", "sed", "red", "redes",
        "voz", "voces", "paz", "cruz", "cruces", "nariz", "raíz", "raíces", "imagen", "imágenes", "orden", "órdenes", "lección",
        "canción", "canciones", "estación", "estaciones", "sangre", "carne", "leche", "torre", "torres", "costumbre",
    ];

    private static bool IsFeminine(string next)
    {
        if (next.Length == 0 || NotNouns.Contains(next)) return false;
        if (MasculineA.Contains(next)) return false;
        if (FeminineOther.Contains(next)) return true;
        return next.EndsWith('a') || next.EndsWith("as") || next.EndsWith("ción") || next.EndsWith("ciones")
            || next.EndsWith("dad") || next.EndsWith("dades") || next.EndsWith("tud") || next.EndsWith("tudes")
            || next.EndsWith("sión") || next.EndsWith("siones");
    }

    // ── English ───────────────────────────────────────────────────────

    private static readonly string[] EnUnits =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen",
        "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];
    private static readonly string[] EnTens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    /// <summary>The number in English words, without hyphens («twenty one»): a hyphen splits syllables in the lyrics.</summary>
    public static string English(long n)
    {
        if (n < 0) return "minus " + English(-n);
        if (n < 20) return EnUnits[n];
        var parts = new List<string>();
        (long, string)[] scales = [(1_000_000_000, "billion"), (1_000_000, "million"), (1000, "thousand")];
        foreach (var (size, name) in scales)
        {
            if (n >= size) { parts.Add(Below1000En(n / size) + " " + name); n %= size; }
        }
        if (n > 0)
        {
            if (parts.Count > 0 && n < 100) parts.Add("and");
            parts.Add(Below1000En(n));
        }
        return string.Join(" ", parts);
    }

    private static string Below1000En(long n)
    {
        var parts = new List<string>();
        if (n >= 100)
        {
            parts.Add(EnUnits[n / 100] + " hundred");
            n %= 100;
            if (n > 0) parts.Add("and");
        }
        if (n > 0) parts.Add(n < 20 ? EnUnits[n] : EnTens[n / 10] + (n % 10 == 0 ? "" : " " + EnUnits[n % 10]));
        return string.Join(" ", parts);
    }

    /// <summary>A year as it is said: «nineteen ninety nine», «nineteen oh five», «two thousand five», «twenty twenty».</summary>
    public static string EnglishYear(long y)
    {
        if (y > 2000 && y < 2010) return "two thousand " + English(y - 2000);
        if (y % 1000 == 0) return English(y);
        long hi = y / 100, lo = y % 100;
        if (lo == 0) return English(hi) + " hundred";
        return English(hi) + " " + (lo < 10 ? "oh " + English(lo) : English(lo));
    }

    private static readonly Dictionary<string, string> EnOrdinalWords = new()
    {
        ["one"] = "first", ["two"] = "second", ["three"] = "third", ["five"] = "fifth", ["eight"] = "eighth",
        ["nine"] = "ninth", ["twelve"] = "twelfth",
    };

    public static string EnglishOrdinal(long n)
    {
        var words = English(n);
        int sp = words.LastIndexOf(' ');
        var lastWord = words[(sp + 1)..];
        string ord = EnOrdinalWords.TryGetValue(lastWord, out var o) ? o
            : lastWord.EndsWith('y') ? lastWord[..^1] + "ieth"
            : lastWord + "th";
        return words[..(sp + 1)] + ord;
    }

    // «eighties», «nineteen nineties»
    private static string Plural(string words)
    {
        int sp = words.LastIndexOf(' ');
        var w = words[(sp + 1)..];
        var p = w.EndsWith('y') ? w[..^1] + "ies" : w.EndsWith('x') ? w + "es" : w + "s";
        return words[..(sp + 1)] + p;
    }
}
