using System.Text.RegularExpressions;

namespace MidiLyricEditor.Services;

/// <summary>A text edit of the lyrics box: the new text and what to select afterwards.</summary>
public readonly record struct MarkEdit(string Text, int SelStart, int SelLength);

/// <summary>
/// The buttons of «Generar voz con IA» that write the marks for the user: wrap the selection in ( ) [ ] { }
/// or {3: }, set who sings whole lines (V1: / V2: / V1+V2:) and take marks away again.
/// </summary>
public static class LyricsMarks
{
    private static readonly Regex Prefix = new(@"^(\s*)(?:V?[123]\s*\+\s*V?[123]|[AB]\s*\+\s*[AB]|V?[123]|[AB])\s*:\s*", RegexOptions.IgnoreCase);

    /// <summary>
    /// Wraps the selected words in <paramref name="open"/> … <paramref name="close"/>. The selection is
    /// trimmed to whole words (marks stick to the words: «(oh oh)»); with nothing selected it takes the
    /// word under the caret, and on an empty spot it inserts the pair with the caret inside. Marks do not
    /// cross lines in the engine, so a selection over several lines wraps each line apart.
    /// </summary>
    public static MarkEdit Wrap(string text, int start, int length, string open, string close)
    {
        text ??= "";
        start = Math.Clamp(start, 0, text.Length);
        length = Math.Clamp(length, 0, text.Length - start);
        if (length == 0)
        {
            var (ws, we) = WordAt(text, start);
            if (we <= ws)
            {
                var ins = text.Insert(start, open + close);
                return new(ins, start + open.Length, 0);
            }
            start = ws; length = we - ws;
        }
        // to whole words, without the spaces / line breaks at the ends
        int a = start, b = start + length;
        while (a > 0 && !IsSpace(text[a - 1]) && !IsSpace(text[a])) a--;
        while (b < text.Length && b > 0 && !IsSpace(text[b - 1]) && !IsSpace(text[b])) b++;
        while (a < b && IsSpace(text[a])) a++;
        while (b > a && IsSpace(text[b - 1])) b--;
        if (b <= a) return new(text, start, length);

        var piece = text[a..b];
        var nl = piece.Contains("\r\n") ? "\r\n" : "\n";
        var lines = piece.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            var body = l.Trim();
            if (body.Length == 0) continue;
            int lead = l.Length - l.TrimStart().Length;
            // a «V1:» at the start of the line stays outside the mark
            var pm = i == 0 && a > 0 && text[a - 1] != '\n' ? Match.Empty : Prefix.Match(l);
            if (pm.Success && pm.Length > 0)
            {
                lead = pm.Length;
                body = l[lead..].TrimEnd();
                if (body.Length == 0) continue;
            }
            lines[i] = l[..lead] + open + body + close + l[(lead + body.Length)..];
        }
        var wrapped = string.Join(nl, lines);
        return new(text[..a] + wrapped + text[b..], a, wrapped.Length);
    }

    /// <summary>Gives every line touched by the selection the prefix «V1: », «V2: », «V1+V2: » (or none with "").</summary>
    public static MarkEdit SetLinePrefix(string text, int start, int length, string prefix)
    {
        text ??= "";
        var (a, b) = LineSpan(text, start, length);
        var piece = text[a..b];
        var nl = piece.Contains("\r\n") ? "\r\n" : "\n";
        var lines = piece.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.Trim().Length == 0 || l.TrimStart().StartsWith("//") || LyricsCheck.IsHeader(l.Trim())) continue;
            var m = Prefix.Match(l);
            var lead = l.Length - l.TrimStart().Length;
            var body = m.Success ? l[m.Length..] : l[lead..];
            lines[i] = l[..lead] + (prefix.Length > 0 ? prefix.TrimEnd() + " " : "") + body;
        }
        var res = string.Join(nl, lines);
        return new(text[..a] + res + text[b..], a, res.Length);
    }

    /// <summary>Takes the marks ( ) [ ] { } &lt; &gt; «{3:» and the line prefixes out of the selection (or of the caret's line).</summary>
    public static MarkEdit ClearMarks(string text, int start, int length)
    {
        text ??= "";
        int a, b;
        if (length == 0) (a, b) = LineSpan(text, start, 0);
        else { a = Math.Clamp(start, 0, text.Length); b = Math.Clamp(start + length, a, text.Length); }
        var piece = text[a..b];
        var nl = piece.Contains("\r\n") ? "\r\n" : "\n";
        var lines = piece.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.TrimStart().StartsWith("//") || LyricsCheck.IsHeader(l.Trim())) continue;
            bool lineStart = i > 0 || a == 0 || text[a - 1] == '\n';
            if (lineStart)
            {
                var m = Prefix.Match(l);
                if (m.Success) l = m.Groups[1].Value + l[m.Length..];
            }
            l = Regex.Replace(l, @"\{\s*[23]\s*:\s*", "");
            l = Regex.Replace(l, @"[\(\)\[\]\{\}<>]", "");
            l = Regex.Replace(l, @"(?<=\S) {2,}(?=\S)", " ");
            lines[i] = l;
        }
        var res = string.Join(nl, lines);
        return new(text[..a] + res + text[b..], a, res.Length);
    }

    private static (int, int) LineSpan(string text, int start, int length)
    {
        start = Math.Clamp(start, 0, text.Length);
        int end = Math.Clamp(start + length, start, text.Length);
        if (length > 0 && end > start && text[end - 1] == '\n') end--;   // a selection that ends at a line break
        int a = start;
        while (a > 0 && text[a - 1] != '\n') a--;
        int b = end;
        while (b < text.Length && text[b] != '\n' && text[b] != '\r') b++;
        return (a, b);
    }

    private static (int, int) WordAt(string text, int at)
    {
        int a = at, b = at;
        while (a > 0 && !IsSpace(text[a - 1])) a--;
        while (b < text.Length && !IsSpace(text[b])) b++;
        return (a, b);
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r';
}
