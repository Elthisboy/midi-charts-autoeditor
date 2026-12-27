using System.IO;

namespace MidiLyricEditor.Services;

/// <summary>
/// Where the app keeps its own files (settings, log, crash log).
///
/// Normal install: <c>%APPDATA%\MidiLyricEditor</c>.
/// Portable (a <c>portable.txt</c> next to the exe, as in the USB build): a <c>data</c> folder
/// beside the program, so the whole thing travels on the stick and leaves nothing behind.
/// If that folder cannot be written (read-only stick), it falls back to %APPDATA% instead of
/// losing the preferences.
/// </summary>
public static class AppPaths
{
    /// <summary>Folder the exe runs from.</summary>
    public static string AppDir => AppContext.BaseDirectory;

    /// <summary>True when the build is marked portable (a «portable.txt» file next to the exe).</summary>
    public static bool IsPortable => File.Exists(Path.Combine(AppDir, "portable.txt"));

    private static string? _dataDir;

    /// <summary>Folder for settings.json, app.log and crash.log.</summary>
    public static string DataDir => _dataDir ??= Resolve();

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LogFile      => Path.Combine(DataDir, "app.log");
    public static string CrashLogFile => Path.Combine(DataDir, "crash.log");

    /// <summary>True when the settings live next to the program (portable and writable).</summary>
    public static bool UsingPortableData => IsPortable && DataDir.StartsWith(AppDir, StringComparison.OrdinalIgnoreCase);

    private static string Roaming =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Edition.FolderName);

    private static string Resolve()
    {
        if (IsPortable)
        {
            var dir = Path.Combine(AppDir, "data");
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".write");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return dir;
            }
            catch { /* read-only USB stick or protected folder: use the user profile */ }
        }
        return Roaming;
    }
}
