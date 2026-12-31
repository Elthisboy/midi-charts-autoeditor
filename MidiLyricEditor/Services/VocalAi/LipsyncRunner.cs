using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MidiLyricEditor.Services.VocalAi;

/// <summary>What <c>tools\vocalai\lipsync_gen.py</c> did (its one JSON line on stdout).</summary>
public sealed class LipsyncResult
{
    /// <summary>written · would_write · own_lipsync · no_vocals · no_midi · error</summary>
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("own")] public string? OwnFile { get; set; }
    [JsonPropertyName("language")] public string? Language { get; set; }
    /// <summary>song.ini · letra · elegido</summary>
    [JsonPropertyName("language_reason")] public string? LanguageReason { get; set; }
    [JsonPropertyName("engine")] public string? Engine { get; set; }
    [JsonPropertyName("words")] public int Words { get; set; }
    [JsonPropertyName("known")] public int Known { get; set; }
    [JsonPropertyName("notes")] public int Notes { get; set; }
    [JsonPropertyName("frames")] public int Frames { get; set; }
    [JsonPropertyName("seconds")] public double Seconds { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }

    public bool Written => Status == "written";

    /// <summary>One line in Spanish for a toast / the status bar.</summary>
    public string Describe() => Status switch
    {
        "written" => L.F($"Lipsync para YARG generado ({LanguageName}{(LanguageReason == "song.ini" ? L.T(", según song.ini") : LanguageReason == "letra" ? L.T(", detectado por la letra") : "")}): {LipsyncRunner.GeneratedFileName}."),
        "would_write" => L.F($"Se generaría el lipsync ({LanguageName})."),
        "own_lipsync" => L.F($"La canción ya tiene lipsync propio ({OwnFile}): no se toca."),
        "no_vocals" => L.T("No hay notas de voz (PART VOCALS / HARM1): no se genera lipsync."),
        "no_midi" => L.T("No hay notes.mid: no se genera lipsync."),
        _ => L.X("No se pudo generar el lipsync: {0}", Error ?? Status),
    };

    public string LanguageName => Language switch { "es" => L.T("español"), "en" => L.T("inglés"), _ => Language ?? "?" };
}

/// <summary>
/// Lipsync for YARG: <c>generated-lipsync.milo_xbox</c> in the song folder, made by yarg-lipsync (MIT,
/// vendored in <c>tools\vocalai\lipsync</c>) from the lyrics and vocal notes, in English (CMU dictionary) or
/// Spanish (own spelling rules). Runs in the AI Python environment but needs only numpy and mido, so it takes
/// about a second. A song with lipsync of its own (.milo_xbox / .milo_ps3 / .milo_wii / .milo / .voc) is never
/// touched — the check is made here and again in Python.
/// </summary>
public static class LipsyncRunner
{
    public const string GeneratedFileName = "generated-lipsync.milo_xbox";
    private static readonly string[] LipsyncEndings = [".milo_xbox", ".milo_ps3", ".milo_wii", ".milo", ".voc"];

    public static string ScriptPath => System.IO.Path.Combine(VocalAiEnvironment.ToolsDir, "lipsync_gen.py");

    /// <summary>The Python environment exists (it has numpy and mido) and the script ships with the app.</summary>
    public static bool IsAvailable => File.Exists(VocalAiEnvironment.PythonExe) && File.Exists(ScriptPath);

    /// <summary>A lipsync file in the folder that is not ours (null = none).</summary>
    public static string? OwnLipsyncFile(string? folder)
    {
        if (folder is null || !Directory.Exists(folder)) return null;
        foreach (var f in Directory.EnumerateFiles(folder))
        {
            var name = System.IO.Path.GetFileName(f);
            if (name.Equals(GeneratedFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (LipsyncEndings.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return name;
        }
        return null;
    }

    /// <summary>"auto" · "es" · "en"</summary>
    public static string NormalizeLanguage(string? s) => s is "es" or "en" ? s : "auto";

    /// <summary>
    /// Writes <see cref="GeneratedFileName"/> into <paramref name="songFolder"/> (replacing an earlier generated one).
    /// <paramref name="midiPath"/>: the chart to read (default the folder's notes.mid) — the editor passes a copy
    /// of the current, maybe unsaved, chart.
    /// </summary>
    public static async Task<LipsyncResult> RunAsync(string songFolder, string? midiPath = null, string language = "auto",
                                                     string engine = "network", IProgress<string>? log = null,
                                                     CancellationToken ct = default)
    {
        if (OwnLipsyncFile(songFolder) is { } own) return new LipsyncResult { Status = "own_lipsync", OwnFile = own };
        if (!IsAvailable)
            return new LipsyncResult { Status = "error", Error = L.T("hace falta el motor de IA (se instala desde «Generar la voz con IA»).") };

        var args = $"\"{ScriptPath}\" \"{songFolder.TrimEnd('\\')}\" --language {NormalizeLanguage(language)} --engine {(engine == "rules" ? "rules" : "network")}";
        if (midiPath is not null) args += $" --midi \"{midiPath}\"";
        string? last = null;
        var errors = new List<string>();
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe, args,
            new DirectProgress(l => { lock (errors) errors.Add(l); log?.Report(l); }), ct,
            onStdout: l => { if (l.TrimStart().StartsWith('{')) last = l; });
        LipsyncResult? result = null;
        if (last is not null)
        {
            try { result = JsonSerializer.Deserialize<LipsyncResult>(last); }
            catch (JsonException) { /* reported below */ }
        }
        result ??= new LipsyncResult { Status = "error", Error = errors.LastOrDefault() ?? L.F($"código {code}") };
        AppLog.Write($"lipsync: {songFolder} → {result.Status} {result.Language} {result.Error}");
        return result;
    }

    /// <summary>Reports on the calling thread (Progress&lt;T&gt; would post after the process is gone).</summary>
    private sealed class DirectProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
