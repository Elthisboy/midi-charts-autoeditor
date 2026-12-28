using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MidiLyricEditor.Services.VocalAi;

public enum AiState { Unknown, Ok, Missing, Outdated, Broken }

/// <summary>One thing the quick installer can put in place.</summary>
/// <param name="Id">The id of tools/vocalai/installer.py; «engine» and «url» are installed from here.</param>
/// <param name="DownloadMb">Approximate download.</param>
/// <param name="DiskMb">Approximate room it needs while it is being installed.</param>
/// <param name="Recommended">Ticked at first: what the default options of the generators use.</param>
public sealed record AiComponent(string Id, string Group, string Name, string What, int DownloadMb, int DiskMb, bool Recommended = true);

/// <summary>State of one component as <c>vocalai.py models --check</c> reports it.</summary>
public sealed record AiComponentState([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("state")] string State,
                                      [property: JsonPropertyName("mb")] double Mb);

/// <summary>
/// The engine, the downloader and every model the generators fetch on first use, in one list. Each one is
/// installed by the same code a generation runs, so nothing is downloaded twice.
/// </summary>
public static class AiInstaller
{
    public const string Engine = "engine", UrlTools = "url", Strum = "strum";

    public static readonly IReadOnlyList<AiComponent> Components =
    [
        new(Engine, "Base", "Motor de IA", "Python, PyTorch y los programas que usan los modelos. Hace falta para todo lo demás.", 3000, 16000),
        new(UrlTools, "Base", "Descargador de YouTube y Spotify", "yt-dlp y ffmpeg: crear canciones desde un enlace.", 45, 150),
        new("demucs", "Base", "Separador de instrumentos", "Demucs: saca la voz, la batería, el bajo, la guitarra y el teclado de la mezcla.", 392, 392),
        new("beat", "Base", "Pulso de la canción", "Beat This!: tempo y compases de una canción nueva.", 81, 81),
        new("align-es", "Voz", "Letra en español", "wav2vec2: coloca cada sílaba en su momento.", 1262, 1262),
        new("align-en", "Voz", "Letra en inglés", "wav2vec2: lo mismo para las canciones en inglés.", 1262, 1262),
        new("rmvpe", "Voz", "Tono de la voz", "RMVPE: la melodía que se canta.", 340, 720),
        new("some", "Voz", "Notas de la voz", "SOME: dónde empieza y acaba cada nota.", 430, 910),
        new("karaoke", "Voz", "Voz principal y coros", "RoFormer: separa al cantante de los coros, para las armonías.", 913, 913),
        new("singers", "Voz", "Reconocer cantantes", "ECAPA: distingue quién canta en un dueto.", 89, 89),
        new("duet", "Voz", "Dúos de hombre y mujer", "RoFormer: separa las dos voces cuando cantan un hombre y una mujer.", 527, 527),
        new(Strum, "Instrumentos", "STRUM", "Ataques de batería, bajo, guitarra y teclado: el generador de instrumentos no arranca sin él.", 1560, 1600),
        new("mert", "Instrumentos", "MERT", "Lo que escucha el modelo propio, que hace el bajo y la batería junto con Fretformer 3.", 378, 378),
        new("fretformer3", "Instrumentos", "Fretformer 3", "Guitarra, bajo y batería (incluye Node.js si no lo tienes). Uso no comercial. Built with Autochart.", 1500, 1900),
    ];

    /// <summary>Something was installed: the open windows of the generators look at the engine again.</summary>
    public static event Action? Changed;
    public static void RaiseChanged() => Changed?.Invoke();

    public static AiState EngineState() => VocalAiEnvironment.IsInstalled ? AiState.Ok
        : !File.Exists(VocalAiEnvironment.PythonExe) ? AiState.Missing
        : File.Exists(VocalAiEnvironment.StampPath) ? AiState.Outdated : AiState.Broken;

    public static AiState ParseState(string s) => s switch
    {
        "ok" => AiState.Ok, "missing" => AiState.Missing, "outdated" => AiState.Outdated, "broken" => AiState.Broken, _ => AiState.Unknown,
    };

    /// <summary>Every component's state. Without Python the models cannot be looked at: they count as missing.</summary>
    public static async Task<Dictionary<string, (AiState State, double Mb)>> CheckAsync(CancellationToken ct)
    {
        var all = Components.ToDictionary(c => c.Id, c => (AiState.Missing, (double)c.DownloadMb));
        var engine = EngineState();
        all[Engine] = (engine, engine == AiState.Ok ? 0 : all[Engine].Item2);
        if (!File.Exists(VocalAiEnvironment.PythonExe)) return all;
        try
        {
            var done = await CallAsync("--check", null, null, ct);
            foreach (var s in JsonSerializer.Deserialize<List<AiComponentState>>(done.GetProperty("components").GetRawText()) ?? [])
                if (all.ContainsKey(s.Id)) all[s.Id] = (ParseState(s.State), s.Mb);
        }
        catch (InvalidOperationException ex) { AppLog.Error("ai check", ex); }      // a half-removed Python: everything to install
        if (await VocalAiRunner.UrlToolsReadyAsync(ct)) all[UrlTools] = (AiState.Ok, 0);
        return all;
    }

    public static async Task InstallAsync(string id, IProgress<VocalAiProgress> progress, IProgress<string> log, CancellationToken ct)
    {
        switch (id)
        {
            case Engine: await VocalAiEnvironment.InstallAsync(log, ct, progress); break;
            case UrlTools:
                progress.Report(new VocalAiProgress(id, 10, "Instalando yt-dlp y ffmpeg…"));
                await VocalAiEnvironment.InstallUrlToolsAsync(log, ct);
                break;
            case Strum: await ChartAiRunner.InstallAsync(progress, log, ct); break;
            default:
                using (VocalAiEnvironment.BeginInstall()) await CallAsync($"--install {id}", progress, log, ct);
                break;
        }
    }

    private static async Task<JsonElement> CallAsync(string args, IProgress<VocalAiProgress>? progress, IProgress<string>? log, CancellationToken ct)
    {
        JsonElement? result = null;
        string? error = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe, $"\"{VocalAiEnvironment.ScriptPath}\" models {args}", log, ct,
            onStdout: line =>
            {
                JsonElement root;
                try { root = JsonDocument.Parse(line).RootElement; }
                catch (JsonException) { return; }
                if (root.ValueKind != JsonValueKind.Object) return;
                if (root.TryGetProperty("done", out _)) result = root;
                else if (root.TryGetProperty("error", out var e)) error = e.GetString();
                else if (root.TryGetProperty("stage", out var st))
                    progress?.Report(new VocalAiProgress(st.GetString() ?? "", root.GetProperty("pct").GetDouble(), root.GetProperty("msg").GetString() ?? ""));
            });
        return result ?? throw new InvalidOperationException(error ?? $"El proceso terminó con código {code}. Mira el registro.");
    }

    /// <summary>The name of the NVIDIA card, null when there is none.</summary>
    public static async Task<string?> GpuAsync(CancellationToken ct)
    {
        string? name = null;
        try { await VocalAiEnvironment.RunAsync("nvidia-smi", "--query-gpu=name --format=csv,noheader", null, ct, onStdout: l => name ??= l.Trim()); }
        catch (System.ComponentModel.Win32Exception) { }
        return string.IsNullOrEmpty(name) || name.Contains("failed", StringComparison.OrdinalIgnoreCase) ? null : name;
    }

    /// <summary>Free bytes on the drive of the AI folder (null when it cannot be told).</summary>
    public static long? FreeBytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(VocalAiEnvironment.AiRoot))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }
}
