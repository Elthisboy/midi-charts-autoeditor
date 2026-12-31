using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MidiLyricEditor.Services.VocalAi;

/// <summary>
/// The hints of «Generar voz con IA» (tools/vocalai/hints.py reads them): the lead singer's range and on
/// which side of the melody each harmony sings. Sent as «// rango: …» lines, the same syntax the user may
/// also write in the lyrics.
/// </summary>
public static partial class VocalHints
{
    /// <summary>Voice types with their usual range (MIDI), same as hints.py.</summary>
    public static readonly IReadOnlyList<(string Name, int Lo, int Hi)> VoiceTypes =
    [
        ("Bajo", 40, 64), ("Barítono", 43, 67), ("Tenor", 48, 72),
        ("Contralto", 53, 77), ("Mezzosoprano", 57, 81), ("Soprano", 60, 84),
    ];

    private static readonly Dictionary<string, int> Pc = new()
    {
        ["c"] = 0, ["d"] = 2, ["e"] = 4, ["f"] = 5, ["g"] = 7, ["a"] = 9, ["b"] = 11,
        ["do"] = 0, ["re"] = 2, ["mi"] = 4, ["fa"] = 5, ["sol"] = 7, ["la"] = 9, ["si"] = 11,
    };

    private static readonly string[] Names = ["Do", "Do#", "Re", "Mib", "Mi", "Fa", "Fa#", "Sol", "Lab", "La", "Sib", "Si"];

    [GeneratedRegex(@"^(do|re|mi|fa|sol|la|si|[a-g])\s*(#|b)?\s*(-?\d)$")]
    private static partial Regex NoteRx();

    public static string Plain(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().ToLowerInvariant().Replace('♯', '#').Replace('♭', 'b').Trim();
    }

    /// <summary>«Sol2» / «G2» / «F#3» → MIDI (Do4 = C4 = 60), or null.</summary>
    public static int? Midi(string note)
    {
        var m = NoteRx().Match(Plain(note));
        if (!m.Success) return null;
        int pc = Pc[m.Groups[1].Value] + (m.Groups[2].Value == "#" ? 1 : m.Groups[2].Value == "b" ? -1 : 0);
        return 12 * (int.Parse(m.Groups[3].Value) + 1) + ((pc + 12) % 12);
    }

    private static readonly string[] NamesEn = ["C", "C#", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B"];

    /// <summary>As it is shown; what goes to hints.py is always written in Spanish.</summary>
    public static string NoteName(int midi) => $"{(L.IsEnglish ? NamesEn : Names)[midi % 12]}{midi / 12 - 1}";
    private static string EngineNote(int midi) => $"{Names[midi % 12]}{midi / 12 - 1}";

    /// <summary>«Sol2-Do4», «sol2 a do4», «G2 - C4» or a voice type → (lo, hi); null when it is not understood.</summary>
    public static (int Lo, int Hi)? ParseRange(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = Plain(text);
        foreach (var (name, lo, hi) in VoiceTypes)
            if (Plain(name) == t || Plain(L.T(name)) == t || (name == "Mezzosoprano" && t == "mezzo")) return (lo, hi);
        t = t.Replace(" a ", "-").Replace(" to ", "-").Replace('–', '-').Replace('—', '-');
        var parts = Regex.Split(t, @"\s*-\s*(?=\D)|\s+(?=\D)").Where(p => p.Length > 0).ToArray();
        if (parts.Length != 2) return null;
        var a = Midi(parts[0]);
        var b = Midi(parts[1]);
        if (a is null || b is null) return null;
        return a <= b ? (a.Value, b.Value) : (b.Value, a.Value);
    }

    /// <summary>What the range box means, for the line under it.</summary>
    public static string DescribeRange(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return L.T("Sin indicar: la IA decide la octava sola.");
        return ParseRange(text) is { } r
            ? L.F($"Entre {NoteName(r.Lo)} y {NoteName(r.Hi)}: las notas que se salgan una octava se corrigen.")
            : L.T("No lo entiendo: elige un tipo de voz o escribe dos notas, como Sol2-Do4 (Do4 = do central).");
    }

    /// <summary>The // lines hints.py reads; empty when nothing is set.</summary>
    public static string Lines(string? range, string? v2, string? v3)
    {
        var sb = new StringBuilder();
        if (ParseRange(range) is { } r) sb.AppendLine($"// rango: {EngineNote(r.Lo)}-{EngineNote(r.Hi)}");
        if (v2 is "arriba" or "abajo") sb.AppendLine($"// V2: {v2}");
        if (v3 is "arriba" or "abajo") sb.AppendLine($"// V3: {v3}");
        return sb.ToString();
    }
}
