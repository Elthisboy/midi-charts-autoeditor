using System.IO;

namespace MidiLyricEditor.Services;

/// <summary>
/// A short history of the song: every save leaves a dated copy of the notes.mid inside the work
/// data folder (<see cref="SongData"/>, <c>versiones</c>). The .bak next to the file only keeps the last one; this keeps
/// the last few, so an edit that went wrong two saves ago can still be recovered.
/// </summary>
public static class SongVersions
{
    /// <summary>How many copies are kept per song.</summary>
    public const int Keep = 12;

    public static string FolderFor(string songMidiPath)
        => SongData.VersionsDir(Path.GetDirectoryName(Path.GetFullPath(songMidiPath)) ?? ".");

    /// <summary>One saved version: its file, when it was made and how big it is.</summary>
    public sealed record Version(string Path, DateTime When, long Bytes)
    {
        public string Label => $"{When:dd/MM/yyyy HH:mm:ss}  ·  {Bytes / 1024.0:0.0} KB";
    }

    /// <summary>
    /// Copies the file just saved into the history and trims the oldest ones. Returns the saved
    /// version that holds the file as it is now (the newest one when nothing changed), or null.
    /// </summary>
    public static string? Snapshot(string songMidiPath)
    {
        try
        {
            if (!File.Exists(songMidiPath)) return null;
            var dir = FolderFor(songMidiPath);
            Directory.CreateDirectory(dir);
            // nothing changed since the last copy: no point in keeping another one
            var latest = List(songMidiPath).FirstOrDefault();
            var info = new FileInfo(songMidiPath);
            if (latest is not null && latest.Bytes == info.Length && SameBytes(latest.Path, songMidiPath)) return latest.Path;

            var name = Path.GetFileNameWithoutExtension(songMidiPath);
            var target = Path.Combine(dir, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.mid");
            for (int i = 2; File.Exists(target) && i < 20; i++)   // several saves in the same second
                target = Path.Combine(dir, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}-{i}.mid");
            File.Copy(songMidiPath, target, overwrite: true);
            File.SetLastWriteTime(target, DateTime.Now);     // the copy keeps the original's date: the history is ordered by when it was saved
            foreach (var old in List(songMidiPath).Skip(Keep))
                try { File.Delete(old.Path); } catch { /* it will go next time */ }
            return File.Exists(target) ? target : null;
        }
        catch (Exception ex) { AppLog.Write("versions: " + ex.Message); return null; }
    }

    private static bool SameBytes(string a, string b)
    {
        try
        {
            var x = File.ReadAllBytes(a);
            var y = File.ReadAllBytes(b);
            return x.AsSpan().SequenceEqual(y);
        }
        catch { return false; }
    }

    /// <summary>The saved versions of a song, newest first.</summary>
    public static List<Version> List(string songMidiPath)
    {
        try
        {
            var dir = FolderFor(songMidiPath);
            if (!Directory.Exists(dir)) return [];
            return Directory.GetFiles(dir, "*.mid")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime)
                .Select(f => new Version(f.FullName, f.LastWriteTime, f.Length))
                .ToList();
        }
        catch { return []; }
    }

    /// <summary>
    /// Puts a saved version back in place of the song (the current file is snapshotted first, so
    /// restoring can itself be undone).
    /// </summary>
    public static void Restore(string songMidiPath, string versionPath)
    {
        Snapshot(songMidiPath);
        File.Copy(versionPath, songMidiPath, overwrite: true);
    }
}
