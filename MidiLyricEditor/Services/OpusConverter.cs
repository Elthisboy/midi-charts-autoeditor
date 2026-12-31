using System.IO;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.Services;

/// <summary>
/// Songs that ship .opus stems (YARG accepts them, Clone Hero and this editor's player do not):
/// converts each one to .ogg (Vorbis) next to it with the AI engine's Python (libopusfile +
/// libvorbis) and moves the original into <c>opus_original</c> in the song's data folder (<see cref="SongData"/>).
/// </summary>
public static class OpusConverter
{
    public const string BackupFolder = "opus_original";

    /// <summary>The .opus files of a song folder that have no .ogg twin yet.</summary>
    public static List<string> FindPending(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.GetFiles(folder, "*.opus")
            .Where(p => !File.Exists(Path.ChangeExtension(p, ".ogg")))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool CanConvert => VocalAiEnvironment.HasTools && File.Exists(VocalAiEnvironment.PythonExe);

    /// <summary>Converts every file; returns the .ogg paths written. Originals end up in <see cref="BackupFolder"/>.</summary>
    public static async Task<List<string>> ConvertAsync(IReadOnlyList<string> opusFiles, IProgress<string>? progress, CancellationToken ct)
    {
        if (!CanConvert)
            throw new InvalidOperationException(L.T("Para convertir .opus hace falta el motor de IA: instálalo desde IA → Instalar la IA."));
        if (!VocalAiEnvironment.IsInstalled)
        {
            progress?.Report(L.T("Actualizando el motor de IA (hace falta el conversor de .opus)…"));
            await VocalAiEnvironment.InstallAsync(new Progress<string>(l => progress?.Report(l)), ct);
        }
        var written = new List<string>();
        for (int i = 0; i < opusFiles.Count; i++)
        {
            var src = opusFiles[i];
            var dst = Path.ChangeExtension(src, ".ogg");
            progress?.Report(L.F($"Convirtiendo {Path.GetFileName(src)} a .ogg ({i + 1} de {opusFiles.Count})…"));
            string? error = null;
            bool done = false;
            int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
                $"\"{VocalAiEnvironment.ScriptPath}\" convert --in \"{src}\" --out \"{dst}\"", null, ct,
                onStdout: line =>
                {
                    if (!line.StartsWith('{')) return;
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("error", out var e)) error = L.Engine(e.GetString());
                        else if (doc.RootElement.TryGetProperty("done", out _)) done = true;
                    }
                    catch { /* not ours */ }
                });
            if (error is not null || code != 0 || !done || !File.Exists(dst))
                throw new InvalidOperationException(error ?? L.F($"La conversión de {Path.GetFileName(src)} terminó con código {code}."));
            written.Add(dst);
            try
            {
                var backup = SongData.OpusBackupDir(Path.GetDirectoryName(src)!);
                Directory.CreateDirectory(backup);
                var target = Path.Combine(backup, Path.GetFileName(src));
                if (File.Exists(target)) File.Delete(target);
                File.Move(src, target);
            }
            catch (Exception ex) { AppLog.Write($"opus: could not move {src}: {ex.Message}"); }
        }
        return written;
    }
}
