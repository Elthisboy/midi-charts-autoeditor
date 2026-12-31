using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MidiLyricEditor.Services.VocalAi;

/// <summary>
/// The private Python environment of the vocal AI feature:
/// <c>%LOCALAPPDATA%\{<see cref="Edition.FolderName"/>}\ai\.venv</c>, created with <c>uv</c> from the
/// requirement files shipped in <c>tools\vocalai</c>. Nothing touches the system Python.
/// </summary>
public static class VocalAiEnvironment
{
    /// <summary>MLE_AI_ROOT points a test at another folder.</summary>
    public static string AiRoot => Environment.GetEnvironmentVariable("MLE_AI_ROOT") is { Length: > 0 } other ? other : RootIn(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Edition.FolderName);

    /// <summary>
    /// <c>&lt;local&gt;\&lt;folder&gt;\ai</c>. An AI installed by an earlier version stays where it is: a Python
    /// environment cannot be moved, and downloading it again takes gigabytes.
    /// </summary>
    public static string RootIn(string local, string folder)
    {
        var root = Path.Combine(local, folder, "ai");
        var earlier = Path.Combine(local, "MidiLyricEditor", "ai");
        return !Directory.Exists(root) && Directory.Exists(Path.Combine(earlier, ".venv")) ? earlier : root;
    }

    public static string VenvDir    => Path.Combine(AiRoot, ".venv");
    public static string PythonExe  => Path.Combine(VenvDir, "Scripts", "python.exe");
    public static string StampPath  => Path.Combine(AiRoot, "installed.txt");
    public static string ToolsDir   => Path.Combine(AppContext.BaseDirectory, "tools", "vocalai");
    public static string ScriptPath => Path.Combine(ToolsDir, "vocalai.py");

    private static readonly string[] RequirementFiles =
        ["requirements-torch.txt", "requirements-torch-cu126.txt", "requirements.txt", "requirements-demucs.txt"];

    public static bool HasTools => File.Exists(ScriptPath) && RequirementFiles.All(f => File.Exists(Path.Combine(ToolsDir, f)));

    /// <summary>Changes whenever a requirements file changes, so the venv is refreshed after an update.</summary>
    public static string RequirementsHash => HashOf(RequirementTexts());

    private static List<string> RequirementTexts() =>
        RequirementFiles.Select(f => Path.Combine(ToolsDir, f)).Where(File.Exists).Select(p => File.ReadAllText(p).Replace("\r\n", "\n")).ToList();

    private static string HashOf(IEnumerable<string> texts) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(string.Concat(texts))))[..16];

    /// <summary>
    /// The stamp is of these requirements. Up to 1.21.2 it was taken from the files as they were, and git gives
    /// them one line ending or the other depending on the copy: either is good, or the whole AI would be downloaded again.
    /// </summary>
    internal static bool StampMatches(string stamp, IReadOnlyList<string> texts)
    {
        for (int crlf = 0; crlf < 1 << texts.Count; crlf++)
            if (HashOf(texts.Select((t, i) => (crlf >> i & 1) == 1 ? t.Replace("\n", "\r\n") : t)) == stamp.Trim()) return true;
        return false;
    }

    public static bool IsInstalled =>
        File.Exists(PythonExe) && File.Exists(StampPath) && StampMatches(File.ReadAllText(StampPath), RequirementTexts());

    /// <summary>Environment variables every python / uv process gets: models and caches stay inside <see cref="AiRoot"/>.</summary>
    public static Dictionary<string, string> ProcessEnvironment => new()
    {
        ["HF_HOME"] = Path.Combine(AiRoot, "hf"),
        ["TORCH_HOME"] = Path.Combine(AiRoot, "torch"),
        ["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1",
        ["HF_HUB_DISABLE_TELEMETRY"] = "1",
        ["PYTHONIOENCODING"] = "utf-8",
        ["PYTHONUNBUFFERED"] = "1",
        ["UV_LINK_MODE"] = "copy",
        ["UV_NO_PROGRESS"] = "1",
        ["VIRTUAL_ENV"] = VenvDir,
        ["MLE_AI_DIR"] = AiRoot,
    };

    /// <summary>uv on the PATH, the standalone installer's location, or our own copy.</summary>
    public static string? FindUv()
    {
        var candidates = new List<string>
        {
            Path.Combine(AiRoot, "uv", "uv.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "uv.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim(), "uv.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    private static int _pythons;

    /// <summary>
    /// Only one install at a time, also between two open editors: the lock is a file nobody else can open, and
    /// Windows lets go of it if the program dies.
    /// </summary>
    public static IDisposable BeginInstall()
    {
        Directory.CreateDirectory(AiRoot);
        try { return new FileStream(Path.Combine(AiRoot, "install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { throw new InvalidOperationException(L.T("Ya hay otra instalación de la IA en marcha: espera a que termine.")); }
    }

    /// <summary>
    /// The extras for songs from a link: yt-dlp (downloads from YouTube) and imageio-ffmpeg (an ffmpeg to turn
    /// the audio into .ogg). Kept out of requirements.txt so the main environment does not need reinstalling.
    /// </summary>
    public static async Task InstallUrlToolsAsync(IProgress<string> log, CancellationToken ct)
    {
        if (!File.Exists(PythonExe)) throw new InvalidOperationException(L.T("El motor de IA no está instalado."));
        var uv = FindUv() ?? throw new InvalidOperationException(L.T("No se encuentra uv (reinstala el motor de IA)."));
        using var only = BeginInstall();
        log.Report(L.T("Instalando yt-dlp y ffmpeg en el motor de IA…"));
        int code = await RunAsync(uv, $"pip install --python \"{PythonExe}\" --upgrade \"yt-dlp[default]\" imageio-ffmpeg", log, ct);
        if (code != 0) throw new InvalidOperationException(L.F($"No se pudo instalar yt-dlp (código {code}). Mira el registro."));
    }

    /// <summary>Only yt-dlp, to its latest version: YouTube changes often and breaks the old ones.</summary>
    public static async Task UpdateDownloaderAsync(IProgress<string>? log, CancellationToken ct)
    {
        var uv = FindUv() ?? throw new InvalidOperationException(L.T("No se encuentra uv (reinstala el motor de IA)."));
        using var only = BeginInstall();
        int code = await RunAsync(uv, $"pip install --python \"{PythonExe}\" --upgrade \"yt-dlp[default]\"", log, ct);
        if (code != 0) throw new InvalidOperationException(L.F($"No se pudo actualizar yt-dlp (código {code})."));
    }

    /// <summary>
    /// Creates or refreshes the environment: uv (downloaded if missing) → Python 3.11 →
    /// venv → PyTorch (CUDA) → the rest. Several GB the first time. Idempotent.
    /// </summary>
    public static async Task InstallAsync(IProgress<string> log, CancellationToken ct, IProgress<VocalAiProgress>? progress = null)
    {
        if (!HasTools) throw new InvalidOperationException(L.F($"No se encuentra tools\\vocalai junto a la aplicación ({ToolsDir})."));
        using var only = BeginInstall();
        // the open windows look at the engine for a moment when they open; a generation takes minutes
        for (int i = 0; Volatile.Read(ref _pythons) > 0; i++)
        {
            if (i == 20) throw new InvalidOperationException(L.T("La IA está trabajando en otra ventana: espera a que termine y vuelve a intentarlo."));
            await Task.Delay(1000, ct);
        }

        var uv = FindUv();
        if (uv is null)
        {
            log.Report(L.T("Descargando uv (gestor de Python)…"));
            var uvDir = Path.Combine(AiRoot, "uv");
            var env = new Dictionary<string, string> { ["UV_INSTALL_DIR"] = uvDir, ["UV_NO_MODIFY_PATH"] = "1" };
            int code = await RunAsync("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \"irm https://astral.sh/uv/install.ps1 | iex\"",
                log, ct, env);
            uv = Path.Combine(uvDir, "uv.exe");
            if (code != 0 || !File.Exists(uv))
                throw new InvalidOperationException(L.T("No se pudo instalar uv. Instálalo desde https://docs.astral.sh/uv/ y vuelve a intentarlo."));
        }
        log.Report($"uv: {uv}");

        // stopped halfway, the environment must not pass for a good one
        File.Delete(StampPath);
        await Step(uv, "python install 3.11", L.T("Instalando Python 3.11…"), 3);
        if (!File.Exists(PythonExe))
            await Step(uv, $"venv \"{VenvDir}\" --python 3.11 --seed", L.T("Creando el entorno virtual…"), 6);
        var torch = await TorchRequirementsAsync(ct);
        await Step(uv, $"pip install --python \"{PythonExe}\" -r \"{Path.Combine(ToolsDir, torch)}\"",
                   L.T("Instalando PyTorch con CUDA (~3 GB, puede tardar varios minutos)…"), 8);
        await Step(uv, $"pip install --python \"{PythonExe}\" -r \"{Path.Combine(ToolsDir, "requirements.txt")}\"",
                   L.T("Instalando los modelos de voz, tono y alineación…"), 65);
        await Step(uv, $"pip install --python \"{PythonExe}\" --no-deps -r \"{Path.Combine(ToolsDir, "requirements-demucs.txt")}\"",
                   L.T("Instalando Demucs, Resemblyzer y Basic Pitch…"), 88);

        progress?.Report(new VocalAiProgress("engine", 93, L.T("Comprobando que todo funciona…")));
        // A package can be half-deleted on disk while uv still sees it as installed (its metadata survived):
        // if something fails to import now, reinstall the whole requirement set from scratch once.
        var check = await VocalAiRunner.CheckAsync(ct);
        if (!check.Ok && check.Missing.Count > 0)
        {
            log.Report(L.X("Hay paquetes rotos ({0}): reinstalando el entorno…", string.Join(", ", check.Missing)));
            await Step(uv, $"pip install --python \"{PythonExe}\" --reinstall -r \"{Path.Combine(ToolsDir, "requirements.txt")}\"",
                       L.T("Reinstalando los paquetes (puede tardar unos minutos)…"), 94);
            await Step(uv, $"pip install --python \"{PythonExe}\" --reinstall --no-deps -r \"{Path.Combine(ToolsDir, "requirements-demucs.txt")}\"",
                       L.T("Reinstalando Demucs, Resemblyzer y Basic Pitch…"), 97);
            check = await VocalAiRunner.CheckAsync(ct);
            if (!check.Ok) throw new InvalidOperationException(L.X("El entorno sigue incompleto: {0}", check.Summary));
        }
        File.WriteAllText(StampPath, RequirementsHash);
        log.Report(L.T("Entorno listo."));

        async Task Step(string exe, string args, string title, double pct)
        {
            log.Report(title);
            progress?.Report(new VocalAiProgress("engine", pct, title));
            int code = await RunAsync(exe, args, log, ct);
            if (code != 0) throw new InvalidOperationException(L.F($"Falló: uv {args.Split(' ')[0]} {args.Split(' ')[1]} (código {code}). Mira el registro."));
        }
    }

    /// <summary>The PyTorch build for the graphics card nvidia-smi names (the normal one when there is none).</summary>
    private static async Task<string> TorchRequirementsAsync(CancellationToken ct)
    {
        var lines = new List<string>();
        try
        {
            await RunAsync("nvidia-smi", "--query-gpu=compute_cap --format=csv,noheader", null, ct, onStdout: lines.Add);
        }
        catch (System.ComponentModel.Win32Exception) { }   // no NVIDIA driver
        return TorchRequirements(lines);
    }

    /// <summary>From the compute capability of the first card (the one the engine uses), e.g. "8.6".</summary>
    public static string TorchRequirements(IReadOnlyList<string> computeCaps) =>
        computeCaps.Count > 0 && double.TryParse(computeCaps[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cap) && cap < 7.5
            ? "requirements-torch-cu126.txt"
            : "requirements-torch.txt";

    /// <summary>Runs a console process hidden, streaming stdout + stderr lines to <paramref name="log"/>.</summary>
    public static async Task<int> RunAsync(string exe, string args, IProgress<string>? log, CancellationToken ct,
                                           IDictionary<string, string>? extraEnv = null, Action<string>? onStdout = null,
                                           string? stdin = null)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,      // secrets (a token) go here, never on the command line
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Directory.Exists(ToolsDir) ? ToolsDir : AppContext.BaseDirectory,
        };
        foreach (var kv in ProcessEnvironment) psi.Environment[kv.Key] = kv.Value;
        if (extraEnv is not null) foreach (var kv in extraEnv) psi.Environment[kv.Key] = kv.Value;

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data is null) return; onStdout?.Invoke(e.Data); if (onStdout is null) log?.Report(e.Data); };
        p.ErrorDataReceived  += (_, e) => { if (e.Data is not null && e.Data.Trim().Length > 0) log?.Report(e.Data); };
        AppLog.Write($"vocalai: {exe} {args}");
        p.Start();
        bool python = exe == PythonExe;
        if (python) Interlocked.Increment(ref _pythons);
        // killed right here: when the program is closing nothing after an await runs any more
        using var kill = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { /* already gone */ } });
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (stdin is not null)
        {
            await p.StandardInput.WriteLineAsync(stdin);
            p.StandardInput.Close();
        }
        try
        {
            await p.WaitForExitAsync(ct);
        }
        finally { if (python) Interlocked.Decrement(ref _pythons); }
        return p.ExitCode;
    }
}
