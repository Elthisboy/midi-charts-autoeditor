using System.IO;
using System.Text.Json;

namespace MidiLyricEditor.Services;

/// <summary>
/// App-wide preferences that are not about one song: where exported songs go, who the charter is.
/// Kept in the same settings.json as the window preferences (each side reads and writes only its
/// own keys, merging with what is on disk).
/// </summary>
public static class AppSettings
{
    private static string? _pathOverride;

    /// <summary>Settings are read and written from several threads (the start screen reads the recent songs in the background).</summary>
    private static readonly object Gate = new();
    public static string Path => _pathOverride ?? AppPaths.SettingsFile;

    /// <summary>Tests: read / write another file instead of the user's settings.</summary>
    public static void UseFile(string? path) { lock (Gate) UseFileLocked(path); }

    private static void UseFileLocked(string? path) { _pathOverride = path; _loaded = false; _exportFolder = ""; _charter = ""; _recent = []; _bassEngine = VocalAi.BassEngines.Fusion; _drumEngine = VocalAi.DrumEngines.Fusion; _guitarEngine = VocalAi.GuitarEngines.Fretformer3; _exportLipsync = true; _highway3D = true; _checkUpdates = true; _searchSingers = true; _showTour = true; _theme = Services.Theme.Grafito; _language = L.Auto; }

    private static string _exportFolder = "";
    private static string _charter = "";
    private static string _bassEngine = VocalAi.BassEngines.Fusion;
    private static string _drumEngine = VocalAi.DrumEngines.Fusion;
    private static string _guitarEngine = VocalAi.GuitarEngines.Fretformer3;
    private static bool _exportLipsync = true;
    private static bool _highway3D = true;
    private static bool _checkUpdates = true;
    private static bool _searchSingers = true;
    private static bool _showTour = true;
    private static string _theme = Services.Theme.Grafito;
    private static string _language = L.Auto;

    /// <summary>
    /// 2 = the own charter model became the default engine (v1.12.0): settings saved before it had the old
    /// defaults (our bass detector, Fretformer guitar, STRUM drums) and move to it once; a MuScriptor bass
    /// stays MuScriptor (its colours on the charter's onsets).
    /// 3 = Fretformer 3 became the default guitar and drums (v1.16.0, it charts the most exact chords and
    /// pads on the benches): a guitar or drums left on the previous default (the own model) moves to it once.
    /// 4 = the bass and the drums come from Fretformer 3 and the own model together: a bass left on the own
    /// model or drums left on Fretformer 3 (the defaults until then) move to it once.
    /// </summary>
    private const int EnginesVersion = 4;
    private static bool _loaded;

    /// <summary>Folder the export dialog proposes (empty = next to the song, as before).</summary>
    public static string ExportFolder { get { Load(); return _exportFolder; } set { Load(); _exportFolder = value?.Trim() ?? ""; Save(); } }

    private static List<string> _recent = [];

    /// <summary>The last songs that were opened (newest first, at most 10).</summary>
    public static IReadOnlyList<string> Recent { get { lock (Gate) { Load(); return _recent.ToList(); } } }

    /// <summary>Puts a song at the top of the recent list.</summary>
    public static void AddRecent(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (Gate)
        {
            Load();
            _recent.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            _recent.Insert(0, path);
            if (_recent.Count > 10) _recent.RemoveRange(10, _recent.Count - 10);
            Save();
        }
    }

    /// <summary>Charter credit proposed by the export and new-project dialogs when the song has none.</summary>
    public static string Charter { get { Load(); return _charter; } set { Load(); _charter = value?.Trim() ?? ""; Save(); } }

    /// <summary>Who hears the AI bass (<see cref="VocalAi.BassEngines"/>): Fretformer 3 and the own model together unless the user picked another.</summary>
    public static string BassEngine { get { Load(); return _bassEngine; } set { Load(); _bassEngine = VocalAi.BassEngines.Normalize(value); Save(); } }

    /// <summary>Who writes the AI drums (<see cref="VocalAi.DrumEngines"/>).</summary>
    public static string DrumEngine { get { Load(); return _drumEngine; } set { Load(); _drumEngine = VocalAi.DrumEngines.Normalize(value); Save(); } }

    /// <summary>Who writes the AI guitar (<see cref="VocalAi.GuitarEngines"/>).</summary>
    public static string GuitarEngine { get { Load(); return _guitarEngine; } set { Load(); _guitarEngine = VocalAi.GuitarEngines.Normalize(value); Save(); } }

    /// <summary>«Exportar canción» also writes generated-lipsync.milo_xbox (YARG lipsync) when the AI engine is installed.</summary>
    public static bool ExportLipsync { get { Load(); return _exportLipsync; } set { Load(); _exportLipsync = value; Save(); } }

    /// <summary>The instrument editor shows the highway in 3D (default since v1.20.0); false = the 2D highway.</summary>
    public static bool Highway3D { get { Load(); return _highway3D; } set { Load(); _highway3D = value; Save(); } }

    /// <summary>Looks for a new version on GitHub when the program starts.</summary>
    public static bool CheckUpdates { get { Load(); return _checkUpdates; } set { Load(); _checkUpdates = value; Save(); } }

    /// <summary>Duets from a link: look on the Internet (AMLL) for who sings each line.</summary>
    public static bool SearchSingers { get { Load(); return _searchSingers; } set { Load(); _searchSingers = value; Save(); } }

    /// <summary>The mini tour appears each time the program opens, until «No volver a mostrar» is ticked.</summary>
    public static bool ShowTour { get { Load(); return _showTour; } set { Load(); _showTour = value; Save(); } }

    /// <summary>The colours of the program (<see cref="Services.Theme"/>): Grafito or the darker Oscuro.</summary>
    public static string Theme { get { Load(); return _theme; } set { Load(); _theme = Services.Theme.Normalize(value); Save(); } }

    /// <summary>The language of the program (<see cref="L"/>): automatic, Spanish or English. It changes the next time it starts.</summary>
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public static string Language { get { Load(); return _language; } set { Load(); _language = L.Normalize(value); Save(); } }

    private static void Load()
    {
        lock (Gate) LoadLocked();
    }

    private static void LoadLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(Path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(Path));
            if (doc.RootElement.TryGetProperty("ExportFolder", out var f) && f.ValueKind == JsonValueKind.String) _exportFolder = f.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("Charter", out var c) && c.ValueKind == JsonValueKind.String) _charter = c.GetString() ?? "";
            int version = doc.RootElement.TryGetProperty("EnginesVersion", out var ev) && ev.ValueKind == JsonValueKind.Number
                ? ev.GetInt32() : 0;
            if (doc.RootElement.TryGetProperty("BassEngine", out var be) && be.ValueKind == JsonValueKind.String)
            {
                var saved = be.GetString();
                // before v2 «ours» was only the default: the charter takes over; MuScriptor keeps its colours
                _bassEngine = version >= 2 || saved != VocalAi.BassEngines.Ours ? VocalAi.BassEngines.Normalize(saved) : VocalAi.BassEngines.Fusion;
                if (version < 4 && _bassEngine == VocalAi.BassEngines.Charter) _bassEngine = VocalAi.BassEngines.Fusion;
            }
            // before v2 the drums / guitar held the old defaults: the current defaults; before v3 the own
            // model was the default for both: Fretformer 3 takes over (STRUM / «Propio» stay what was chosen)
            if (version >= 2 && doc.RootElement.TryGetProperty("DrumEngine", out var de) && de.ValueKind == JsonValueKind.String)
            {
                var d = VocalAi.DrumEngines.Normalize(de.GetString());
                _drumEngine = (version < 3 && d == VocalAi.DrumEngines.Charter) || (version < 4 && d == VocalAi.DrumEngines.Fretformer3)
                    ? VocalAi.DrumEngines.Fusion : d;
            }
            if (version >= 2 && doc.RootElement.TryGetProperty("GuitarEngine", out var ge) && ge.ValueKind == JsonValueKind.String)
            {
                var g = VocalAi.GuitarEngines.Normalize(ge.GetString());
                _guitarEngine = version < 3 && g == VocalAi.GuitarEngines.Charter ? VocalAi.GuitarEngines.Fretformer3 : g;
            }
            if (doc.RootElement.TryGetProperty("ExportLipsync", out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False) _exportLipsync = el.GetBoolean();
            if (doc.RootElement.TryGetProperty("Highway3D", out var h3) && h3.ValueKind is JsonValueKind.True or JsonValueKind.False) _highway3D = h3.GetBoolean();
            if (doc.RootElement.TryGetProperty("CheckUpdates", out var cu) && cu.ValueKind is JsonValueKind.True or JsonValueKind.False) _checkUpdates = cu.GetBoolean();
            if (doc.RootElement.TryGetProperty("SearchSingers", out var ss) && ss.ValueKind is JsonValueKind.True or JsonValueKind.False) _searchSingers = ss.GetBoolean();
            if (doc.RootElement.TryGetProperty("ShowTour", out var st) && st.ValueKind is JsonValueKind.True or JsonValueKind.False) _showTour = st.GetBoolean();
            if (doc.RootElement.TryGetProperty("Theme", out var th) && th.ValueKind == JsonValueKind.String) _theme = Services.Theme.Normalize(th.GetString());
            if (doc.RootElement.TryGetProperty("Language", out var la) && la.ValueKind == JsonValueKind.String) _language = L.Normalize(la.GetString());
            if (doc.RootElement.TryGetProperty("Recent", out var r) && r.ValueKind == JsonValueKind.Array)
                _recent = r.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
        }
        catch { /* corrupt or missing — defaults */ }
    }

    /// <summary>Writes our keys, keeping every other key the file already has.</summary>
    private static void Save()
    {
        lock (Gate) SaveLocked();
    }

    private static void SaveLocked()
    {
        try
        {
            var all = new Dictionary<string, JsonElement>();
            if (File.Exists(Path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path));
                foreach (var p in doc.RootElement.EnumerateObject()) all[p.Name] = p.Value.Clone();
            }
            all["ExportFolder"] = JsonSerializer.SerializeToElement(_exportFolder);
            all["Charter"] = JsonSerializer.SerializeToElement(_charter);
            all["Recent"] = JsonSerializer.SerializeToElement(_recent.ToList());
            all.Remove("UseFretformer");
            all["BassEngine"] = JsonSerializer.SerializeToElement(_bassEngine);
            all["DrumEngine"] = JsonSerializer.SerializeToElement(_drumEngine);
            all["GuitarEngine"] = JsonSerializer.SerializeToElement(_guitarEngine);
            all["EnginesVersion"] = JsonSerializer.SerializeToElement(EnginesVersion);
            all["ExportLipsync"] = JsonSerializer.SerializeToElement(_exportLipsync);
            all["Highway3D"] = JsonSerializer.SerializeToElement(_highway3D);
            all["CheckUpdates"] = JsonSerializer.SerializeToElement(_checkUpdates);
            all["SearchSingers"] = JsonSerializer.SerializeToElement(_searchSingers);
            all["ShowTour"] = JsonSerializer.SerializeToElement(_showTour);
            all["Theme"] = JsonSerializer.SerializeToElement(_theme);
            all["Language"] = JsonSerializer.SerializeToElement(_language);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(Path, JsonSerializer.Serialize(all));
        }
        catch { /* best-effort */ }
    }

    /// <summary>The window preferences are saved by the main view model with its own object: it must keep our keys.</summary>
    public static Dictionary<string, object?> Merge(Dictionary<string, object?> windowPrefs)
    {
        Load();
        windowPrefs["ExportFolder"] = _exportFolder;
        windowPrefs["Charter"] = _charter;
        lock (Gate) windowPrefs["Recent"] = _recent.ToList();
        windowPrefs.Remove("UseFretformer");
        windowPrefs["BassEngine"] = _bassEngine;
        windowPrefs["DrumEngine"] = _drumEngine;
        windowPrefs["GuitarEngine"] = _guitarEngine;
        windowPrefs["EnginesVersion"] = EnginesVersion;
        windowPrefs["ExportLipsync"] = _exportLipsync;
        windowPrefs["Highway3D"] = _highway3D;
        windowPrefs["CheckUpdates"] = _checkUpdates;
        windowPrefs["SearchSingers"] = _searchSingers;
        windowPrefs["ShowTour"] = _showTour;
        windowPrefs["Theme"] = _theme;
        windowPrefs["Language"] = _language;
        return windowPrefs;
    }
}
