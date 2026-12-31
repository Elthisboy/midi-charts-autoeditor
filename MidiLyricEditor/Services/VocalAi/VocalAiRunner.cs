using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MidiLyricEditor.Models;
using NAudio.Wave;

namespace MidiLyricEditor.Services.VocalAi;

public sealed record VocalAiProgress(string Stage, double Pct, string Message)
{
    public string Message { get; init; } = L.Engine(Message ?? "");

    public string StageLabel => Stage switch
    {
        "separate" => L.T("Separar la voz"),
        "pitch"    => L.T("Detectar el tono"),
        "align"    => L.T("Alinear la letra"),
        "karaoke"  => L.T("Separar voz principal y coros"),
        "singers"  => L.T("Cantantes"),
        "notes"    => L.T("Crear las notas"),
        "warn"     => L.T("Aviso"),
        "hints"    => L.T("Pistas de la letra"),
        _ => Stage,
    };
}

public sealed class VocalAiCheck
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("python")] public string? Python { get; set; }
    [JsonPropertyName("torch")] public string? Torch { get; set; }
    [JsonPropertyName("cuda")] public bool Cuda { get; set; }
    [JsonPropertyName("gpu")] public string? Gpu { get; set; }
    [JsonPropertyName("vram_gb")] public double VramGb { get; set; }
    [JsonPropertyName("missing")] public List<string> Missing { get; set; } = [];
    [JsonPropertyName("reasons")] public Dictionary<string, string> Reasons { get; set; } = [];
    [JsonPropertyName("error")] public string? Error { get; set; }

    public string Summary => !Ok
        ? (Error ?? (Missing.Count > 0
            ? L.X("Faltan paquetes: {0}. Pulsa «Instalar / actualizar» para repararlos.", string.Join(", ", Missing.Select(m => Reasons.TryGetValue(m, out var r) ? $"{m} ({r})" : m)))
            : L.T("Entorno incompleto")))
        : Cuda ? L.F($"Listo · GPU {Gpu} ({VramGb:0.#} GB) · PyTorch {Torch}")
               : L.F($"Listo · sin GPU (CPU, lento) · PyTorch {Torch}");
}

public sealed class VocalAiRequest
{
    public required string AudioPath { get; init; }
    public required bool IsVocals { get; init; }
    public required string LyricsText { get; init; }
    public required string Lang { get; init; }
    public required string WorkDir { get; init; }
    /// <summary>Optional: syllable times already known (from a .chart) → only the pitch is detected.</summary>
    public string? TimedAlignJson { get; init; }
    /// <summary>1 = lead only; 2 = lead + one harmony line; 3 = lead + two harmony lines (each split costs ≈ 1–2 min).</summary>
    public int Voices { get; init; } = 1;
    /// <summary>auto | solo | coros | duet-alt | duet-harm | trio — what the voices are (see <see cref="VocalArrangement"/>).</summary>
    public string Arrangement { get; init; } = "auto";
    /// <summary>A duet whose lyrics come from the web: ( ) are backing vocals there, not the second singer's lines.</summary>
    public bool SingersByVoice { get; init; }
    /// <summary>«// rango: …», «// V2: arriba» lines for the generator (<see cref="VocalHints"/>), read after the lyrics.</summary>
    public string Hints { get; init; } = "";
}

/// <summary>What the singers do, as the user declares it (or lets the engine decide).</summary>
public enum VocalArrangement
{
    /// <summary>One singer + coros; a duet when two different voices take turns.</summary>
    Auto,
    /// <summary>Only the lead voice (marked words still go to their own voice).</summary>
    Solo,
    /// <summary>One singer plus backing vocals → V2.</summary>
    Coros,
    /// <summary>Two singers taking turns: V1 = A, V2 = B, coros → V3.</summary>
    DuetAlt,
    /// <summary>Two voices at once with different notes: V2 = the second voice.</summary>
    DuetHarm,
    /// <summary>Three voices at once: V2 = higher, V3 = lower.</summary>
    Trio,
}

public static class VocalArrangementInfo
{
    public static string Flag(this VocalArrangement a) => a switch
    {
        VocalArrangement.Solo => "solo", VocalArrangement.Coros => L.T("coros"), VocalArrangement.DuetAlt => "duet-alt",
        VocalArrangement.DuetHarm => "duet-harm", VocalArrangement.Trio => "trio", _ => "auto",
    };
    public static int Voices(this VocalArrangement a) => a switch
    {
        VocalArrangement.Solo => 1, VocalArrangement.Trio => 3, _ => 2,
    };
}

/// <summary>Launches <c>tools\vocalai\vocalai.py</c> in the private venv and reads its JSON-lines protocol.</summary>
public static class VocalAiRunner
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public static async Task<VocalAiCheck> CheckAsync(CancellationToken ct)
    {
        VocalAiCheck? result = null;
        string? lastError = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{VocalAiEnvironment.ScriptPath}\" check", null, ct,
            onStdout: line =>
            {
                if (TryParse(line, out var doc))
                {
                    if (doc.RootElement.TryGetProperty("done", out _))
                        result = JsonSerializer.Deserialize<VocalAiCheck>(line, JsonOpts);
                    else if (doc.RootElement.TryGetProperty("error", out var err))
                        lastError = L.Engine(err.GetString());
                }
            });
        return result ?? new VocalAiCheck { Ok = false, Error = lastError ?? L.F($"El comprobador terminó con código {code}") };
    }

    /// <summary>BPM and first beat of an audio file (librosa beat tracking; the alternatives are the usual 2:3 / 3:4 / 2:1 confusions).</summary>
    public static async Task<TempoEstimate> EstimateTempoAsync(string audioPath, CancellationToken ct)
    {
        TempoEstimate? result = null;
        string? lastError = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{VocalAiEnvironment.ScriptPath}\" tempo --in \"{audioPath}\"", null, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) return;
                if (doc.RootElement.TryGetProperty("done", out _)) result = JsonSerializer.Deserialize<TempoEstimate>(line, JsonOpts);
                else if (doc.RootElement.TryGetProperty("error", out var err)) lastError = L.Engine(err.GetString());
            });
        return result ?? throw new InvalidOperationException(lastError ?? L.F($"El detector de tempo terminó con código {code}"));
    }

    /// <summary>
    /// Detects the sung pitch of one audio file (torchcrepe) into <paramref name="outJson"/>, the same
    /// cache format the pipeline writes. Re-running is cheap: the engine keeps its own signature file.
    /// </summary>
    public static async Task PitchAsync(string audioPath, string outJson, IProgress<VocalAiProgress>? progress,
                                        CancellationToken ct)
    {
        string? lastError = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{VocalAiEnvironment.ScriptPath}\" pitch --in \"{audioPath}\" --out \"{outJson}\"", null, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) return;
                if (doc.RootElement.TryGetProperty("error", out var err)) lastError = L.Engine(err.GetString());
                else if (doc.RootElement.TryGetProperty("stage", out _) && progress is not null)
                    progress.Report(JsonSerializer.Deserialize<VocalAiProgress>(line, JsonOpts)!);
            });
        if (!File.Exists(outJson))
            throw new InvalidOperationException(lastError ?? L.F($"El detector de tono terminó con código {code}"));
    }

    /// <summary>Separates the singing voice out of a mix into <paramref name="outWav"/> (Demucs, ~1 min).</summary>
    public static async Task SeparateVocalsAsync(string mixPath, string outWav, IProgress<VocalAiProgress>? progress,
                                                 CancellationToken ct)
    {
        string? lastError = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{VocalAiEnvironment.ScriptPath}\" separate --in \"{mixPath}\" --out \"{outWav}\"", null, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) return;
                if (doc.RootElement.TryGetProperty("error", out var err)) lastError = L.Engine(err.GetString());
                else if (doc.RootElement.TryGetProperty("stage", out _) && progress is not null)
                    progress.Report(JsonSerializer.Deserialize<VocalAiProgress>(line, JsonOpts)!);
            });
        if (!File.Exists(outWav))
            throw new InvalidOperationException(lastError ?? L.F($"La separación terminó con código {code}"));
    }

    /// <summary>
    /// How far written notes (a karaoke's) are from the voice of <paramref name="audio"/>: separates the voice
    /// unless it already is one, and slides the notes over what the own vocal model hears (vocal_sync.py).
    /// </summary>
    public static async Task<VoiceSync> SyncAsync(string audio, bool isVocals, IEnumerable<VocalNote> notes, string workDir,
                                                  IProgress<VocalAiProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        var json = Path.Combine(workDir, "sync_notes.json");
        await File.WriteAllTextAsync(json, JsonSerializer.Serialize(
            notes.OrderBy(n => n.StartMs).Select(n => new[] { Math.Round(n.StartMs, 1), Math.Round(n.EndMs, 1), n.MidiPitch })), ct);
        VoiceSync? result = null;
        string? lastError = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{VocalAiEnvironment.ScriptPath}\" sync --in \"{audio}\" --notes \"{json}\" --workdir \"{workDir}\"" + (isVocals ? " --is-vocals" : ""), null, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) return;
                if (doc.RootElement.TryGetProperty("done", out _)) result = JsonSerializer.Deserialize<VoiceSync>(line, JsonOpts);
                else if (doc.RootElement.TryGetProperty("error", out var err)) lastError = L.Engine(err.GetString());
                else if (doc.RootElement.TryGetProperty("stage", out _) && progress is not null)
                    progress.Report(JsonSerializer.Deserialize<VocalAiProgress>(line, JsonOpts)!);
            });
        return result ?? throw new InvalidOperationException(lastError ?? L.F($"La comprobación de la voz terminó con código {code}"));
    }

    /// <summary>Runs the whole pipeline; returns the parsed <c>vocalai.json</c>.</summary>
    public static async Task<VocalAiResult> RunAsync(VocalAiRequest req, IProgress<VocalAiProgress> progress,
                                                     IProgress<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(req.WorkDir);
        try { File.SetAttributes(req.WorkDir, File.GetAttributes(req.WorkDir) | FileAttributes.Hidden); } catch { /* optional */ }
        var lyricsPath = Path.Combine(req.WorkDir, "lyrics.txt");
        await File.WriteAllTextAsync(lyricsPath, req.LyricsText, ct);
        var outPath = Path.Combine(req.WorkDir, "vocalai.json");

        var args = $"\"{VocalAiEnvironment.ScriptPath}\" run --audio \"{req.AudioPath}\"" +
                   (req.IsVocals ? " --is-vocals" : "") +
                   $" --lyrics \"{lyricsPath}\" --lang {req.Lang} --workdir \"{req.WorkDir}\" --out \"{outPath}\"";
        if (req.TimedAlignJson is not null)
        {
            var timedPath = Path.Combine(req.WorkDir, "chart-times.json");
            await File.WriteAllTextAsync(timedPath, req.TimedAlignJson, ct);
            args += $" --align-json \"{timedPath}\"";
        }
        if (req.Voices >= 2) args += $" --voices {Math.Clamp(req.Voices, 2, 3)}";
        if (req.Arrangement is { Length: > 0 } and not "auto") args += $" --arrangement {req.Arrangement}";
        if (req.SingersByVoice) args += " --singers voice";
        var hintsPath = Path.Combine(req.WorkDir, "hints.txt");
        if (req.Hints.Trim().Length > 0)
        {
            await File.WriteAllTextAsync(hintsPath, req.Hints, ct);
            args += $" --hints \"{hintsPath}\"";
        }
        else if (File.Exists(hintsPath)) File.Delete(hintsPath);

        string? error = null;
        bool done = false;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe, args, log, ct, onStdout: line =>
        {
            if (!TryParse(line, out var doc)) { log.Report(line); return; }
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err)) { error = L.Engine(err.GetString()); return; }
            if (root.TryGetProperty("done", out _)) { done = true; return; }
            if (root.TryGetProperty("stage", out var st))
            {
                double pct = root.TryGetProperty("pct", out var p) ? p.GetDouble() : 0;
                string msg = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                if (st.GetString() == "warn") AppLog.Write("vocalai aviso: " + msg);      // which engine wrote the notes, if one failed
                progress.Report(new VocalAiProgress(st.GetString() ?? "", pct, msg));
            }
        });

        if (error is not null) throw new InvalidOperationException(error);
        if (code != 0 || !done) throw new InvalidOperationException(L.F($"El proceso terminó con código {code} sin resultado. Mira el registro."));
        return VocalAiResult.Load(outPath);
    }

    // ── songs from a link (YouTube / YouTube Music / Spotify) ─────────

    /// <summary>The «done» line of a <c>vocalai.py url …</c> call, with the progress and warnings reported.</summary>
    private static async Task<JsonElement> UrlCallAsync(string args, IProgress<VocalAiProgress>? progress, IProgress<string>? log,
                                                        CancellationToken ct)
    {
        JsonElement? result = null;
        string? lastError = null;
        bool outdated = false;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{VocalAiEnvironment.ScriptPath}\" url {args}", log, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) { log?.Report(line); return; }
                var root = doc.RootElement;
                if (root.TryGetProperty("done", out _)) result = root.Clone();
                else if (root.TryGetProperty("error", out var err))
                {
                    lastError = L.Engine(err.GetString());
                    outdated = root.TryGetProperty("outdated", out var o) && o.ValueKind == JsonValueKind.True;
                }
                else if (root.TryGetProperty("stage", out var st))
                {
                    var msg = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                    if (st.GetString() == "warn") log?.Report(L.T("AVISO: ") + L.Engine(msg));
                    else progress?.Report(new VocalAiProgress(st.GetString() ?? "", root.TryGetProperty("pct", out var p) ? p.GetDouble() : 0, msg));
                }
            });
        if (result is null && outdated) throw new DownloaderOutdatedException(lastError ?? L.T("yt-dlp está desactualizado"));
        return result ?? throw new InvalidOperationException(lastError ?? L.F($"El descargador terminó con código {code}"));
    }

    private static readonly DownloaderRetry Retry = new(VocalAiEnvironment.UpdateDownloaderAsync, DownloaderVersionAsync);

    /// <summary>A call that goes to YouTube: when it turns away an old yt-dlp, updates it and tries once more.</summary>
    private static Task<JsonElement> YouTubeCallAsync(string args, IProgress<VocalAiProgress>? progress, IProgress<string>? log, CancellationToken ct)
        => Retry.RunAsync(lastTry => UrlCallAsync(lastTry ? args + " --last-try" : args, progress, log, ct), progress, log, ct);

    private static async Task<string> DownloaderVersionAsync(CancellationToken ct)
        => (await UrlCallAsync("--check", null, null, ct)).TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";

    /// <summary>yt-dlp and ffmpeg are in the AI environment.</summary>
    public static async Task<bool> UrlToolsReadyAsync(CancellationToken ct)
    {
        try { return (await UrlCallAsync("--check", null, null, ct)).GetProperty("ok").GetBoolean(); }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    /// <summary>The songs behind some links (one per line): videos, playlists, Spotify tracks / albums / playlists.</summary>
    public static async Task<List<UrlSongInfo>> ResolveUrlsAsync(IEnumerable<string> urls, IProgress<string>? log, CancellationToken ct)
    {
        var list = string.Join(" ", urls.Select(u => u.Trim()).Where(u => u.Length > 0).Select(u => u.Replace("\"", "")));
        var r = await YouTubeCallAsync($"--resolve \"{list}\"", null, log, ct);
        return JsonSerializer.Deserialize<List<UrlSongInfo>>(r.GetProperty("songs").GetRawText(), JsonOpts) ?? [];
    }

    /// <summary>Downloads one song into <paramref name="outDir"/>: song.ogg, album.jpg, lyrics.txt (LRCLIB) and info.json.</summary>
    public static async Task<UrlSongInfo> FetchUrlSongAsync(UrlSongInfo song, string outDir, IProgress<VocalAiProgress>? progress,
                                                            IProgress<string>? log, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        var json = Path.Combine(outDir, "song-request.json");
        await File.WriteAllTextAsync(json, JsonSerializer.Serialize(song), ct);
        var r = await YouTubeCallAsync($"--song \"{json}\" --out \"{outDir}\"", progress, log, ct);
        return JsonSerializer.Deserialize<UrlSongInfo>(r.GetRawText(), JsonOpts) ?? song;
    }

    /// <summary>
    /// The user looks for the lyrics of one song (LRCLIB). <paramref name="outDir"/>: where its audio is, if it was downloaded.
    /// Plain is empty when there are none; a doubtful result comes with its note.
    /// </summary>
    public static async Task<UrlLyrics> FindUrlLyricsAsync(UrlSongInfo song, string outDir, CancellationToken ct)
    {
        var json = Path.Combine(Path.GetTempPath(), "mle_lyrics_" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(json, JsonSerializer.Serialize(song), ct);
        try
        {
            var r = await UrlCallAsync($"--lyrics \"{json}\" --out \"{outDir}\"", null, null, ct);
            return JsonSerializer.Deserialize<UrlLyrics>(r.GetRawText(), JsonOpts) ?? new UrlLyrics();
        }
        finally { File.Delete(json); }
    }

    // ── learning from the user's corrections ──────────────────────────

    /// <summary>The model learned from the user's corrections (tools/vocalai/vocal_learn.py), if any: its json.</summary>
    public static string UserModelInfoPath => Path.Combine(VocalAiEnvironment.AiRoot, "user_models", "vocal_charter_user.json");

    /// <summary>
    /// <c>vocalai.py learn</c>: <paramref name="mode"/> "" learns, "status" lists the corrected songs,
    /// "reset" forgets. Returns the final JSON line (the «done» object).
    /// </summary>
    public static async Task<JsonElement> LearnAsync(string mode, IProgress<VocalAiProgress>? progress, CancellationToken ct)
    {
        JsonElement? result = null;
        string? lastError = null;
        var flag = mode is "status" or "reset" ? $" --{mode}" : "";
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{VocalAiEnvironment.ScriptPath}\" learn{flag} --roots \"{SongData.Root}\"", null, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) return;
                var root = doc.RootElement;
                if (root.TryGetProperty("done", out _)) result = root.Clone();
                else if (root.TryGetProperty("error", out var err)) lastError = L.Engine(err.GetString());
                else if (root.TryGetProperty("stage", out var st) && progress is not null)
                    progress.Report(new VocalAiProgress(st.GetString() ?? "",
                        root.TryGetProperty("pct", out var p) ? p.GetDouble() : 0,
                        root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : ""));
            });
        return result ?? throw new InvalidOperationException(lastError ?? L.F($"El aprendizaje terminó con código {code}"));
    }

    private static bool TryParse(string line, out JsonDocument doc)
    {
        doc = null!;
        if (!line.StartsWith('{')) return false;
        try { doc = JsonDocument.Parse(line); return true; }
        catch { return false; }
    }

    // ── choosing the audio ────────────────────────────────────────────

    /// <summary>
    /// The vocal stem when the song has one with actual sound in it (some charts ship a
    /// near-silent vocals.ogg), otherwise the full mix for Demucs.
    /// </summary>
    public static (string Path, bool IsVocals)? PickAudio(IReadOnlyList<string> audioPaths)
    {
        if (audioPaths.Count == 0) return null;
        string Name(string p) => System.IO.Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
        foreach (var stem in new[] { "vocals", "vocals_1", "vocals_2" })
        {
            var hit = audioPaths.FirstOrDefault(p => Name(p) == stem);
            if (hit is not null && !IsSilent(hit)) return (hit, true);
        }
        var mix = audioPaths.FirstOrDefault(p => Name(p) == "song") ?? audioPaths[0];
        return (mix, false);
    }

    /// <summary>True when fewer than 5 % of one-second blocks are above −50 dBFS.</summary>
    public static bool IsSilent(string path)
    {
        try
        {
            using var reader = WaveformService.OpenReader(path);
            var sp = reader.ToSampleProvider();
            int ch = sp.WaveFormat.Channels, sr = sp.WaveFormat.SampleRate;
            var buf = new float[sr * ch];
            int loud = 0, total = 0;
            while (true)
            {
                int n = sp.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                double sum = 0;
                int frames = n / ch;
                for (int i = 0; i < frames; i++)
                {
                    float m = 0;
                    for (int c = 0; c < ch; c++) m += buf[i * ch + c];
                    m /= ch;
                    sum += m * m;
                }
                total++;
                if (Math.Sqrt(sum / Math.Max(1, frames)) > 0.00316) loud++;   // −50 dBFS
                if (loud >= 0.05 * 600) return false;                         // plenty of sound already
            }
            return total == 0 || loud < 0.05 * total;
        }
        catch (Exception ex)
        {
            AppLog.Write($"vocalai: IsSilent({path}) failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The lyric events of a .chart (syllables with ticks, phrases) as the alignment JSON the
    /// pipeline expects, so only the pitch has to be detected. Null when the chart has no lyrics.
    /// </summary>
    public static string? ChartTimedAlignment(ChartFile chart, string lang)
    {
        var syls = chart.LyricSyllables;
        if (syls.Count == 0) return null;
        var phrases = chart.LyricPhrases;
        var lines = new List<object>();
        foreach (var group in syls.GroupBy(s => s.Phrase).OrderBy(g => g.Key))
        {
            var items = group.ToList();
            double phraseEnd = group.Key >= 0 && group.Key < phrases.Count && phrases[group.Key].End != long.MaxValue
                ? chart.TickToSeconds(phrases[group.Key].End) : double.NaN;
            var words = new List<object>();
            int depth = 0;
            for (int i = 0; i < items.Count; i++)
            {
                var text = items[i].Text.Trim();
                if (text.Length == 0 || text is "+" or "#" or "^") continue;
                // "(oh" … "oh)" in the chart's lyrics: backing vocals, like in a pasted text
                int opens = text.Count(c => c == '('), closes = text.Count(c => c == ')');
                bool paren = depth > 0 || opens > 0;
                depth = Math.Max(0, depth + opens - closes);
                text = text.Replace("=", "-").Replace("§", " ");
                text = System.Text.RegularExpressions.Regex.Replace(text, "[#^*%$/()]", "");
                if (text.Length == 0) continue;
                double start = chart.TickToSeconds(items[i].Tick);
                double next = i + 1 < items.Count ? chart.TickToSeconds(items[i + 1].Tick) : double.NaN;
                double end = !double.IsNaN(next) ? next : !double.IsNaN(phraseEnd) ? phraseEnd : start + 0.5;
                end = Math.Max(start + 0.05, Math.Min(end, start + 1.5));
                words.Add(new
                {
                    text, syl = true, paren, start = Math.Round(start, 3), end = Math.Round(end, 3), score = 0.0,
                    chars = new[] { new { i = 0, c = text[..1], start = Math.Round(start, 3), end = Math.Round(end, 3), score = 0.0 } },
                });
            }
            if (words.Count > 0)
                lines.Add(new { text = string.Join(' ', items.Select(s => s.Text)), words });
        }
        if (lines.Count == 0) return null;
        return JsonSerializer.Serialize(new { version = 1, lang, model = "chart", keep_times = true, lines });
    }

    /// <summary>Where the generated files go: the song's data folder (<see cref="SongData"/>), else a per-song cache folder.</summary>
    public static string WorkDirFor(string songFilePath)
    {
        try { return SongData.DirForFile(songFilePath); }
        catch { /* data folder not writable → cache */ }
        var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes(songFilePath.ToLowerInvariant())))[..12];
        return Path.Combine(VocalAiEnvironment.AiRoot, "cache", key);
    }
}

/// <summary>Written notes against the voice of an audio (vocal_sync.py).</summary>
public sealed class VoiceSync
{
    /// <summary>Under this the offset is left alone: the measure itself can be that far off.</summary>
    public const double MinCorrectionMs = 30;

    /// <summary>What to add to the notes.</summary>
    [JsonPropertyName("offset_ms")] public double OffsetMs { get; set; }
    /// <summary>How much better that offset is than any other (0.27 or more on the right voice, 0.02 on another song's).</summary>
    [JsonPropertyName("margin")] public double Margin { get; set; }
    /// <summary>The notes are the ones sung in this audio.</summary>
    [JsonPropertyName("sure")] public bool Sure { get; set; }
    /// <summary>Stretches of 30 s that could be checked on their own, and the ones that ask for another offset.</summary>
    [JsonPropertyName("windows")] public int Windows { get; set; }
    [JsonPropertyName("off")] public List<OffStretch> Off { get; set; } = [];

    public sealed class OffStretch
    {
        [JsonPropertyName("ms")] public double Ms { get; set; }
        [JsonPropertyName("offset_ms")] public double OffsetMs { get; set; }
    }

    /// <summary>Several stretches ask for another offset: another version of the song, one offset cannot fix it.</summary>
    public bool Drifts => Sure && Off.Count >= 2 && Off.Count >= 0.25 * Windows;
    /// <summary>What to add to the notes, or 0 when they are fine or nothing can be said.</summary>
    public double CorrectionMs => Sure && Math.Abs(OffsetMs) >= MinCorrectionMs ? OffsetMs : 0;

    /// <summary>What the user should look at, or null.</summary>
    public string? Warning =>
        !Sure ? L.T("no se reconoce la voz del karaoke en el audio: puede ser otra canción, otra versión o un instrumental")
        : Drifts ? L.F($"la voz se descuadra desde {MidiLyricService.FormatMs(Off[0].Ms)}: el audio parece otra versión de la canción")
        : null;
}

public sealed class TempoEstimate
{
    [JsonPropertyName("bpm")] public double Bpm { get; set; }
    [JsonPropertyName("first_beat_ms")] public double FirstBeatMs { get; set; }
    [JsonPropertyName("beats")] public int Beats { get; set; }
    [JsonPropertyName("alternatives")] public List<double> Alternatives { get; set; } = [];
    /// <summary>Which detector heard it: "beat_this" (Beat This!, beats and downbeats) or "librosa".</summary>
    [JsonPropertyName("engine")] public string Engine { get; set; } = "";
    /// <summary>Every beat and every downbeat (seconds), when the detector finds them (Beat This!).</summary>
    [JsonPropertyName("beat_times")] public List<double> BeatTimes { get; set; } = [];
    [JsonPropertyName("downbeat_times")] public List<double> DownbeatTimes { get; set; } = [];
}

// ── result (vocalai.json) ─────────────────────────────────────────────

public sealed class VocalAiNote
{
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
    [JsonPropertyName("midi")] public int Midi { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("word")] public int Word { get; set; }
    [JsonPropertyName("conf")] public double Conf { get; set; }
    [JsonPropertyName("score")] public double Score { get; set; }
    [JsonPropertyName("review")] public string Review { get; set; } = "";
    /// <summary>A word written between parentheses in the lyrics: backing vocals, never the lead.</summary>
    [JsonPropertyName("paren")] public bool Paren { get; set; }
    /// <summary>lead · backing · both ([ ]) · over ({ }) · over3 ({3: }) · auto (pitch-detected harmony).</summary>
    [JsonPropertyName("part")] public string Part { get; set; } = "";
    /// <summary>Written in the lyrics with a mark (not detected): [both], {over}, {3: over}, (coros).</summary>
    [JsonIgnore] public bool IsWritten => Part is "both" or "over" or "over3" or "backing" || Paren;
    /// <summary>A [both] word: sung by every singer at once.</summary>
    [JsonIgnore] public bool IsBoth => Part == "both";
    /// <summary>Duet: who sings this note — 1 / 2, −1 = the other one of the line's singer ({ } words), 0 = the line's singer.</summary>
    [JsonPropertyName("singer")] public int Singer { get; set; }
}

public sealed class VocalAiPhrase
{
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("paren")] public bool Paren { get; set; }
}

public sealed class VocalAiStats
{
    [JsonPropertyName("notes")] public int Notes { get; set; }
    [JsonPropertyName("phrases")] public int Phrases { get; set; }
    [JsonPropertyName("review")] public int Review { get; set; }
    [JsonPropertyName("paren_notes")] public int ParenNotes { get; set; }
}

public sealed class VocalAiHarmonyStats
{
    [JsonPropertyName("notes")] public int Notes { get; set; }
    [JsonPropertyName("with_text")] public int WithText { get; set; }
    [JsonPropertyName("extra")] public int Extra { get; set; }
}

/// <summary>The backing-vocal (harmony) part of a result, when the pipeline ran with lead / backing separation.</summary>
public sealed class VocalAiHarmony
{
    [JsonPropertyName("detected")] public bool Detected { get; set; }
    [JsonPropertyName("coverage")] public double Coverage { get; set; }
    [JsonPropertyName("median_midi")] public double MedianMidi { get; set; }
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("stats")] public VocalAiHarmonyStats Stats { get; set; } = new();
    [JsonPropertyName("notes")] public List<VocalAiNote> Notes { get; set; } = [];
    [JsonPropertyName("phrases")] public List<VocalAiPhrase> Phrases { get; set; } = [];
    /// <summary>How many of <see cref="Notes"/> come from words between parentheses in the lyrics.</summary>
    [JsonPropertyName("paren_notes")] public int ParenNotes { get; set; }

    public List<VocalNote> ToVocalNotes(VoiceId voice) => VocalAiResult.Convert(Notes, voice);
    public List<VocalPhrase> ToVocalPhrases(VoiceId voice) => VocalAiResult.Convert(Phrases, voice);
    /// <summary>The automatic (pitch-detected) part only, without the words written with marks.</summary>
    public List<VocalNote> AutoNotes(VoiceId voice) => VocalAiResult.Convert(Notes.Where(n => !n.IsWritten).ToList(), voice);
    public List<VocalPhrase> AutoPhrases(VoiceId voice) => VocalAiResult.Convert(Phrases.Where(p => !p.Paren).ToList(), voice);
    /// <summary>The [both] and {over} words: the second singer's own notes in a duet.</summary>
    public List<VocalNote> SecondVoiceWritten(VoiceId voice) => VocalAiResult.Convert(Notes.Where(n => n.Part is "both" or "over").ToList(), voice);
}

/// <summary>Whether a second person sings lead lines (duet), and which lyric lines are theirs.</summary>
public sealed class VocalAiSingers
{
    [JsonPropertyName("two_singers")] public bool TwoSingers { get; set; }
    [JsonPropertyName("inter_similarity")] public double InterSimilarity { get; set; }
    /// <summary>Lyric line index → 1 (first singer), 2 (second singer) or 3 (both).</summary>
    [JsonPropertyName("lines")] public Dictionary<string, int> Lines { get; set; } = [];
    /// <summary>The lines the user gave to another singer than the detector.</summary>
    [JsonIgnore] public HashSet<int> Edited { get; } = [];
    /// <summary>Lyric line index → 0..1, how clearly the line belongs to its singer.</summary>
    [JsonPropertyName("confidence")] public Dictionary<string, double> Confidence { get; set; } = [];
    [JsonPropertyName("counts")] public List<int> Counts { get; set; } = [];
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    /// <summary>Lyric line index → the voice-print of that line; empty in results of older versions.</summary>
    [JsonPropertyName("prints")] public Dictionary<string, float[]> Prints { get; set; } = [];
    /// <summary>The lines the user has answered for (corrected, or said they are right).</summary>
    [JsonIgnore] public HashSet<int> Confirmed { get; } = [];
    /// <summary>A and B are the other way round than the detector named them.</summary>
    [JsonIgnore] public bool Swapped { get; set; }
    private Dictionary<string, int>? _detected;
    /// <summary>The split as the detector left it (with A and B as they are named now).</summary>
    [JsonIgnore] public IReadOnlyDictionary<string, int> Detected => _detected ?? Lines;

    /// <summary>The split a source left (<see cref="ApplyClues"/>): what the samples start from instead of the detector's.</summary>
    [JsonIgnore] public Dictionary<string, int>? FromClues { get; set; }

    public int SingerOf(int line) => Lines.TryGetValue(line.ToString(), out var s) ? s : 1;
    public double ConfidenceOf(int line) => Confidence.TryGetValue(line.ToString(), out var c) ? c : 1.0;
    public void SetSinger(int line, int singer)
    {
        _detected ??= new(Lines);
        if (SingerOf(line) != singer) Edited.Add(line);
        Lines[line.ToString()] = singer;
        Counts = [Lines.Values.Count(v => v == 1), Lines.Values.Count(v => v == 2)];
    }

    /// <summary>A becomes B and B becomes A, in the detector's split too.</summary>
    public void Swap()
    {
        foreach (var lines in new[] { Lines, _detected, FromClues })
            if (lines is not null)
                foreach (var key in lines.Keys.ToList()) if (lines[key] is 1 or 2) lines[key] = 3 - lines[key];
        Swapped = !Swapped;
        Counts = [Lines.Values.Count(v => v == 1), Lines.Values.Count(v => v == 2)];
    }

    /// <summary>Back to the detector's split, without anything the user or the samples changed.</summary>
    public void Reset()
    {
        if (_detected is not null) Lines = new(_detected);
        FromClues = null;
        Edited.Clear();
        Confirmed.Clear();
        Counts = [Lines.Values.Count(v => v == 1), Lines.Values.Count(v => v == 2)];
    }

    /// <summary>Names the other lines from the ones the user has answered for. <paramref name="longEnough"/>: the line can be a sample.</summary>
    public SamplesResult NameTheRest(Func<int, bool> longEnough, bool ownStems)
    {
        var said = Confirmed.ToDictionary(l => l, SingerOf);
        var result = SingerSamples.Name(ByLine(FromClues ?? Detected), said, Confirmed.Where(longEnough).ToList(), ByLine(Prints), ownStems);
        Take(result.Lines);
        return result;
    }

    /// <summary>Takes what a source says of the lines (<see cref="SingerClues.ByLine"/>) where the voices agree with it.</summary>
    public CluesResult ApplyClues(IReadOnlyDictionary<int, int> clues, Func<int, bool> longEnough)
    {
        var said = Confirmed.ToDictionary(l => l, SingerOf);
        var result = SingerClues.Apply(ByLine(Detected), said, clues, ByLine(Prints), longEnough);
        if (result.Outcome != CluesOutcome.Applied) return result;     // what there was stays
        Take(result.Lines);
        FromClues = new(Lines);
        return result;
    }

    private static Dictionary<int, T> ByLine<T>(IEnumerable<KeyValuePair<string, T>> d) =>
        d.Where(kv => int.TryParse(kv.Key, out _)).ToDictionary(kv => int.Parse(kv.Key), kv => kv.Value);

    private void Take(IReadOnlyDictionary<int, int> lines)
    {
        var detected = ByLine(Detected);
        _detected ??= new(Lines);
        Lines = lines.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value);
        // a line that is again as detected keeps the notes it was heard with
        Edited.Clear();
        foreach (var (l, s) in lines) if (detected.GetValueOrDefault(l, 1) != s) Edited.Add(l);
        Counts = [Lines.Values.Count(v => v == 1), Lines.Values.Count(v => v == 2)];
    }
}

/// <summary>One singer of a man + woman duet, heard on their own stem: what they sing alone and what both sing, at their own pitch.</summary>
public sealed class VocalAiDuetVoice
{
    [JsonPropertyName("singer")] public int Singer { get; set; }
    /// <summary>man · woman.</summary>
    [JsonPropertyName("who")] public string Who { get; set; } = "";
    [JsonPropertyName("notes")] public List<VocalAiNote> Notes { get; set; } = [];
    [JsonPropertyName("phrases")] public List<VocalAiPhrase> Phrases { get; set; } = [];
}

public sealed class VocalAiResult
{
    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("lang")] public string Lang { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("stats")] public VocalAiStats Stats { get; set; } = new();
    [JsonPropertyName("notes")] public List<VocalAiNote> Notes { get; set; } = [];
    [JsonPropertyName("phrases")] public List<VocalAiPhrase> Phrases { get; set; } = [];
    /// <summary>Backing-vocal lines, higher first (→ V2, then V3); empty without harmony detection.</summary>
    [JsonPropertyName("harmonies")] public List<VocalAiHarmony> Harmonies { get; set; } = [];
    [JsonPropertyName("singers")] public VocalAiSingers? Singers { get; set; }
    /// <summary>A man and a woman: the voice of each one. Empty in any other song.</summary>
    [JsonPropertyName("duet")] public List<VocalAiDuetVoice> Duet { get; set; } = [];

    /// <summary>
    /// A singer's own notes in a man + woman duet. The lines the user moved to this singer come from their stem when
    /// they were heard there too, else from the main voice.
    /// </summary>
    private List<VocalAiNote> DuetNotes(int singer)
    {
        var own = Duet.First(v => v.Singer == singer).Notes;
        if (Singers is not { Edited.Count: > 0 } s) return own;
        var notes = own.Where(n => !s.Edited.Contains(n.Line)).ToList();
        foreach (var line in s.Edited.Where(l => s.SingerOf(l) == singer || s.SingerOf(l) == 3))
        {
            var heard = own.Where(n => n.Line == line).ToList();
            var written = Notes.Where(n => n.Line == line).ToList();
            notes.AddRange(heard.Count(n => n.Text != "+") >= 0.8 * written.Count(n => n.Text != "+") ? heard : written);
        }
        return notes.OrderBy(n => n.Start).ToList();
    }

    /// <summary>Singer A becomes B and B becomes A.</summary>
    public void SwapSingers()
    {
        if (Singers is not { } s) return;
        s.Swap();
        if (Duet.Count == 0) return;
        foreach (var v in Duet) v.Singer = 3 - v.Singer;
        foreach (var n in Notes) if (n.Singer is 1 or 2) n.Singer = 3 - n.Singer;
    }

    /// <summary>The singers of a previous session, with the user's changes.</summary>
    /// <param name="swapped">Whether A and B were exchanged; null (saved by an older version) = guess it.</param>
    /// <param name="confirmed">The lines the user had answered for.</param>
    public void RestoreSingers(IReadOnlyDictionary<string, int> saved, bool? swapped = null, IEnumerable<int>? confirmed = null,
                               IReadOnlyDictionary<string, int>? fromClues = null)
    {
        if (Singers is not { } s) return;
        var solo = saved.Where(kv => kv.Value is 1 or 2 && s.Lines.GetValueOrDefault(kv.Key) is 1 or 2).ToList();
        if (swapped ?? (Duet.Count > 0 && solo.Count(kv => s.Lines[kv.Key] != kv.Value) * 2 > solo.Count)) SwapSingers();
        foreach (var (k, v) in saved) if (int.TryParse(k, out var line)) s.SetSinger(line, v);
        foreach (var line in confirmed ?? []) s.Confirmed.Add(line);
        if (fromClues?.Count > 0) s.FromClues = new(fromClues);
    }

    /// <summary>Who sings a lyric line of a duet (the detector's or the user's answer; 1 without one).</summary>
    public int LineSinger(int line) => Singers?.SingerOf(line) ?? 1;
    /// <summary>Who sings a note of a duet: its own tag (( ) words, { } words = the other one of the line's singer), else the line's singer (3 = both).</summary>
    public int SingerOfNote(VocalAiNote n) => n.Singer > 0 ? n.Singer : n.Singer == -1 ? LineSinger(n.Line) == 2 ? 1 : 2 : LineSinger(n.Line);
    /// <summary>The lead notes / phrases of one singer of a duet ([both] words belong to every singer).</summary>
    public List<VocalNote> SingerNotes(int singer, VoiceId voice) =>
        Duet.Count == 2 ? Convert(DuetNotes(singer), voice) :
        Convert(Notes.Where(n => Sings(n, singer)).ToList(), voice);
    private bool Sings(VocalAiNote n, int singer) => n.IsBoth || SingerOfNote(n) is var s && (s == singer || s == 3);
    public List<VocalPhrase> SingerPhrases(int singer, VoiceId voice)
    {
        if (Duet.Count != 2)
        {
            var lines = Notes.Where(n => Sings(n, singer)).Select(n => n.Line).ToHashSet();
            return Convert(Phrases.Where(p => lines.Contains(p.Line)).ToList(), voice);
        }
        // around what this singer sings of the line, which may be only its end
        var phrases = new List<VocalAiPhrase>();
        double before = 0;
        foreach (var g in DuetNotes(singer).GroupBy(n => n.Line).OrderBy(g => g.Min(n => n.Start)))
        {
            double start = g.Min(n => n.Start), end = g.Max(n => n.End);
            if (phrases.Count > 0) phrases[^1].End = Math.Min(phrases[^1].End, start);
            phrases.Add(new() { Line = g.Key, Start = Math.Min(start, Math.Max(before, start - 0.05)), End = end + 0.05 });
            before = phrases[^1].End;
        }
        return Convert(phrases, voice);
    }
    /// <summary>Takes the ( ) and { } words out of the lead lines (a duet writes them there, with their singer).</summary>
    public void DropBacking()
    {
        if (Notes.RemoveAll(n => n.Part is "backing" or "over" or "over3") == 0) return;
        var left = Notes.Select(n => n.Line).ToHashSet();
        Phrases.RemoveAll(p => !left.Contains(p.Line));
    }

    /// <summary>Who is singing lead at a time of a duet (the note there, else the nearest within 300 ms); 0 = nobody.</summary>
    public int SingerAt(double startS)
    {
        VocalAiNote? best = null; double bestD = 0.3;
        foreach (var n in Notes)
        {
            if (n.Text == "+") continue;
            double d = startS < n.Start ? n.Start - startS : startS >= n.End ? startS - n.End : 0.0;
            if (d < bestD) { best = n; bestD = d; }
        }
        return best is null ? 0 : SingerOfNote(best);
    }

    /// <summary>The words the lyrics put between parentheses (the pipeline stores them with the first backing line).</summary>
    public int ParenCount => Harmonies.Sum(h => h.Notes.Count(n => n.Paren));
    public List<VocalNote> ParenNotes(VoiceId voice) =>
        Convert(Harmonies.SelectMany(h => h.Notes.Where(n => n.Paren)).ToList(), voice);
    public List<VocalPhrase> ParenPhrases(VoiceId voice) =>
        Convert(Harmonies.SelectMany(h => h.Phrases.Where(p => p.Paren)).ToList(), voice);

    /// <summary>
    /// Two note lists for one voice: the <paramref name="wins"/> notes keep their place, the
    /// <paramref name="keep"/> notes that overlap them are dropped (the same sung material twice).
    /// </summary>
    public static List<VocalNote> Merge(IEnumerable<VocalNote> keep, IReadOnlyList<VocalNote> wins)
    {
        var result = keep.Where(k => !wins.Any(w => k.StartMs < w.EndMs && k.EndMs > w.StartMs)).Concat(wins)
                         .OrderBy(n => n.StartMs).ToList();
        for (int k = 1; k < result.Count; k++)
        {
            if (result[k].StartMs <= result[k - 1].StartMs) result[k].StartMs = result[k - 1].StartMs + 20;
            if (result[k - 1].EndMs > result[k].StartMs) result[k - 1].EndMs = result[k].StartMs;
            if (result[k].EndMs < result[k].StartMs + 20) result[k].EndMs = result[k].StartMs + 20;
        }
        return result;
    }

    public static List<VocalPhrase> MergePhrases(IEnumerable<VocalPhrase> a, IEnumerable<VocalPhrase> b)
    {
        var result = a.Concat(b).OrderBy(p => p.StartMs).ToList();
        for (int k = 1; k < result.Count; k++)
            if (result[k - 1].EndMs > result[k].StartMs) result[k - 1].EndMs = result[k].StartMs;
        return result.Where(p => p.EndMs > p.StartMs).ToList();
    }

    [JsonIgnore] public string? Path { get; private set; }

    public static VocalAiResult Load(string path)
    {
        var r = JsonSerializer.Deserialize<VocalAiResult>(File.ReadAllText(path))
                ?? throw new InvalidOperationException(L.T("vocalai.json vacío"));
        r.Path = path;
        return r;
    }

    public List<VocalNote> ToVocalNotes(VoiceId voice) => Convert(Notes, voice);
    public List<VocalPhrase> ToVocalPhrases(VoiceId voice) => Convert(Phrases, voice);

    public static List<VocalNote> Convert(List<VocalAiNote> notes, VoiceId voice)
    {
        var result = notes
            .OrderBy(n => n.Start)
            .Select(n => new VocalNote
            {
                StartMs = n.Start * 1000.0,
                EndMs = Math.Max(n.Start * 1000.0 + 20, n.End * 1000.0),
                MidiPitch = Math.Clamp(n.Midi, 36, 84),
                Text = n.Text,
                Voice = voice,
            })
            .ToList();
        // never two notes at the same instant, never overlapping
        for (int k = 1; k < result.Count; k++)
        {
            if (result[k].StartMs <= result[k - 1].StartMs) result[k].StartMs = result[k - 1].StartMs + 20;
            if (result[k - 1].EndMs > result[k].StartMs) result[k - 1].EndMs = result[k].StartMs;
            if (result[k].EndMs < result[k].StartMs + 20) result[k].EndMs = result[k].StartMs + 20;
        }
        return result;
    }

    public static List<VocalPhrase> Convert(List<VocalAiPhrase> phrases, VoiceId voice) => phrases
        .OrderBy(p => p.Start)
        .Select(p => new VocalPhrase { Voice = voice, StartMs = p.Start * 1000.0, EndMs = p.End * 1000.0 })
        .ToList();

    public int ReviewCount => Notes.Count(n => !string.IsNullOrEmpty(n.Review));
}

/// <summary>A song behind a link (fromurl.py): what to download and what the lyrics search needs.</summary>
public sealed class UrlSongInfo
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("artist")] public string Artist { get; set; } = "";
    /// <summary>Other names seen in the link (channel, credits, the film): they help to find the lyrics.</summary>
    [JsonPropertyName("alt_artists")] public List<string> AltArtists { get; set; } = [];
    /// <summary>The user corrected the artist or the title: they are not changed again.</summary>
    [JsonPropertyName("edited")] public bool Edited { get; set; }
    /// <summary>The lyrics are not looked for: the user gave them, or wants only the instruments.</summary>
    [JsonPropertyName("skip_lyrics")] public bool SkipLyrics { get; set; }
    [JsonPropertyName("album")] public string Album { get; set; } = "";
    [JsonPropertyName("year")] public string Year { get; set; } = "";
    [JsonPropertyName("genre")] public string Genre { get; set; } = "";
    [JsonPropertyName("duration")] public double Duration { get; set; }
    /// <summary>The YouTube page; empty for a Spotify song (looked up on YouTube when downloading).</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("query")] public string Query { get; set; } = "";
    [JsonPropertyName("thumbnail")] public string Thumbnail { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    /// <summary>Two different artists sing it, by its credits (the list's «Dueto» box starts from here).</summary>
    [JsonPropertyName("duet")] public bool Duet { get; set; }
    /// <summary>Who sings, as credited; may be empty.</summary>
    [JsonPropertyName("singers")] public string Singers { get; set; } = "";
    // after downloading
    [JsonPropertyName("audio")] public string Audio { get; set; } = "";
    [JsonPropertyName("cover")] public string Cover { get; set; } = "";
    [JsonPropertyName("lyrics")] public bool HasLyrics { get; set; }
    [JsonPropertyName("synced")] public bool HasSyncedLyrics { get; set; }
    /// <summary>Where the lyrics came from: lrclib, youtube-subs (written by people) or youtube-auto (YouTube's automatic captions).</summary>
    [JsonPropertyName("lyrics_source")] public string LyricsSource { get; set; } = "";
    /// <summary>What to know about the lyrics found, or what LRCLIB has that is not surely this song.</summary>
    [JsonPropertyName("lyrics_note")] public string LyricsNote { get => _lyricsNote; set => _lyricsNote = L.Engine(value) ?? ""; }
    private string _lyricsNote = "";
}

/// <summary>The lyrics found for a song of the link list.</summary>
public sealed class UrlLyrics
{
    [JsonPropertyName("plain")] public string Plain { get; set; } = "";
    [JsonPropertyName("note")] public string Note { get => _note; set => _note = L.Engine(value) ?? ""; }
    private string _note = "";
}
