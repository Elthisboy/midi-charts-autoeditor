using System.Text;

namespace MidiLyricEditor.Services;

/// <summary>
/// Splits text into singable syllables the way YARG / Clone Hero expect them:
/// every syllable but the last of a word ends with "-" (e.g. "ho-", "la").
///
/// Spanish words are split automatically with the standard orthographic rules
/// (diphthongs, hiatus, inseparable consonant clusters, digraphs). Any word that
/// already contains "-" is split exactly where the user put the hyphens, so manual
/// control (and other languages) always work: "beau-ti-ful".
/// Special charting tokens are passed through untouched: "+" (slide), "#"/"^"
/// suffixes (talky), "=" (hyphen shown in game), "$" etc.
/// </summary>
/// <summary>How a word is split when it carries no manual hyphens.</summary>
public enum SyllableLanguage { Manual, Spanish, English }

public static class Syllabifier
{
    private const string Vowels        = "aeiouáéíóúüAEIOUÁÉÍÓÚÜ";
    private const string StrongVowels  = "aeoáéóíúAEOÁÉÓÍÚ";   // accented weak vowels count as strong (hiatus)

    private static readonly HashSet<string> Inseparable =
    [
        "pr", "br", "tr", "dr", "cr", "gr", "fr", "kr",
        "pl", "bl", "cl", "gl", "fl", "kl",
        "ch", "ll", "rr",
    ];

    /// <summary>
    /// Splits free text into game syllables. Words are separated by whitespace; each word
    /// becomes one or more syllables, all but the last carrying a trailing "-".
    /// </summary>
    public static List<string> Split(string text, bool autoSpanish = true)
        => Split(text, autoSpanish ? SyllableLanguage.Spanish : SyllableLanguage.Manual);

    /// <summary>Number of syllables for a language.</summary>
    public static int Count(string text, SyllableLanguage lang) => Split(text, lang).Count;

    public static List<string> Split(string text, SyllableLanguage lang)
    {
        bool autoSpanish = lang != SyllableLanguage.Manual;   // the code below only asks «is it automatic?»
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        foreach (var rawWord in text.Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = rawWord;
            if (word == "+" || word == "#" || word == "^") { result.Add(word); continue; }

            // Manual hyphenation wins ("can-tan-do"). A trailing hyphen keeps the word open ("can-").
            if (word.Contains('-'))
            {
                var parts = word.Split('-');
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Length == 0) continue;
                    bool last = i == parts.Length - 1;
                    result.Add(last ? parts[i] : parts[i] + "-");
                }
                continue;
            }

            if (!autoSpanish) { result.Add(word); continue; }

            // Keep leading/trailing punctuation attached to first/last syllable.
            int start = 0, end = word.Length;
            while (start < end && !char.IsLetter(word[start])) start++;
            while (end > start && !char.IsLetter(word[end - 1]) && word[end - 1] != '#' && word[end - 1] != '^') end--;
            string lead = word[..start], core = word[start..end], trail = word[end..];
            if (core.Length == 0) { result.Add(word); continue; }

            var syl = lang == SyllableLanguage.English ? SplitEnglishWord(core) : SplitSpanishWord(core);
            for (int i = 0; i < syl.Count; i++)
            {
                bool last = i == syl.Count - 1;
                string s = (i == 0 ? lead : "") + syl[i] + (last ? trail : "-");
                result.Add(s);
            }
        }
        return result;
    }

    /// <summary>Number of syllables <see cref="Split"/> would produce.</summary>
    public static int Count(string text, bool autoSpanish = true) => Split(text, autoSpanish).Count;

    private const string EnglishVowels = "aeiouyAEIOUY";

    private static readonly HashSet<string> EnglishClusters =
    [
        "th", "ch", "sh", "ph", "wh", "gh", "ck", "ng", "qu", "kn", "wr",
        "bl", "br", "cl", "cr", "dr", "fl", "fr", "gl", "gr", "pl", "pr", "sc", "sk", "sl",
        "sm", "sn", "sp", "st", "sw", "tr", "tw", "dw", "thr", "str", "spr", "scr", "shr", "sch",
    ];

    /// <summary>
    /// English syllables, the way a charter would break them by hand: vowel groups are the nuclei,
    /// a lone consonant goes with the next syllable (o-pen), two consonants split unless they are a
    /// known cluster (moth-er, but a-fraid), a final silent «e» stays with the syllable before it
    /// (time = 1) and a final «-le» keeps its own (ta-ble). It is a good guess, not a dictionary:
    /// a manual hyphen always wins («beau-ti-ful»).
    /// </summary>
    public static List<string> SplitEnglishWord(string word)
    {
        var result = new List<string>();
        if (word.Length == 0) return result;
        string lower = word.ToLowerInvariant();

        bool IsV(int i) => i >= 0 && i < lower.Length && EnglishVowels.Contains(lower[i]);

        // vowel groups (nuclei); a 'y' only counts when it is not the first letter
        var nuclei = new List<(int start, int end)>();
        for (int i = 0; i < lower.Length; i++)
        {
            if (!IsV(i) || (lower[i] == 'y' && i == 0)) continue;
            int s = i;
            while (i + 1 < lower.Length && IsV(i + 1)) i++;
            nuclei.Add((s, i));
        }
        if (nuclei.Count <= 1) { result.Add(word); return result; }

        // silent final «e»: «time», «made» — join it to the syllable before
        var last = nuclei[^1];
        if (last.start == last.end && lower[last.start] == 'e' && last.end == lower.Length - 1 &&
            !(lower.Length >= 3 && lower[^2] == 'l' && !IsV(lower.Length - 3)))
            nuclei.RemoveAt(nuclei.Count - 1);
        if (nuclei.Count <= 1) { result.Add(word); return result; }

        int cutFrom = 0;
        for (int k = 0; k < nuclei.Count - 1; k++)
        {
            int cStart = nuclei[k].end + 1;
            int cEnd = nuclei[k + 1].start;          // exclusive
            int n = cEnd - cStart;
            int cut;
            if (n <= 0) cut = cEnd;                                              // vowels in hiatus: di-et
            else if (n == 1) cut = cStart;                                       // o-pen
            else
            {
                string pair = lower.Substring(cStart, Math.Min(2, n));
                string three = n >= 3 ? lower.Substring(cStart, 3) : "";
                if (three.Length == 3 && EnglishClusters.Contains(three)) cut = cStart;
                else if (EnglishClusters.Contains(pair)) cut = cStart;           // a-fraid, teach-er keeps «ch» whole
                else cut = cStart + 1;                                           // moth-er, win-ter
            }
            // «-le» at the end: ta-ble, lit-tle
            if (k == nuclei.Count - 2 && cEnd >= lower.Length - 2 && lower.EndsWith("le") && n >= 1)
                cut = Math.Max(cutFrom + 1, cEnd - 1);
            cut = Math.Clamp(cut, cutFrom + 1, word.Length - 1);
            result.Add(word[cutFrom..cut]);
            cutFrom = cut;
        }
        result.Add(word[cutFrom..]);

        // never leave a piece without a vowel: glue it to its neighbour
        for (int i = result.Count - 1; i >= 0; i--)
        {
            if (result[i].Any(c => EnglishVowels.Contains(c))) continue;
            if (i > 0) { result[i - 1] += result[i]; result.RemoveAt(i); }
            else if (result.Count > 1) { result[1] = result[0] + result[1]; result.RemoveAt(0); }
        }
        return result;
    }

    /// <summary>Spanish orthographic syllabification of a single word (letters only).</summary>
    public static List<string> SplitSpanishWord(string word)
    {
        var result = new List<string>();
        if (word.Length == 0) return result;

        // 1. Classify letters: V = vowel nucleus candidate, C = consonant.
        //    'y' is a vowel only at the end of a word (hoy, rey); 'u' in "gue/gui/que/qui" is silent.
        var isV = new bool[word.Length];
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            char lo = char.ToLowerInvariant(c);
            if (lo == 'y') { isV[i] = i == word.Length - 1; continue; }   // hoy, rey → vowel; yo, playa → consonant
            if (lo == 'u' && i > 0 && i + 1 < word.Length)
            {
                char p = char.ToLowerInvariant(word[i - 1]), n = char.ToLowerInvariant(word[i + 1]);
                if ((p == 'g' || p == 'q') && (n == 'e' || n == 'i' || n == 'é' || n == 'í')) { isV[i] = false; continue; }
            }
            isV[i] = IsVowelChar(c);
        }

        // 2. Find vowel nuclei (group adjacent vowels that form diphthongs/triphthongs).
        var nuclei = new List<(int start, int end)>();   // inclusive indices
        int idx = 0;
        while (idx < word.Length)
        {
            if (!isV[idx]) { idx++; continue; }
            int s = idx;
            while (idx + 1 < word.Length && isV[idx + 1] && Joins(word[idx], word[idx + 1])) idx++;
            nuclei.Add((s, idx));
            idx++;
        }
        if (nuclei.Count <= 1) { result.Add(word); return result; }

        // 3. Split the consonants between consecutive nuclei.
        int sylStart = 0;
        for (int k = 0; k < nuclei.Count - 1; k++)
        {
            int cStart = nuclei[k].end + 1;
            int cEnd   = nuclei[k + 1].start;          // exclusive
            int n = cEnd - cStart;
            int cut;                                   // index where the next syllable begins
            if (n == 0)      cut = cEnd;               // hiatus: a|e
            else if (n == 1) cut = cStart;             // V|CV
            else if (n == 2) cut = IsInseparable(word, cStart) ? cStart : cStart + 1;
            else if (n == 3) cut = IsInseparable(word, cStart + 1) ? cStart + 1 : cStart + 2;
            else             cut = cStart + 2;         // VCC|CCV (cons-truir)
            result.Add(word[sylStart..cut]);
            sylStart = cut;
        }
        result.Add(word[sylStart..]);
        return result;
    }

    private static bool IsVowelChar(char c) => Vowels.Contains(c);

    /// <summary>Two adjacent vowels stay in one syllable unless both are strong (hiatus).</summary>
    private static bool Joins(char a, char b)
    {
        bool aStrong = StrongVowels.Contains(a), bStrong = StrongVowels.Contains(b);
        if (aStrong && bStrong) return false;          // a-e, e-o, í-a …
        // accented weak vowel breaks the diphthong (rí-o, ba-úl)
        if ("íúÍÚ".Contains(a) || "íúÍÚ".Contains(b)) return false;
        if (char.ToLowerInvariant(a) == char.ToLowerInvariant(b)) return false;   // "ii", "uu" rare
        return true;
    }

    private static bool IsInseparable(string word, int i)
    {
        if (i + 1 >= word.Length) return false;
        var pair = (char.ToLowerInvariant(word[i]).ToString() + char.ToLowerInvariant(word[i + 1])).Normalize(NormalizationForm.FormC);
        return Inseparable.Contains(pair);
    }

    /// <summary>
    /// Joins game syllables back into readable text: "ho-" "la" "mun-" "do" → "hola mundo".
    /// Slide markers ("+") are dropped for display.
    /// </summary>
    public static string Join(IEnumerable<string> syllables)
    {
        var sb = new StringBuilder();
        bool joinNext = true;
        foreach (var raw in syllables)
        {
            var s = raw ?? "";
            if (s == "+") continue;
            if (!joinNext) sb.Append(' ');
            bool hyphen = s.EndsWith('-') || s.EndsWith('=');
            var core = hyphen ? s[..^1] : s;
            core = core.TrimEnd('#', '^');
            sb.Append(core);
            joinNext = hyphen;
        }
        return sb.ToString();
    }
}
