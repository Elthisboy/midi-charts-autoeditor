using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MidiLyricEditor.Models;
using NAudio.Wave;

namespace MidiLyricEditor.Services.VocalAi;

public sealed record VocalAiProgress(string Stage, double Pct, string Message)
{
    public string StageLabel => Stage switch
    {
        "separate" => "Separar la voz",
        "pitch"    => "Detectar el tono",
        "align"    => "Alinear la letra",
        "karaoke"  => "Separar voz principal y coros",
        "singers"  => "Cantantes",
        "notes"    => "Crear las notas",
        "warn"     => "Aviso",
        "hints"    => "Pistas",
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
            ? "Faltan paquetes: " + string.Join(", ", Missing.Select(m => Reasons.TryGetValue(m, out var r) ? $"{m} ({r})" : m)) + ". Pulsa «Instalar / actualizar» para repararlos."
            : "Entorno incompleto"))
        : Cuda ? $"Listo · GPU {Gpu} ({VramGb:0.#} GB) · PyTorch {Torch}"
               : $"Listo · sin GPU (CPU, lento) · PyTorch {Torch}";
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
        VocalArrangement.Solo => "solo", VocalArrangement.Coros => "coros", VocalArrangement.DuetAlt => "duet-alt",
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
                        lastError = err.GetString();
                }
            });
        return result ?? new VocalAiCheck { Ok = false, Error = lastError ?? $"El comprobador terminó con código {code}" };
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
                else if (doc.RootElement.TryGetProperty("error", out var err)) lastError = err.GetString();
            });
        return result ?? throw new InvalidOperationException(lastError ?? $"El detector de tempo terminó con código {code}");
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
                if (doc.RootElement.TryGetProperty("error", out var err)) lastError = err.GetString();
                else if (doc.RootElement.TryGetProperty("stage", out _) && progress is not null)
                    progress.Report(JsonSerializer.Deserialize<VocalAiProgress>(line, JsonOpts)!);
            });
        if (!File.Exists(outJson))
            throw new InvalidOperationException(lastError ?? $"El detector de tono terminó con código {code}");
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
                if (doc.RootElement.TryGetProperty("error", out var err)) lastError = err.GetString();
                else if (doc.RootElement.TryGetProperty("stage", out _) && progress is not null)
                    progress.Report(JsonSerializer.Deserialize<VocalAiProgress>(line, JsonOpts)!);
            });
        if (!File.Exists(outWav))
            throw new InvalidOperationException(lastError ?? $"La separación terminó con código {code}");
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
            if (root.TryGetProperty("error", out var err)) { error = err.GetString(); return; }
            if (root.TryGetProperty("done", out _)) { done = true; return; }
            if (root.TryGetProperty("stage", out var st))
            {
                double pct = root.TryGetProperty("pct", out var p) ? p.GetDouble() : 0;
                string msg = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                progress.Report(new VocalAiProgress(st.GetString() ?? "", pct, msg));
            }
        });

        if (error is not null) throw new InvalidOperationException(error);
        if (code != 0 || !done) throw new InvalidOperationException($"El proceso terminó con código {code} sin resultado. Mira el registro.");
        return VocalAiResult.Load(outPath);
    }

    // ── songs from a link (YouTube / YouTube Music / Spotify) ─────────

    /// <summary>The «done» line of a <c>vocalai.py url …</c> call, with the progress and warnings reported.</summary>
    private static async Task<JsonElement> UrlCallAsync(string args, IProgress<VocalAiProgress>? progress, IProgress<string>? log,
                                                        CancellationToken ct)
    {
        JsonElement? result = null;
        string? lastError = null;
        int code = await VocalAiEnvironment.RunAsync(VocalAiEnvironment.PythonExe,
            $"\"{VocalAiEnvironment.ScriptPath}\" url {args}", log, ct,
            onStdout: line =>
            {
                if (!TryParse(line, out var doc)) { log?.Report(line); return; }
                var root = doc.RootElement;
                if (root.TryGetProperty("done", out _)) result = root.Clone();
                else if (root.TryGetProperty("error", out var err)) lastError = err.GetString();
                else if (root.TryGetProperty("stage", out var st))
                {
                    var msg = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                    if (st.GetString() == "warn") log?.Report("AVISO: " + msg);
                    else progress?.Report(new VocalAiProgress(st.GetString() ?? "", root.TryGetProperty("pct", out var p) ? p.GetDouble() : 0, msg));
                }
            });
        return result ?? throw new InvalidOperationException(lastError ?? $"El descargador terminó con código {code}");
    }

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
        var r = await UrlCallAsync($"--resolve \"{list}\"", null, log, ct);
        return JsonSerializer.Deserialize<List<UrlSongInfo>>(r.GetProperty("songs").GetRawText(), JsonOpts) ?? [];
    }

    /// <summary>Downloads one song into <paramref name="outDir"/>: song.ogg, album.jpg, lyrics.txt (LRCLIB) and info.json.</summary>
    public static async Task<UrlSongInfo> FetchUrlSongAsync(UrlSongInfo song, string outDir, IProgress<VocalAiProgress>? progress,
                                                            IProgress<string>? log, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        var json = Path.Combine(outDir, "song-request.json");
        await File.WriteAllTextAsync(json, JsonSerializer.Serialize(song), ct);
        var r = await UrlCallAsync($"--song \"{json}\" --out \"{outDir}\"", progress, log, ct);
        return JsonSerializer.Deserialize<UrlSongInfo>(r.GetRawText(), JsonOpts) ?? song;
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
                else if (root.TryGetProperty("error", out var err)) lastError = err.GetString();
                else if (root.TryGetProperty("stage", out var st) && progress is not null)
                    progress.Report(new VocalAiProgress(st.GetString() ?? "",
                        root.TryGetProperty("pct", out var p) ? p.GetDouble() : 0,
                        root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : ""));
            });
        return result ?? throw new InvalidOperationException(lastError ?? $"El aprendizaje terminó con código {code}");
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
    /// <summary>Lyric line index → 1 (first singer) or 2 (second singer).</summary>
    [JsonPropertyName("lines")] public Dictionary<string, int> Lines { get; set; } = [];
    /// <summary>Lyric line index → 0..1, how clearly the line belongs to its singer.</summary>
    [JsonPropertyName("confidence")] public Dictionary<string, double> Confidence { get; set; } = [];
    [JsonPropertyName("counts")] public List<int> Counts { get; set; } = [];
    [JsonPropertyName("model")] public string Model { get; set; } = "";

    public int SingerOf(int line) => Lines.TryGetValue(line.ToString(), out var s) ? s : 1;
    public double ConfidenceOf(int line) => Confidence.TryGetValue(line.ToString(), out var c) ? c : 1.0;
    public void SetSinger(int line, int singer)
    {
        Lines[line.ToString()] = singer;
        Counts = [Lines.Values.Count(v => v == 1), Lines.Values.Count(v => v == 2)];
    }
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

    /// <summary>Who sings a lyric line of a duet (the detector's or the user's answer; 1 without one).</summary>
    public int LineSinger(int line) => Singers?.SingerOf(line) ?? 1;
    /// <summary>Who sings a note of a duet: its own tag (( ) words, { } words = the other one of the line's singer), else the line's singer.</summary>
    public int SingerOfNote(VocalAiNote n) => n.Singer > 0 ? n.Singer : n.Singer == -1 ? 3 - LineSinger(n.Line) : LineSinger(n.Line);
    /// <summary>The lead notes / phrases of one singer of a duet ([both] words belong to every singer).</summary>
    public List<VocalNote> SingerNotes(int singer, VoiceId voice) =>
        Convert(Notes.Where(n => n.IsBoth || SingerOfNote(n) == singer).ToList(), voice);
    public List<VocalPhrase> SingerPhrases(int singer, VoiceId voice)
    {
        var lines = Notes.Where(n => n.IsBoth || SingerOfNote(n) == singer).Select(n => n.Line).ToHashSet();
        return Convert(Phrases.Where(p => lines.Contains(p.Line)).ToList(), voice);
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
                ?? throw new InvalidOperationException("vocalai.json vacío");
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
    [JsonPropertyName("album")] public string Album { get; set; } = "";
    [JsonPropertyName("year")] public string Year { get; set; } = "";
    [JsonPropertyName("genre")] public string Genre { get; set; } = "";
    [JsonPropertyName("duration")] public double Duration { get; set; }
    /// <summary>The YouTube page; empty for a Spotify song (looked up on YouTube when downloading).</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("query")] public string Query { get; set; } = "";
    [JsonPropertyName("thumbnail")] public string Thumbnail { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    // after downloading
    [JsonPropertyName("audio")] public string Audio { get; set; } = "";
    [JsonPropertyName("cover")] public string Cover { get; set; } = "";
    [JsonPropertyName("lyrics")] public bool HasLyrics { get; set; }
    [JsonPropertyName("synced")] public bool HasSyncedLyrics { get; set; }
    /// <summary>Where the lyrics came from: lrclib, youtube-subs (written by people) or youtube-auto (YouTube's automatic captions).</summary>
    [JsonPropertyName("lyrics_source")] public string LyricsSource { get; set; } = "";
}
