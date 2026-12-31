using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace MidiLyricEditor.Services;

/// <summary>A version published on GitHub. <paramref name="Sha256"/> is empty when GitHub does not give it: then it is not installed.</summary>
public sealed record AppRelease(Version Version, string ZipUrl, string Sha256, long Size, string PageUrl);

/// <summary>
/// The program updates itself from the public releases: the zip is downloaded and checked while the user works,
/// unpacked in «actualizacion» next to the program, and put in place when the program closes. The new exe does
/// that itself (<c>--instalar-actualizacion</c>), because a running program cannot be replaced.
/// </summary>
public sealed class AppUpdater(HttpClient http, string appDir, Version current)
{
    public const string Repo = "Elthisboy/midi-charts-autoeditor";
    public const string ExeName = "MidiChartsAutoEditor.exe";
    public const string FolderName = "actualizacion";
    public const string InstallArg = "--instalar-actualizacion";
    public const string ReopenArg = "--abrir";
    /// <summary>The program opens again after updating itself: the user was already working, no tour.</summary>
    public const string UpdatedArg = "--actualizado";
    private const long MaxSize = 2L << 30;

    private string Root => Path.Combine(appDir, FolderName);
    private string NewDir => Path.Combine(Root, "nueva");
    private string FailedFile => Path.Combine(Root, "fallo.txt");

    /// <summary>The published version when it is newer than this one.</summary>
    public async Task<AppRelease?> CheckAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
        req.Headers.UserAgent.ParseAdd("MidiChartsAutoEditor");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var release = Parse(await res.Content.ReadAsStringAsync(ct));
        return release is not null && release.Version > Short(current) ? release : null;
    }

    public static AppRelease? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (Flag(root, "draft") || Flag(root, "prerelease")) return null;
        if (!Version.TryParse(Text(root, "tag_name").TrimStart('v'), out var v)) return null;
        v = Short(v);
        var name = $"MidiChartsAutoEditor-{v}-win64.zip";
        if (!root.TryGetProperty("assets", out var assets)) return null;
        foreach (var a in assets.EnumerateArray())
        {
            if (Text(a, "name") != name) continue;
            var url = Text(a, "browser_download_url");
            if (!url.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.Ordinal)) return null;
            var digest = Text(a, "digest");
            return new AppRelease(v, url, digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest[7..].ToLowerInvariant() : "",
                                  a.GetProperty("size").GetInt64(), $"https://github.com/{Repo}/releases/tag/v{v}");
        }
        return null;            // published, but its zip is not there yet

        static string Text(JsonElement e, string key) => e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
        static bool Flag(JsonElement e, string key) => e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.True;
    }

    /// <summary>The version already unpacked and waiting, if any.</summary>
    public Version? Ready()
    {
        var exe = Path.Combine(NewDir, ExeName);
        if (!File.Exists(Path.Combine(Root, "lista.txt")) || !File.Exists(exe)) return null;
        return Version.TryParse(File.ReadAllText(Path.Combine(Root, "lista.txt")).Trim(), out var v) && v > Short(current) ? v : null;
    }

    /// <summary>An earlier attempt to put this version in place failed: it is not repeated every day, the user is told.</summary>
    public bool Failed(Version v) => File.Exists(FailedFile) && File.ReadAllLines(FailedFile).FirstOrDefault() == v.ToString();

    /// <summary>The program's folder can be written (not Program Files or a protected stick).</summary>
    public bool CanWrite()
    {
        try
        {
            Directory.CreateDirectory(Root);
            var probe = Path.Combine(Root, ".write");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Downloads, checks and unpacks a version. Nothing of the program in use is touched.</summary>
    public async Task DownloadAsync(AppRelease release, IProgress<double>? progress, CancellationToken ct)
    {
        if (release.Sha256.Length != 64 || release.Size is <= 0 or > MaxSize) throw new InvalidDataException(L.T("GitHub no da la suma de comprobación del archivo."));
        Directory.CreateDirectory(Root);
        // another window of the program may be downloading it too
        await using var gate = new FileStream(Path.Combine(Root, ".descarga"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (Ready() == release.Version) return;
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Root))!).AvailableFreeSpace < release.Size * 5) throw new IOException(L.T("no hay espacio en el disco"));
        File.Delete(Path.Combine(Root, "lista.txt"));
        if (Directory.Exists(NewDir)) Directory.Delete(NewDir, true);
        var zip = Path.Combine(Root, "descarga.zip");
        try
        {
            using (var res = await http.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                await using var from = await res.Content.ReadAsStreamAsync(ct);
                await using var to = File.Create(zip);
                var buf = new byte[1 << 17];
                long got = 0;
                for (int n; (n = await from.ReadAsync(buf, ct)) > 0;)
                {
                    if ((got += n) > release.Size) throw new InvalidDataException(L.T("La descarga no coincide con la publicada."));
                    await to.WriteAsync(buf.AsMemory(0, n), ct);
                    progress?.Report(100.0 * got / release.Size);
                }
            }
            await using (var f = File.OpenRead(zip))
                if (Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant() != release.Sha256)
                    throw new InvalidDataException(L.T("La descarga no coincide con la publicada."));
            var tmp = Path.Combine(Root, "zip");
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, tmp), ct);
            var exe = Directory.EnumerateFiles(tmp, ExeName, SearchOption.AllDirectories).FirstOrDefault()
                      ?? throw new InvalidDataException(L.T("El zip no trae el programa."));
            Directory.Move(Path.GetDirectoryName(exe)!, NewDir);
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            File.WriteAllText(Path.Combine(Root, "lista.txt"), release.Version.ToString());
        }
        finally { File.Delete(zip); }
    }

    /// <summary>Starts the new version so it takes this one's place once this process ends.</summary>
    public void InstallOnExit(bool reopen)
    {
        var psi = new ProcessStartInfo(Path.Combine(NewDir, ExeName)) { UseShellExecute = false, WorkingDirectory = NewDir };
        psi.ArgumentList.Add(InstallArg);
        psi.ArgumentList.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDir)));
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        if (reopen) psi.ArgumentList.Add(ReopenArg);
        Process.Start(psi)?.Dispose();
    }

    /// <summary>After an update the leftovers go: this version has started, so the previous one is no longer needed.</summary>
    public void CleanUp()
    {
        try
        {
            if (!Directory.Exists(Root) || Ready() is not null) return;
            if (File.Exists(FailedFile))
            {
                if (Version.TryParse(File.ReadAllLines(FailedFile).FirstOrDefault(), out var v) && v > Short(current)) return;
            }
            Directory.Delete(Root, true);
        }
        catch (Exception ex) { AppLog.Write("update clean up: " + ex.Message); }
    }

    // ── the new version, putting itself in place ──────────────────────

    /// <summary>True when the program was started only to install itself: <paramref name="args"/> without the exe.</summary>
    public static bool RunInstaller(string[] args)
    {
        if (args.Length < 3 || args[0] != InstallArg) return false;
        var target = args[1];
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var root = Path.Combine(target, FolderName);
        // only from the folder where the program leaves its own updates
        if (!string.Equals(source, Path.Combine(root, "nueva"), StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            if (int.TryParse(args[2], out int pid)) WaitFor(pid);
            if (!Unlocked(Path.Combine(target, ExeName), TimeSpan.FromSeconds(30))) return true;     // another window is open: next time
            Swap(source, target, Path.Combine(root, "anterior"));
            File.Delete(Path.Combine(root, "lista.txt"));
            File.Delete(Path.Combine(root, "fallo.txt"));
        }
        catch (Exception ex)
        {
            try
            {
                var v = File.ReadAllText(Path.Combine(root, "lista.txt")).Trim();
                File.WriteAllText(Path.Combine(root, "fallo.txt"), v + Environment.NewLine + ex);
                File.Delete(Path.Combine(root, "lista.txt"));
            }
            catch { /* nothing else to do from here */ }
        }
        if (args.Contains(ReopenArg))
            Process.Start(new ProcessStartInfo(Path.Combine(target, ExeName), UpdatedArg) { UseShellExecute = false, WorkingDirectory = target })?.Dispose();
        return true;
    }

    /// <summary>
    /// Everything the new version brings replaces what has the same name; the rest of the folder (data, the
    /// user's own files) stays. If something fails, the previous version is put back.
    /// </summary>
    public static void Swap(string source, string target, string backup)
    {
        if (Directory.Exists(backup)) Directory.Delete(backup, true);
        Directory.CreateDirectory(backup);
        var names = Directory.EnumerateFileSystemEntries(source).Select(e => Path.GetFileName(e)!)
                             .Where(n => !n.Equals("data", StringComparison.OrdinalIgnoreCase) && !n.Equals(FolderName, StringComparison.OrdinalIgnoreCase))
                             .OrderBy(n => n == ExeName).ToList();          // the exe last: cut halfway, the old one still opens and tries again
        var done = new List<string>();
        try
        {
            foreach (var n in names)
            {
                var to = Path.Combine(target, n);
                var fresh = to + ".nuevo";
                Remove(fresh);
                Copy(Path.Combine(source, n), fresh);
                if (Exists(to)) Retry(() => Move(to, Path.Combine(backup, n)));
                done.Add(n);
                Retry(() => Move(fresh, to));
            }
        }
        catch
        {
            foreach (var n in done)
            {
                var to = Path.Combine(target, n);
                var old = Path.Combine(backup, n);
                try
                {
                    Remove(to);
                    if (Exists(old)) Move(old, to);
                }
                catch { /* the others still go back */ }
            }
            foreach (var n in names) try { Remove(Path.Combine(target, n + ".nuevo")); } catch { /* leftovers */ }
            throw;
        }

        static void Remove(string p) { if (Directory.Exists(p)) Directory.Delete(p, true); else File.Delete(p); }
        static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);
        static void Move(string a, string b) { if (Directory.Exists(a)) Directory.Move(a, b); else File.Move(a, b); }
        static void Copy(string a, string b)
        {
            if (!Directory.Exists(a)) { File.Copy(a, b); return; }
            Directory.CreateDirectory(b);
            foreach (var e in Directory.EnumerateFileSystemEntries(a)) Copy(e, Path.Combine(b, Path.GetFileName(e)));
        }
        static void Retry(Action act)          // an antivirus or a process that is just ending
        {
            for (int i = 0; ; i++)
            {
                try { act(); return; }
                catch (Exception ex) when (i < 10 && ex is (IOException or UnauthorizedAccessException)) { Thread.Sleep(300); }
            }
        }
    }

    private static void WaitFor(int pid)
    {
        try { using var p = Process.GetProcessById(pid); p.WaitForExit(60_000); }
        catch (ArgumentException) { /* already gone */ }
    }

    private static bool Unlocked(string exe, TimeSpan wait)
    {
        for (var w = Stopwatch.StartNew(); ; Thread.Sleep(300))
        {
            try { using var f = new FileStream(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
            catch (FileNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { if (w.Elapsed > wait) return false; }
        }
    }

    private static Version Short(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
}
