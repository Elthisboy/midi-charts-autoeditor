using System.IO;

namespace MidiLyricEditor.Services;

/// <summary>
/// Tiny diagnostic log: %APPDATA%\MidiLyricEditor\app.log (Ayuda → Abrir carpeta de registros).
/// Audio transport, loading and errors are written here so problems can be traced after the fact.
/// Best-effort: never throws, trimmed when it grows past ~1 MB.
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private const long MaxBytes = 1_000_000;

    public static string Path => AppPaths.LogFile;

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var dir = System.IO.Path.GetDirectoryName(Path)!;
                Directory.CreateDirectory(dir);
                var fi = new FileInfo(Path);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    // keep the second half of the file
                    var text = File.ReadAllText(Path);
                    File.WriteAllText(Path, text[(text.Length / 2)..]);
                }
                File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break the app */ }
    }

    public static void Error(string context, Exception ex) => Write($"ERROR {context}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
}
