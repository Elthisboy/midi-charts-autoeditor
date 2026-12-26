using System.IO;

namespace MidiLyricEditor.Services;

/// <summary>
/// What the editor keeps about a song besides its own files: the AI work files (stems, pitch,
/// generated charts), the saved versions of the notes.mid and the audio replaced or cut. It lives in
/// the editor's data folder (<c>%APPDATA%\MidiLyricEditor\canciones\&lt;song&gt;-&lt;key&gt;</c>, or
/// next to the program in the portable build), never inside the song: YARG and Clone Hero do not
/// look into subfolders of a folder with a chart and list every song that has one as an error
/// («Loose chart files halted all traversal into the subdirectories at this location»).
///
/// Songs edited by older versions have those files in <c>.mle</c>, <c>original</c> and
/// <c>opus_original</c> inside the song folder; <see cref="Migrate"/> moves them here.
/// </summary>
public static class SongData
{
    /// <summary>The subfolders older versions made inside the song folder.</summary>
    public const string OldWorkFolder = ".mle", OldAudioBackup = "original", OldOpusBackup = "opus_original";

    public const string VersionsFolder = "versiones", AudioBackupFolder = "original", OpusBackupFolder = "opus_original";

    /// <summary>Test hook: where the data folders go (default: the app's data folder).</summary>
    public static string? RootOverride { get; set; }

    public static string Root => RootOverride ?? Path.Combine(AppPaths.DataDir, "canciones");

    /// <summary>The data folder of the song in <paramref name="songFolder"/> (created on demand).</summary>
    public static string DirFor(string songFolder)
    {
        var full = Path.GetFullPath(songFolder).TrimEnd('\\', '/');
        var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..10].ToLowerInvariant();
        var name = new string(Path.GetFileName(full).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();
        if (name.Length > 60) name = name[..60].Trim();
        var dir = Path.Combine(Root, $"{name}-{key}");
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            // so a person browsing the data folder knows which song it belongs to
            try { File.WriteAllText(Path.Combine(dir, "cancion.txt"), full + Environment.NewLine); } catch { /* only a hint */ }
        }
        return dir;
    }

    /// <summary>The data folder of the song whose chart is <paramref name="songFilePath"/>.</summary>
    public static string DirForFile(string songFilePath) => DirFor(Path.GetDirectoryName(Path.GetFullPath(songFilePath)) ?? ".");

    public static string VersionsDir(string songFolder) => Path.Combine(DirFor(songFolder), VersionsFolder);
    public static string AudioBackupDir(string songFolder) => Path.Combine(DirFor(songFolder), AudioBackupFolder);
    public static string OpusBackupDir(string songFolder) => Path.Combine(DirFor(songFolder), OpusBackupFolder);

    // ── what the chart was in sync with ───────────────────────────────

    /// <summary>
    /// One replacement or cut of the audio: the old audio (now in <c>original</c>) and a copy of the
    /// chart as it was then, in sync with that audio. «Re-sincronizar» compares the two recordings
    /// and moves the chart the way the music moved.
    /// </summary>
    public sealed record AudioChange(DateTime When, List<string> OldAudio, string ChartBefore);

    private const string SyncFolder = "sincronia", SyncFile = "sincronia.json";

    /// <summary>Notes an audio change. <paramref name="chartBefore"/> is copied (the version history forgets old copies).</summary>
    public static void RecordAudioChange(string songFolder, IEnumerable<string> oldAudio, string chartBefore)
    {
        try
        {
            var audio = oldAudio.Where(f => BackupExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())
                                            && !f.EndsWith(".chart", StringComparison.OrdinalIgnoreCase)
                                            && !f.EndsWith(".mid", StringComparison.OrdinalIgnoreCase)).ToList();
            if (audio.Count == 0 || !File.Exists(chartBefore)) return;
            var dir = Path.Combine(DirFor(songFolder), SyncFolder);
            Directory.CreateDirectory(dir);
            var copy = Path.Combine(dir, $"antes-{DateTime.Now:yyyyMMdd-HHmmss}.mid");
            File.Copy(chartBefore, copy, overwrite: true);
            var list = ReadChanges(songFolder);
            list.Add(new AudioChange(DateTime.Now, audio, copy));
            File.WriteAllText(Path.Combine(DirFor(songFolder), SyncFile),
                System.Text.Json.JsonSerializer.Serialize(list, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { AppLog.Write($"song data: sync record: {ex.Message}"); }
    }

    private static List<AudioChange> ReadChanges(string songFolder)
    {
        try
        {
            var path = Path.Combine(DirFor(songFolder), SyncFile);
            if (!File.Exists(path)) return [];
            return System.Text.Json.JsonSerializer.Deserialize<List<AudioChange>>(File.ReadAllText(path)) ?? [];
        }
        catch { return []; }
    }

    /// <summary>
    /// The last audio change whose files are still there. Songs changed before this was recorded:
    /// the newest backup audio and the version saved right before the change (the history keeps two
    /// copies made in the same second, before and after).
    /// </summary>
    public static AudioChange? LastAudioChange(string songFolder)
    {
        var known = ReadChanges(songFolder).LastOrDefault(c => File.Exists(c.ChartBefore) && c.OldAudio.All(File.Exists));
        if (known is not null) return known;
        try
        {
            var backup = AudioBackupDir(songFolder);
            if (!Directory.Exists(backup)) return null;
            var audio = Directory.GetFiles(backup)
                .Where(f => new[] { ".ogg", ".mp3", ".wav" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Select(f => (Path: f, Copy: CopyNumber(f)))
                .ToList();
            if (audio.Count == 0) return null;
            int newest = audio.Max(a => a.Copy);
            var files = audio.Where(a => a.Copy == newest).Select(a => a.Path).ToList();

            var versions = Directory.Exists(VersionsDir(songFolder))
                ? Directory.GetFiles(VersionsDir(songFolder), "*.mid").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
            var pair = versions.Where(v => versions.Contains(v + "-2")).OrderByDescending(v => v, StringComparer.Ordinal).FirstOrDefault();
            if (pair is null) return null;
            var stamp = pair[^15..];
            DateTime.TryParseExact(stamp, "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.None, out var when);
            return new AudioChange(when, files, Path.Combine(VersionsDir(songFolder), pair + ".mid"));
        }
        catch { return null; }
    }

    /// <summary>«song-3.mp3» → 3, «song.mp3» → 1: the backups of a later change get a higher number.</summary>
    private static int CopyNumber(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        int dash = stem.LastIndexOf('-');
        return dash > 0 && int.TryParse(stem[(dash + 1)..], out var n) ? n : 1;
    }

    /// <summary>True when the song folder still has subfolders made by an older version.</summary>
    public static bool NeedsMigration(string songFolder) =>
        Directory.Exists(Path.Combine(songFolder, OldWorkFolder)) ||
        IsOurBackup(Path.Combine(songFolder, OldAudioBackup)) ||
        IsOurBackup(Path.Combine(songFolder, OldOpusBackup));

    /// <summary>
    /// Moves <c>.mle</c>, <c>original</c> and <c>opus_original</c> out of the song folder into its
    /// data folder (an <c>original</c> folder is only taken when it holds nothing but audio and charts,
    /// as the editor leaves it). Returns how many files were moved. Never throws: a file that cannot be
    /// moved stays where it was.
    /// </summary>
    public static int Migrate(string songFolder)
    {
        int moved = 0;
        try
        {
            if (!NeedsMigration(songFolder)) return 0;
            var dir = DirFor(songFolder);
            var work = Path.Combine(songFolder, OldWorkFolder);
            if (Directory.Exists(work)) moved += MoveTree(work, dir);
            foreach (var (old, target) in new[] { (OldAudioBackup, AudioBackupFolder), (OldOpusBackup, OpusBackupFolder) })
            {
                var path = Path.Combine(songFolder, old);
                if (IsOurBackup(path)) moved += MoveTree(path, Path.Combine(dir, target));
            }
            if (moved > 0) AppLog.Write($"song data: moved {moved} files out of {songFolder} → {dir}");
        }
        catch (Exception ex) { AppLog.Write($"song data: {songFolder}: {ex.Message}"); }
        return moved;
    }

    /// <summary>Every song folder under <paramref name="root"/> that still needs <see cref="Migrate"/>.</summary>
    public static List<string> FindOld(string root, CancellationToken ct = default)
    {
        var found = new List<string>();
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = stack.Pop();
            try
            {
                if (NeedsMigration(dir)) found.Add(dir);
                if (depth >= 6) continue;
                foreach (var child in Directory.GetDirectories(dir))
                {
                    var name = Path.GetFileName(child);
                    if (name.StartsWith('.') || name.Equals(OldAudioBackup, StringComparison.OrdinalIgnoreCase)
                        || name.Equals(OldOpusBackup, StringComparison.OrdinalIgnoreCase)) continue;
                    stack.Push((child, depth + 1));
                }
            }
            catch { /* no permission: skip that branch */ }
        }
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    private static readonly string[] BackupExtensions = [".ogg", ".mp3", ".wav", ".opus", ".flac", ".m4a", ".chart", ".mid"];

    /// <summary>A backup folder as the editor leaves it: files only, all of them audio or charts.</summary>
    private static bool IsOurBackup(string path)
    {
        if (!Directory.Exists(path)) return false;
        try
        {
            if (Directory.GetDirectories(path).Length > 0) return false;
            var files = Directory.GetFiles(path);
            return files.Length > 0 && files.All(f => BackupExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
        }
        catch { return false; }
    }

    /// <summary>Moves every file of <paramref name="from"/> into <paramref name="to"/> (keeping both when names clash) and removes what is left empty.</summary>
    private static int MoveTree(string from, string to)
    {
        int moved = 0;
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            try
            {
                var target = FreeName(to, Path.GetFileName(file));
                File.Move(file, target);           // another drive: copy + delete, done by File.Move
                moved++;
            }
            catch (Exception ex) { AppLog.Write($"song data: {file}: {ex.Message}"); }
        }
        foreach (var sub in Directory.GetDirectories(from))
            moved += MoveTree(sub, Path.Combine(to, Path.GetFileName(sub)));
        try
        {
            if (!Directory.EnumerateFileSystemEntries(from).Any()) Directory.Delete(from);
        }
        catch (Exception ex) { AppLog.Write($"song data: {from}: {ex.Message}"); }
        return moved;
    }

    private static string FreeName(string folder, string name)
    {
        var target = Path.Combine(folder, name);
        if (!File.Exists(target)) return target;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 2; i < 1000; i++)
        {
            target = Path.Combine(folder, $"{stem}-{i}{ext}");
            if (!File.Exists(target)) return target;
        }
        return Path.Combine(folder, $"{stem}-{Guid.NewGuid():N}{ext}");
    }
}
