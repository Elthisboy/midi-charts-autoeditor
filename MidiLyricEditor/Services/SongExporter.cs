using System.IO;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>What to write into the export folder (a playable copy of the song for Clone Hero / YARG).</summary>
public sealed class ExportOptions
{
    public required string DestinationFolder { get; init; }
    public required SongIni Ini { get; init; }
    public bool CopyAudio { get; init; } = true;
    public bool CopyImagesAndVideo { get; init; } = true;
    public bool CopyOtherFiles { get; init; } = true;
    public bool IncludeChart { get; init; }
}

public sealed class ExportReport
{
    public string Folder { get; init; } = "";
    public List<string> Copied { get; } = [];
    public List<string> Skipped { get; } = [];
    public long Bytes { get; set; }
}

/// <summary>
/// Builds a self-contained song folder: the current chart as notes.mid (with all edits),
/// the song.ini with the edited metadata, and the audio / art / extra files copied from the
/// source folder. The source folder is never modified.
/// </summary>
public static class SongExporter
{
    private static readonly string[] AudioExt = [".ogg", ".opus", ".mp3", ".wav", ".flac"];
    public static bool IsAudio(string path) => AudioExt.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    private static readonly string[] MediaExt = [".png", ".jpg", ".jpeg", ".webm", ".mp4", ".avi", ".mpeg", ".mpg", ".ogv"];

    /// <summary>
    /// Exports. <paramref name="writeMidi"/> writes the current chart to the given path
    /// (the caller owns the MIDI model).
    /// </summary>
    public static ExportReport Export(string? sourceFolder, ExportOptions o, Action<string> writeMidi)
    {
        var dest = Path.GetFullPath(o.DestinationFolder);
        if (sourceFolder is not null && string.Equals(Path.GetFullPath(sourceFolder).TrimEnd('\\'), dest.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.T("La carpeta de destino es la misma que la de la canción: elige otra."));
        Directory.CreateDirectory(dest);
        var report = new ExportReport { Folder = dest };

        var midiPath = Path.Combine(dest, "notes.mid");
        writeMidi(midiPath);
        report.Copied.Add("notes.mid");
        report.Bytes += new FileInfo(midiPath).Length;

        var iniPath = Path.Combine(dest, "song.ini");
        o.Ini.Save(iniPath);
        report.Copied.Add("song.ini");

        if (sourceFolder is not null && Directory.Exists(sourceFolder))
        {
            foreach (var file in Directory.GetFiles(sourceFolder))
            {
                var name = Path.GetFileName(file);
                var ext = Path.GetExtension(file).ToLowerInvariant();
                bool copy;
                if (name.Equals("notes.mid", StringComparison.OrdinalIgnoreCase) || name.Equals("song.ini", StringComparison.OrdinalIgnoreCase))
                    copy = false;
                else if (ext == ".bak" || name.StartsWith('.'))
                    copy = false;
                else if (ext == ".chart")
                    copy = o.IncludeChart;
                else if (AudioExt.Contains(ext))
                    copy = o.CopyAudio;
                else if (MediaExt.Contains(ext))
                    copy = o.CopyImagesAndVideo;
                else
                    copy = o.CopyOtherFiles;

                if (!copy) { report.Skipped.Add(name); continue; }
                var target = Path.Combine(dest, name);
                File.Copy(file, target, overwrite: true);
                report.Copied.Add(name);
                report.Bytes += new FileInfo(target).Length;
            }
        }
        return report;
    }

    /// <summary>"Artist - Name" made safe for a folder name.</summary>
    public static string SuggestFolderName(string? artist, string? name)
    {
        var a = (artist ?? "").Trim();
        var n = (name ?? "").Trim();
        var s = a.Length > 0 && n.Length > 0 ? $"{a} - {n}" : n.Length > 0 ? n : a.Length > 0 ? a : "cancion";
        // readable instead of «__»: «A / B» → «A - B», «AC/DC» → «AC-DC», «¿Qué?» keeps its words
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+[/\\|]+\s+|:\s+", " - ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[/\\|:]+", "-").Replace('"', '\'');
        s = string.Concat(s.Split(Path.GetInvalidFileNameChars()));
        return s.Trim().TrimEnd('.');
    }

    /// <summary>
    /// A 0–6 difficulty rating from the Expert note density (notes per second): what song.ini
    /// <c>diff_*</c> keys expect. Rough, but better than the "?" the game shows for -1.
    /// </summary>
    public static int EstimateIntensity(InstrumentTrack track)
    {
        var expert = track.NotesByDifficulty[Difficulty.Expert];
        if (expert.Count == 0) return 0;
        double span = (expert.Max(n => n.EndMs) - expert.Min(n => n.StartMs)) / 1000.0;
        if (span <= 1) return 0;
        double nps = expert.Count / span;
        return nps switch { < 1.5 => 0, < 2.5 => 1, < 3.5 => 2, < 5 => 3, < 7 => 4, < 9.5 => 5, _ => 6 };
    }

    /// <summary>Duration of the longest audio file in the folder, in ms (for song_length), or null.</summary>
    public static long? SongLengthMs(string? folder)
    {
        if (folder is null || !Directory.Exists(folder)) return null;
        long best = 0;
        foreach (var f in Directory.GetFiles(folder))
        {
            if (!AudioExt.Contains(Path.GetExtension(f).ToLowerInvariant())) continue;
            try
            {
                using var r = WaveformService.OpenReader(f);
                best = Math.Max(best, (long)r.TotalTime.TotalMilliseconds);
            }
            catch { /* unreadable file: ignore */ }
        }
        return best > 0 ? best : null;
    }
}
