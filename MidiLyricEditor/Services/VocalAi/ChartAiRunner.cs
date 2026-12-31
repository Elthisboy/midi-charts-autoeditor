using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services.VocalAi;

/// <summary>State of the STRUM download (code + checkpoints) reported by <c>chartai.py check</c>.</summary>
public sealed class ChartAiCheck
{
    [JsonPropertyName("ready")] public bool Ready { get; set; }
    [JsonPropertyName("source")] public bool Source { get; set; }
    [JsonPropertyName("missing")] public int Missing { get; set; }
    [JsonPropertyName("bytes_missing")] public long BytesMissing { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }

    public string Summary => Error is not null ? Error
        : Ready ? L.T("Modelos de STRUM listos.")
        : L.F($"Faltan los modelos de STRUM: {Missing} archivos, ≈ {BytesMissing / 1e9:0.0} GB de descarga (una sola vez).");
}

public sealed class ChartAiNote
{
    [JsonPropertyName("t")] public double StartMs { get; set; }
    [JsonPropertyName("len")] public double LengthMs { get; set; }
    [JsonPropertyName("lane")] public int Lane { get; set; }
    [JsonPropertyName("vel")] public int Velocity { get; set; } = 100;
    [JsonPropertyName("tom")] public bool Tom { get; set; }
    [JsonPropertyName("hopo")] public bool Hopo { get; set; }
    [JsonPropertyName("strum")] public bool Strum { get; set; }
    /// <summary>guitar / keys / other: which stem the note came from (arcade guitar).</summary>
    [JsonPropertyName("src")] public string Src { get; set; } = "";
    [JsonPropertyName("slide")] public bool Slide { get; set; }
    /// <summary>The note already sits where it should (Fretformer's own beat grid): not snapped again on import.</summary>
    [JsonPropertyName("exact")] public bool Exact { get; set; }
}

/// <summary>One part of the song as the engine read it (bars are 0-based there).</summary>
public sealed class ChartAiSection
{
    [JsonPropertyName("start_bar")] public int StartBar { get; set; }
    [JsonPropertyName("end_bar")] public int EndBar { get; set; }
    [JsonPropertyName("start_ms")] public double StartMs { get; set; }
    [JsonPropertyName("end_ms")] public double EndMs { get; set; }
    /// <summary>Same number = the same kind of part (the two choruses share one).</summary>
    [JsonPropertyName("cls")] public int Cls { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "part";
    [JsonPropertyName("name")] public string Name { get => _name; set => _name = L.Engine(value); }
    private string _name = "";
    [JsonPropertyName("conf")] public double Confidence { get; set; }
    [JsonPropertyName("vocal")] public double Vocal { get; set; }

    public SongSection ToSection() => new(StartMs, Name);
}

/// <summary>What <c>chartai.py sections</c> produced.</summary>
public sealed class ChartAiSections
{
    [JsonPropertyName("sections")] public List<ChartAiSection> Sections { get; set; } = [];
    [JsonPropertyName("bars")] public int Bars { get; set; }
}

/// <summary>What <c>chartai.py run</c> produced: notes per difficulty, in milliseconds of the audio.</summary>
public sealed class ChartAiResult
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("bpm")] public double Bpm { get; set; }
    [JsonPropertyName("device")] public string Device { get; set; } = "";
    [JsonPropertyName("drums")] public Dictionary<string, List<ChartAiNote>>? Drums { get; set; }
    [JsonPropertyName("bass")] public Dictionary<string, List<ChartAiNote>>? Bass { get; set; }
    [JsonPropertyName("guitar")] public Dictionary<string, List<ChartAiNote>>? Guitar { get; set; }
    [JsonPropertyName("keys")] public Dictionary<string, List<ChartAiNote>>? Keys { get; set; }
    [JsonPropertyName("sources")] public Dictionary<string, string> Sources { get; set; } = [];
    /// <summary>The song map the parts were built on (empty when it could not be read).</summary>
    [JsonPropertyName("sections")] public List<ChartAiSection> Sections { get; set; } = [];

    public static ChartAiResult Load(string path) =>
        JsonSerializer.Deserialize<ChartAiResult>(File.ReadAllText(path), JsonOpts)
        ?? throw new InvalidOperationException(L.T("chartai.json vacío"));

    public Dictionary<string, List<ChartAiNote>>? For(InstrumentType t) => t switch
    {
        InstrumentType.Drums => Drums,
        InstrumentType.Bass => Bass,
        InstrumentType.Guitar => Guitar,
        InstrumentType.Keys => Keys,
        _ => null,
    };

    public int Count(InstrumentType t, Difficulty d) =>
        For(t)?.TryGetValue(DiffKey(d), out var l) == true ? l.Count : 0;

    public static string DiffKey(Difficulty d) => d switch
    {
        Difficulty.Easy => "easy", Difficulty.Medium => "medium", Difficulty.Hard => "hard", _ => "expert",
    };
}

public sealed class ChartAiRequest
{
    public required string WorkDir { get; init; }
    public bool Drums { get; init; } = true;
    public bool Bass { get; init; } = true;
    public bool Guitar { get; init; }
    public bool Keys { get; init; }
    /// <summary>Guitar Hero style: when the guitar is quiet the part plays the keys (if no keys part is made) and the other instruments.</summary>
    public bool GuitarFill { get; init; } = true;
    /// <summary>Who writes the guitar (<see cref="GuitarEngines"/>): Fretformer 3 by default.</summary>
    public string GuitarEngine { get; init; } = GuitarEngines.Fretformer3;
    /// <summary>Who writes the drums (<see cref="DrumEngines"/>): Fretformer 3 and the own model together by default.</summary>
    public string DrumEngine { get; init; } = DrumEngines.Fusion;
    /// <summary>Slides as HOPO chains through the lanes in between (bass and guitar); off by default: they add notes real charts do not have.</summary>
    public bool Slides { get; init; }
    /// <summary>Who hears the bass notes (see <see cref="BassEngines"/>).</summary>
    public string BassEngine { get; init; } = BassEngines.Fusion;
    /// <summary>The song's own drum stems (mixed together) when it ships them.</summary>
    public IReadOnlyList<string> DrumsAudio { get; init; } = [];
    public IReadOnlyList<string> BassAudio { get; init; } = [];
    public IReadOnlyList<string> GuitarAudio { get; init; } = [];
    public IReadOnlyList<string> KeysAudio { get; init; } = [];
    /// <summary>Everything that plays at once (all stems, or song.ogg) for Demucs when a stem is missing.</summary>
    public IReadOnlyList<string> MixAudio { get; init; } = [];
    /// <summary>Tempo map of the chart, so STRUM quantises on the real grid: (tick, bpm, ms).</summary>
    public IReadOnlyList<(long Tick, double Bpm, double Ms)> Tempo { get; init; } = [];
    /// <summary>Time signatures of the chart: the bars the song map and the riffs are measured in.</summary>
    public IReadOnlyList<(long Tick, int Numerator, int Denominator)> Signatures { get; init; } = [];
    /// <summary>Where the chart already has singing — the surest cue for which parts are sung.</summary>
    public IReadOnlyList<(double StartMs, double EndMs)> VocalSpans { get; init; } = [];
    /// <summary>Read the song map (sections) and use it: repeated riffs charted alike, colours per part,
    /// and the arcade guitar choosing who leads per section instead of per bar.</summary>
    public bool Structure { get; init; } = true;
    /// <summary>A map the user corrected in the editor (json written by <see cref="ChartAiRunner.WriteSectionsAsync"/>).</summary>
    public string? SectionsPath { get; init; }
    public int TicksPerBeat { get; init; } = 480;
}

/// <summary>
/// The engines that can hear the bass. The own charter model (trained on official charts) places the notes: on the bench (16 cumbia / rock and roll songs, mix + Demucs stems) onsets
/// F1 0.87 against 0.77 of our previous detector and 0.82 of MuScriptor large. Its colours come from a
/// pitch: our detector's, or MuScriptor's (Kyutai × Mirelo; the most exact colours, 0.29; gated on
/// Hugging Face — a free account that accepted the licence — and non-commercial).
/// </summary>
public static class BassEngines
{
    /// <summary>Fretformer 3 and the own model together (tools\vocalai\rhythm_fusion.py).</summary>
    public const string Fusion = "fusion";
    public const string Charter = "charter";
    public const string CharterMsMedium = "charter-muscriptor-medium";
    public const string CharterMsLarge = "charter-muscriptor-large";
    public const string Ours = "ours";
    public const string Fretformer3 = "fretformer3";

    public static bool IsMuScriptor(string? engine) => engine is CharterMsMedium or CharterMsLarge;
    /// <summary>"medium" / "large" for a MuScriptor engine.</summary>
    public static string Size(string? engine) => engine == CharterMsLarge ? "large" : "medium";
    /// <summary>Any saved value → a current engine (MuScriptor alone, before v1.12, became its colours on the charter).</summary>
    public static string Normalize(string? engine) => engine switch
    {
        Fusion or Charter or Ours or Fretformer3 => engine,
        _ when Edition.IsPublic => Fusion,        // no MuScriptor there
        CharterMsMedium or CharterMsLarge => engine,
        "muscriptor-medium" => CharterMsMedium,
        "muscriptor-large" => CharterMsLarge,
        _ => Fusion,
    };
    /// <summary>The engine runs Fretformer 3 (alone or with the own model).</summary>
    public static bool UsesFretformer(string? engine) => Normalize(engine) is Fusion or Fretformer3;
    public static string LicenceUrl(string size) => $"https://huggingface.co/MuScriptor/muscriptor-{size}";
    public const string TokensUrl = "https://huggingface.co/settings/tokens";

    /// <summary>What the engine pickers show (generator window and batch import).</summary>
    public static IReadOnlyList<EngineOption> Options { get; } = List();

    private static List<EngineOption> List()
    {
        List<EngineOption> all =
        [
        new(Fusion, L.T("Fretformer 3 + modelo propio (recomendado)"),
            L.T("Los dos escuchan la canción: el modelo propio pone el ritmo y Fretformer 3 los colores. En 13 canciones que el modelo propio no conocía acierta el 90 % de los ataques y calca el 66 % de las figuras rítmicas (Fretformer solo, 48 %; el propio solo, 59 %). Si uno de los dos no puede, lo hace el otro. Necesita Node.js; la primera vez descarga ≈ 600 MB de Fretformer y MERT (≈ 380 MB). Uso no comercial. Built with Autochart.")),
        new(Charter, L.T("Modelo propio"),
            L.T("Entrenado con charts oficiales: pone las notas y las figuras como ellos (en el banco acierta el 87 % de los ataques; el detector anterior, el 77 %). Los colores siguen el tono que oye el detector propio. La primera vez descarga MERT (≈ 380 MB).")),
        new(CharterMsMedium, L.T("Modelo propio + colores de MuScriptor medium"),
            L.T("El ritmo del modelo propio y los colores por el tono que oye MuScriptor: el que más colores acierta. +≈ 2–3 min por canción con GPU; la primera vez descarga ≈ 1,2 GB y necesita la cuenta de Hugging Face.")),
        new(CharterMsLarge, L.T("Modelo propio + colores de MuScriptor large (lento)"),
            L.T("Como el anterior con MuScriptor large: necesita ≈ 8 GB de memoria de vídeo y tarda 5–30 min por canción; descarga ≈ 5 GB.")),
        new(Fretformer3, "Fretformer 3 (Autochart)",
            L.T("Escucha la canción entera: acierta tantos ataques como el modelo propio (86 % y 87 %) y algo más de colores (34 % y 27 %), pero dibuja peor las figuras de cumbia y rock and roll (35 % y 56 %). Necesita Node.js; la primera vez descarga ≈ 600 MB (o usa los modelos de Autochart si lo tienes instalado). Uso no comercial. Built with Autochart.")),
        new(Ours, L.T("Detector anterior (STRUM + CREPE)"),
            L.T("El de las versiones anteriores: sin MERT, pero pone las notas menos parecidas a los charts oficiales.")),
        ];
        if (Edition.IsPublic) all.RemoveAll(o => o.Key is CharterMsMedium or CharterMsLarge);
        return all;
    }
}

/// <summary>Who writes the AI drums.</summary>
public static class DrumEngines
{
    /// <summary>Fretformer 3 and the own model together (tools\vocalai\rhythm_fusion.py).</summary>
    public const string Fusion = "fusion";
    public const string Charter = "charter";
    public const string Strum = "strum";
    public const string Fretformer3 = "fretformer3";

    public static string Normalize(string? engine) => engine is Strum or Charter or Fretformer3 ? engine : Fusion;

    /// <summary>The engine runs Fretformer 3 (falls back to the own model when it cannot).</summary>
    public static bool UsesFretformer(string? engine) => Normalize(engine) is Fusion or Fretformer3;

    public static IReadOnlyList<EngineOption> Options { get; } =
    [
        new(Fusion, L.T("Fretformer 3 + modelo propio (recomendado)"),
            L.T("Los dos escuchan la canción: Fretformer 3 pone los pads y el modelo propio corrige el ritmo. En 13 canciones que el modelo propio no conocía acierta los mismos golpes (92 %) y calca el 69 % de las figuras rítmicas (Fretformer solo, 54 %; el propio solo, 64 %). Si uno de los dos no puede, lo hace el otro. Necesita Node.js; la primera vez descarga ≈ 680 MB de Fretformer y MERT (≈ 380 MB). Modelos de uso no comercial.")),
        new(Fretformer3, "Fretformer 3",
            L.T("El de Autochart: en el banco acierta los mismos golpes que el modelo propio y más colores de pad (82 % y 76 %; en canciones que seguro no conoce, 56 % y 47 %). Necesita Node.js; la primera vez descarga ≈ 680 MB (o usa los modelos de Autochart si lo tienes instalado). Uso no comercial. Built with Autochart. Si no puede, lo hace el modelo propio.")),
        new(Charter, L.T("Modelo propio"),
            L.T("Entrenado con charts oficiales: en el banco acierta el 95 % de los golpes y el 76 % de los colores (STRUM: 69 % y 56 %). La primera vez descarga MERT (≈ 380 MB).")),
        new(Strum, L.T("STRUM (anterior)"),
            L.T("El transcriptor de batería de las versiones anteriores.")),
    ];
}

/// <summary>One choice in an engine picker.</summary>
public sealed record EngineOption(string Key, string Label, string Hint)
{
    public override string ToString() => Label;      // what screen readers / UI Automation read
}

/// <summary>Who writes the AI guitar.</summary>
public static class GuitarEngines
{
    public const string Charter = "charter";
    public const string Fretformer3 = "fretformer3";
    public const string Ours = "ours";

    /// <summary>Any saved value → a current engine («fretformer», Fretformer 2 + arcade before v1.16, became Fretformer 3).</summary>
    public static string Normalize(string? engine) => engine is Ours or Charter ? engine : Fretformer3;
    /// <summary>The engine runs Fretformer 3 (for the whole guitar or for its chords).</summary>
    public static bool UsesFretformer(string? engine) => Normalize(engine) is Charter or Fretformer3;

    public static IReadOnlyList<EngineOption> Options { get; } =
    [
        new(Fretformer3, L.T("Fretformer 3 (recomendado)"),
            L.T("El de Autochart escribe la guitarra entera: en el banco acierta el 71 % de los ataques y el 33 % de los acordes exactos, más del doble que cualquier otro (modelo propio: 70 % y 14 %). Necesita Node.js; la primera vez descarga ≈ 710 MB (o usa los modelos de Autochart si lo tienes instalado). Uso no comercial. Built with Autochart. Si no puede, lo hace el modelo propio.")),
        new(Charter, L.T("Modelo propio + acordes de Fretformer 3"),
            L.T("El modelo propio, entrenado con charts oficiales, decide dónde van las notas (70 % de los ataques en el banco) y Fretformer 3 pone los acordes donde toca a la vez; si no puede, los del modelo propio.")),
        new(Ours, L.T("Propio (STRUM + Basic Pitch)"),
            L.T("Sin descargas extra. Transcribe la pista de guitarra y la colorea por la nota que suena.")),
    ];
}

/// <summary>What MuScriptor still needs on this machine (<c>chartai.py ms-status</c>).</summary>
public sealed class MuScriptorStatus
{
    public bool Source { get; set; }
    public bool Token { get; set; }
    /// <summary>Weights already downloaded, by size.</summary>
    public Dictionary<string, bool> Weights { get; set; } = [];
    /// <summary>By size: ok (downloaded or downloadable), login (no account), licence (not accepted), offline.</summary>
    public Dictionary<string, string> Access { get; set; } = [];
    public string? Error { get; set; }
    public string? User { get; set; }

    public bool Ready(string size) => Access.GetValueOrDefault(size) == "ok";
    public bool Downloaded(string size) => Weights.GetValueOrDefault(size);
}

/// <summary>Drives <c>tools\vocalai\chartai.py</c> (STRUM drums transcription; bass / guitar / keys from its onsets + Basic Pitch) in the private venv.</summary>
public static class ChartAiRunner
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public static string StrumDir => Path.Combine(VocalAiEnvironment.AiRoot, "strum");
    public static string ScriptPath => Path.Combine(VocalAiEnvironment.ToolsDir, "chartai.py");
    public static bool HasTools => File.Exists(ScriptPath);

    public static async Task<ChartAiCheck> CheckAsync(CancellationToken ct)
    {
        ChartAiCheck? result = null;
        string? lastError = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{ScriptPath}\" check --strum-dir \"{StrumDir}\"", null, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) return;
                if (doc.RootElement.TryGetProperty("done", out _)) result = JsonSerializer.Deserialize<ChartAiCheck>(line, JsonOpts);
                else if (doc.RootElement.TryGetProperty("error", out var err)) lastError = L.Engine(err.GetString());
            });
        return result ?? new ChartAiCheck { Ready = false, Error = lastError ?? L.F($"La comprobación terminó con código {code}") };
    }

    /// <summary>Downloads the STRUM code and checkpoints (≈ 1,6 GB) into <see cref="StrumDir"/>.</summary>
    public static async Task InstallAsync(IProgress<VocalAiProgress> progress, IProgress<string> log, CancellationToken ct)
    {
        string? error = null;
        bool done = false;
        using var only = VocalAiEnvironment.BeginInstall();
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{ScriptPath}\" install --strum-dir \"{StrumDir}\"", log, ct, onStdout: line => Handle(line, progress, log, ref error, ref done));
        if (error is not null) throw new InvalidOperationException(error);
        if (code != 0 || !done) throw new InvalidOperationException(L.F($"La descarga terminó con código {code}. Mira el registro."));
    }

    /// <summary>MuScriptor's state: its code, the Hugging Face account, the weights (asks Hugging Face, a second or two).</summary>
    public static Task<MuScriptorStatus> MuScriptorStatusAsync(CancellationToken ct) => MuScriptorCallAsync("ms-status", null, ct);

    /// <summary>Saves a Hugging Face token for MuScriptor (sent through stdin, never on the command line or the log).</summary>
    public static async Task<MuScriptorStatus> MuScriptorLoginAsync(string token, CancellationToken ct)
    {
        var s = await MuScriptorCallAsync("ms-login", token.Trim(), ct);
        if (s.Error is not null) throw new InvalidOperationException(s.Error);
        s.Token = true;
        return s;
    }

    private static async Task<MuScriptorStatus> MuScriptorCallAsync(string cmd, string? stdin, CancellationToken ct)
    {
        MuScriptorStatus? result = null;
        string? lastError = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe, $"\"{ScriptPath}\" {cmd}", null, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) return;
                if (doc.RootElement.TryGetProperty("done", out _)) result = JsonSerializer.Deserialize<MuScriptorStatus>(line, JsonOpts);
                else if (doc.RootElement.TryGetProperty("error", out var err)) lastError = L.Engine(err.GetString());
            }, stdin: stdin);
        return result ?? new MuScriptorStatus { Error = lastError ?? L.F($"MuScriptor: el proceso terminó con código {code}") };
    }

    /// <summary>The engine choices as chartai.py arguments (only for the parts that are generated).</summary>
    public static string EngineArgs(ChartAiRequest req)
    {
        var a = "";
        if (req.Drums) a += $" --drums-engine {DrumEngines.Normalize(req.DrumEngine)}";
        if (req.Guitar) a += $" --guitar-engine {GuitarEngines.Normalize(req.GuitarEngine)}";
        if (req.Bass)
        {
            var bass = BassEngines.Normalize(req.BassEngine);
            if (bass is BassEngines.Fretformer3 or BassEngines.Fusion) a += $" --bass-engine {bass}";
            else if (bass != BassEngines.Ours) a += " --bass-engine charter";
            if (BassEngines.IsMuScriptor(bass)) a += $" --bass-colour muscriptor --bass-model {BassEngines.Size(bass)}";
        }
        return a;
    }

    public static async Task<ChartAiResult> RunAsync(ChartAiRequest req, IProgress<VocalAiProgress> progress,
                                                     IProgress<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(req.WorkDir);
        try { File.SetAttributes(req.WorkDir, File.GetAttributes(req.WorkDir) | FileAttributes.Hidden); } catch { /* optional */ }
        var outPath = Path.Combine(req.WorkDir, "chartai.json");
        var tempoPath = await WriteContextAsync(req, ct);

        var args = $"\"{ScriptPath}\" run --strum-dir \"{StrumDir}\" --workdir \"{req.WorkDir}\" --out \"{outPath}\" --tempo \"{tempoPath}\"";
        if (req.Drums) args += " --drums";
        if (req.Bass) args += " --bass";
        if (req.Guitar) args += " --guitar";
        if (req.Keys) args += " --keys";
        if (!req.GuitarFill) args += " --no-guitar-fill";
        args += EngineArgs(req);
        if (req.Slides) args += " --slides";
        if (!req.Structure) args += " --no-structure";
        if (req.SectionsPath is { Length: > 0 } sp && File.Exists(sp)) args += $" --sections \"{sp}\"";
        foreach (var a in req.DrumsAudio) args += $" --drums-audio \"{a}\"";
        foreach (var a in req.BassAudio) args += $" --bass-audio \"{a}\"";
        foreach (var a in req.GuitarAudio) args += $" --guitar-audio \"{a}\"";
        foreach (var a in req.KeysAudio) args += $" --keys-audio \"{a}\"";
        foreach (var a in req.MixAudio) args += $" --mix \"{a}\"";

        string? error = null;
        bool done = false;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe, args, log, ct,
            onStdout: line => Handle(line, progress, log, ref error, ref done));
        if (error is not null) throw new InvalidOperationException(error);
        if (code != 0 || !done) throw new InvalidOperationException(L.F($"El proceso terminó con código {code} sin resultado. Mira el registro."));
        return ChartAiResult.Load(outPath);
    }

    private static void Handle(string line, IProgress<VocalAiProgress> progress, IProgress<string> log, ref string? error, ref bool done)
    {
        if (!TryParse(line, out var doc)) { log.Report(line); return; }
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err)) { error = L.Engine(err.GetString()); return; }
        if (root.TryGetProperty("done", out _)) { done = true; return; }
        if (root.TryGetProperty("stage", out var st))
        {
            double pct = root.TryGetProperty("pct", out var p) ? p.GetDouble() : 0;
            string msg = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
            progress.Report(new VocalAiProgress(st.GetString() ?? "", pct, msg));
        }
    }

    private static bool TryParse(string line, out JsonDocument doc)
    {
        doc = null!;
        if (!line.StartsWith('{')) return false;
        try { doc = JsonDocument.Parse(line); return true; }
        catch { return false; }
    }

    // ── choosing the audio ────────────────────────────────────────────

    /// <summary>The song's own stems for an instrument, by Clone Hero stem names.</summary>
    public static List<string> StemsFor(InstrumentType t, IReadOnlyList<string> audioPaths)
    {
        string Name(string p) => Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
        var wanted = t switch
        {
            InstrumentType.Drums => new[] { "drums", "drums_1", "drums_2", "drums_3", "drums_4" },
            InstrumentType.Bass => new[] { "bass" },
            InstrumentType.Guitar => new[] { "guitar" },
            InstrumentType.Keys => new[] { "keys" },
            _ => [],
        };
        var found = audioPaths.Where(p => wanted.Contains(Name(p)) && !VocalAiRunner.IsSilent(p)).ToList();
        // Rock Band conversions keep the bass in rhythm.ogg when there is no bass.ogg
        if (t == InstrumentType.Bass && found.Count == 0)
            found = audioPaths.Where(p => Name(p) == "rhythm" && !VocalAiRunner.IsSilent(p)).ToList();
        return found;
    }

    /// <summary>Tempo map of the loaded chart as (tick, bpm, ms) rows for the Python side.</summary>
    /// <summary>
    /// The chart's context for the engine: tempo map, time signatures and the spans that are sung.
    /// The last two are what the song map is read on — bars for the riffs, singing for telling a verse
    /// from a solo — and both come free from the chart the user already has open.
    /// </summary>
    public static async Task<string> WriteContextAsync(ChartAiRequest req, CancellationToken ct)
    {
        Directory.CreateDirectory(req.WorkDir);
        var path = Path.Combine(req.WorkDir, "tempo.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            ticks_per_beat = req.TicksPerBeat,
            events = req.Tempo.Select(t => new { tick = t.Tick, bpm = Math.Round(t.Bpm, 4), ms = Math.Round(t.Ms, 3) }).ToList(),
            signatures = req.Signatures.Select(s => new { tick = s.Tick, numerator = s.Numerator, denominator = s.Denominator }).ToList(),
            vocals = req.VocalSpans.Select(v => new[] { Math.Round(v.StartMs, 1), Math.Round(v.EndMs, 1) }).ToList(),
        }), ct);
        return path;
    }

    /// <summary>Writes a map for the engine to generate with (what the user corrected in the editor).</summary>
    public static async Task<string> WriteSectionsAsync(string workDir, IEnumerable<ChartAiSection> sections,
                                                        CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        var path = Path.Combine(workDir, "sections-user.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { sections }), ct);
        return path;
    }

    /// <summary>
    /// The song map on its own: <c>chartai.py sections</c> needs neither STRUM nor a GPU (librosa only,
    /// a couple of seconds), so the practice sections of a chart can be filled in without generating
    /// any instrument.
    /// </summary>
    public static async Task<ChartAiSections> SectionsAsync(ChartAiRequest req, IProgress<VocalAiProgress> progress,
                                                            IProgress<string> log, CancellationToken ct)
    {
        var outPath = Path.Combine(req.WorkDir, "sections.json");
        var tempoPath = await WriteContextAsync(req, ct);
        var args = $"\"{ScriptPath}\" sections --workdir \"{req.WorkDir}\" --out \"{outPath}\" --tempo \"{tempoPath}\"";
        foreach (var a in req.MixAudio) args += $" --mix \"{a}\"";
        if (req.GuitarAudio.Count > 0) args += $" --lead \"{req.GuitarAudio[0]}\"";

        string? error = null;
        bool done = false;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe, args, log, ct,
            onStdout: line => Handle(line, progress, log, ref error, ref done));
        if (error is not null) throw new InvalidOperationException(error);
        if (code != 0 || !File.Exists(outPath))
            throw new InvalidOperationException(L.F($"La lectura del mapa terminó con código {code}. Mira el registro."));
        return JsonSerializer.Deserialize<ChartAiSections>(await File.ReadAllTextAsync(outPath, ct), JsonOpts)
               ?? new ChartAiSections();
    }

    /// <summary>Time signatures of the chart as the engine wants them: (tick, numerator, denominator).</summary>
    public static List<(long Tick, int Numerator, int Denominator)> SignatureRows(TempoMap map)
    {
        var rows = new List<(long, int, int)>();
        foreach (var change in map.GetTimeSignatureChanges())
            rows.Add((change.Time, change.Value.Numerator, change.Value.Denominator));
        if (rows.Count == 0 || rows[0].Item1 > 0)
        {
            var first = map.GetTimeSignatureAtTime((MidiTimeSpan)0);
            rows.Insert(0, (0, first.Numerator, first.Denominator));
        }
        return rows;
    }

    public static List<(long Tick, double Bpm, double Ms)> TempoRows(TempoMap map)
    {
        var rows = new List<(long, double, double)>();
        var first = map.GetTempoAtTime((MidiTimeSpan)0).BeatsPerMinute;
        rows.Add((0, first, 0));
        foreach (var change in map.GetTempoChanges())
        {
            if (change.Time <= 0) { rows[0] = (0, change.Value.BeatsPerMinute, 0); continue; }
            rows.Add((change.Time, change.Value.BeatsPerMinute, MidiTime.TicksToMs(map, change.Time)));
        }
        return rows;
    }
}

/// <summary>Turns a <see cref="ChartAiResult"/> into instrument notes on the song's real tempo grid.</summary>
public static class ChartAiImporter
{
    /// <summary>Snap window: a generated note this close to a 1/32 or 1/24 grid line lands on it.</summary>
    public const double SnapWindowMs = 35.0;

    public static Dictionary<Difficulty, List<InstrumentNote>> Build(ChartAiResult result, InstrumentType inst, TempoGrid? grid)
    {
        var outp = new Dictionary<Difficulty, List<InstrumentNote>>();
        var src = result.For(inst);
        foreach (var d in Enum.GetValues<Difficulty>())
        {
            var list = new List<InstrumentNote>();
            if (src is not null && src.TryGetValue(ChartAiResult.DiffKey(d), out var rows))
            {
                foreach (var r in rows.OrderBy(r => r.StartMs).ThenBy(r => r.Lane))
                {
                    var g = r.Exact ? null : grid;
                    double start = Snap(r.StartMs, g);
                    double len = inst == InstrumentType.Drums ? 0 : Math.Max(0, r.LengthMs);
                    if (len > 0)
                    {
                        // sustains end on the grid too; anything shorter than a 1/16 is just a note (the game trims tiny tails anyway)
                        double end = Snap(r.StartMs + len, g);
                        double minLen = grid is null ? 120 : grid.MsPerQuarterAt(start) / 4 - 1;
                        len = end - start >= minLen ? end - start : 0;
                    }
                    list.Add(new InstrumentNote
                    {
                        StartMs = start, DurationMs = len, Lane = r.Lane,
                        IsHopo = r.Hopo, IsStrum = r.Strum && !r.Hopo && inst != InstrumentType.Drums, IsTom = inst == InstrumentType.Drums && r.Tom,
                        Velocity = inst == InstrumentType.Drums ? Math.Clamp(r.Velocity, 2, 127) : 100,
                    });
                }
                // the same lane twice on one grid point collapses to one note
                list = list.GroupBy(n => (n.Lane, Ms: Math.Round(n.StartMs, 1))).Select(g => g.First()).OrderBy(n => n.StartMs).ToList();
            }
            outp[d] = list;
        }
        return outp;
    }

    public static double Snap(double ms, TempoGrid? grid)
    {
        if (grid is null) return ms;
        double a = grid.Snap(ms, 32), b = grid.Snap(ms, 24);
        double best = Math.Abs(a - ms) <= Math.Abs(b - ms) ? a : b;
        return Math.Abs(best - ms) <= SnapWindowMs ? best : ms;
    }
}
