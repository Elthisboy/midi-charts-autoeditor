using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;

namespace MidiLyricEditor.Services;

/// <summary>
/// The language of the interface. The texts are written in Spanish in the code and the windows, and that text is
/// the key into Assets\Idiomas\en.json; without a translation the Spanish one is shown. The language is chosen
/// once, when the program starts (<see cref="Start"/>).
/// </summary>
public static class L
{
    public const string Auto = "auto", Spanish = "es", English = "en";

    private static Dictionary<string, string> _ui = [];
    private static Dictionary<string, string> _engine = [];
    private static List<(Regex Rx, string To)> _templates = [];

    public static string Current { get; private set; } = Spanish;
    public static bool IsEnglish => Current == English;

    /// <summary>Texts that were asked for in English and have no translation (to find them while testing).</summary>
    public static HashSet<string> Missing { get; } = [];

    // ── choosing it ───────────────────────────────────────────────────

    public static string Normalize(string? value) => value is Spanish or English ? value : Auto;

    /// <summary>Automatic: Spanish on a computer in Spanish (or Catalan, Galician or Basque), English on any other.</summary>
    public static string Resolve(string? setting, CultureInfo? system = null)
    {
        var s = Normalize(setting);
        if (s != Auto) return s;
        return (system ?? SystemUi).TwoLetterISOLanguageName is "es" or "ca" or "gl" or "eu" ? Spanish : English;
    }

    /// <summary>The computer's language, before <see cref="Start"/> touches the thread's.</summary>
    private static readonly CultureInfo SystemUi = CultureInfo.CurrentUICulture;

    /// <summary>
    /// Before anything else is created: many lists keep their texts from the moment they are first used, so this
    /// reads the setting straight from the file instead of waking <see cref="AppSettings"/> up.
    /// </summary>
    public static void Start(string settingsFile)
    {
        string setting = Auto;
        try
        {
            if (File.Exists(settingsFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsFile));
                if (doc.RootElement.TryGetProperty("Language", out var v) && v.ValueKind == JsonValueKind.String) setting = Normalize(v.GetString());
            }
        }
        catch { /* corrupt or missing — automatic */ }
        Use(Resolve(setting));
        if (!IsEnglish || CultureInfo.CurrentCulture.TwoLetterISOLanguageName == "en") return;
        var en = CultureInfo.GetCultureInfo("en-US");           // so numbers and dates match the texts
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = en;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = en;
    }

    public static void Use(string language)
    {
        if (language == English && _ui.Count == 0) Read();
        Current = language == English ? English : Spanish;
    }

    private static void Read()
    {
        using var s = typeof(L).Assembly.GetManifestResourceStream("en.json")!;
        var all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(s)!;
        _ui = all["ui"];
        _engine = all["engine"];
        _templates = _engine.Where(p => p.Key.Contains("{0}"))
            .OrderByDescending(p => Regex.Replace(p.Key, @"\{\d+\}", "").Length)
            .Select(p => (new Regex("^" + Regex.Replace(Regex.Escape(p.Key), @"\\\{(\d+)}", "(?<h$1>.*?)") + "$", RegexOptions.Singleline | RegexOptions.CultureInvariant), p.Value))
            .ToList();
    }

    /// <summary>Every translation of the interface, for the tests.</summary>
    public static IReadOnlyDictionary<string, string> Table { get { if (_ui.Count == 0) Read(); return _ui; } }
    public static IReadOnlyDictionary<string, string> EngineTable { get { if (_ui.Count == 0) Read(); return _engine; } }

    // ── texts ─────────────────────────────────────────────────────────

    /// <summary>A text as it is.</summary>
    public static string T(string es)
    {
        if (!IsEnglish) return es;
        if (_ui.TryGetValue(es, out var en) || _ui.TryGetValue(es.Replace("\r\n", "\n"), out en)) return en;
        lock (Missing) Missing.Add(es);
        return es;
    }

    /// <summary>An interpolated text: <c>L.F($"Faltan {n} notas")</c>, whose key is «Faltan {0} notas».</summary>
    public static string F(FormattableString es) => X(es.Format, es.GetArguments());

    /// <summary>The same with the text and its values apart.</summary>
    public static string X(string es, params object?[] args)
    {
        var text = string.Format(CultureInfo.CurrentCulture, T(es), args);
        return IsEnglish ? One.Replace(text, "1 $1") : text;
    }

    private static readonly Regex Size = new(@"^(.*) (\d+) de (\d+) MB$", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>«1 songs found».</summary>
    private static readonly Regex One = new(@"(?<![\d.,:/])1 (song|note|phrase|line|syllable|warning|problem|suggestion|section|track|measure|beat|file|word|link|extension|semitone)s\b", RegexOptions.CultureInvariant);

    // ── what the AI engine says ───────────────────────────────────────

    /// <summary>The engine (tools\vocalai) speaks Spanish: its messages are recognised here by their shape.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(es))]
    public static string? Engine(string? es) => !IsEnglish || string.IsNullOrWhiteSpace(es) ? es : Said(es, 0) ?? es;

    private static string? Said(string es, int depth)
    {
        if (Word(es) is { } exact) return exact;
        if (depth > 3) return null;
        // the installer adds how much is there: «Descargando el modelo… 12 de 380 MB»
        if (Size.Match(es) is { Success: true } mb) return (Said(mb.Groups[1].Value, depth + 1) ?? mb.Groups[1].Value) + $" {mb.Groups[2].Value} of {mb.Groups[3].Value} MB";
        foreach (var (rx, to) in _templates)
        {
            var m = rx.Match(es);
            if (!m.Success) continue;
            return Regex.Replace(to, @"\{(\d+)\}", h =>
            {
                var value = m.Groups["h" + h.Groups[1].Value].Value;
                return value.Length == 0 ? "" : Said(value, depth + 1) ?? value;
            });
        }
        foreach (var sep in new[] { "; ", ", ", " y ", ": " })
        {
            if (!es.Contains(sep)) continue;
            var parts = es.Split(sep);
            var said = parts.Select(p => Said(p, depth + 1)).ToArray();
            if (said.Any(p => p is not null)) return string.Join(sep == " y " ? " and " : sep, said.Select((p, i) => p ?? parts[i]));
        }
        // «verso 2», «batería 31»
        int space = es.IndexOf(' ');
        return space > 0 && Word(es[..space]) is { } first ? first + es[space..] : null;
    }

    private static string? Word(string es)
    {
        if (_engine.TryGetValue(es, out var en)) return en;
        if (es.Length > 1 && char.IsUpper(es[0]) && _engine.TryGetValue(char.ToLowerInvariant(es[0]) + es[1..], out en))
            return char.ToUpperInvariant(en[0]) + en[1..];
        return null;
    }
}

/// <summary>In the windows: <c>Text="{l:T 'Guardar'}"</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string text) : MarkupExtension
{
    [ConstructorArgument("text")] public string Text { get; set; } = text;
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text);
}

/// <summary>A help text whose ⟦keys⟧ are written with the style HelpKey, so the whole sentence is one translation.</summary>
public static class Rich
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(Rich), new PropertyMetadata("", OnText));
    public static string GetText(DependencyObject o) => (string)o.GetValue(TextProperty);
    public static void SetText(DependencyObject o, string value) => o.SetValue(TextProperty, value);

    private static void OnText(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        if (o is not TextBlock block) return;
        block.Inlines.Clear();
        var parts = ((string)e.NewValue).Split('⟦', '⟧');
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0) continue;
            var run = new Run(parts[i]);
            if (i % 2 == 1) run.SetResourceReference(FrameworkContentElement.StyleProperty, "HelpKey");
            block.Inlines.Add(run);
        }
    }
}
