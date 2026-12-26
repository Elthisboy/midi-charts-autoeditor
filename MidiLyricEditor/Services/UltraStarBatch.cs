using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Melanchall.DryWetMidi.Core;
using NAudio.Wave;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.Services;

/// <summary>One karaoke folder found on disk, ready (or not) to be turned into a song for the game.</summary>
public sealed class BatchSong : INotifyPropertyChanged
{
    public required string Folder { get; init; }
    public required string TxtPath { get; init; }
    public string? Audio { get; init; }
    public string? Cover { get; init; }
    public string? Video { get; init; }
    public string Artist { get; init; } = "";
    public string Title { get; init; } = "";
    public int NoteCount { get; init; }
    public int Singers { get; init; } = 1;
    public double DurationMs { get; init; }

    private bool _selected = true;
    private string _status = "";

    /// <summary>Ticked in the list: this one gets converted.</summary>
    public bool Selected { get => _selected; set { _selected = value; OnPropertyChanged(); } }
    /// <summary>What happened to it while the batch ran.</summary>
    public string Status { get => _status; set { _status = value; OnPropertyChanged(); } }

    /// <summary>The status of a song that was already in the destination folder.</summary>
    public const string AlreadyDone = "Ya estaba";

    private AudioQualityReport? _quality;

    /// <summary>The quick look at the audio (null while it has not been analysed yet).</summary>
    public AudioQualityReport? Quality
    {
        get => _quality;
        set { _quality = value; OnPropertyChanged(); OnPropertyChanged(nameof(QualityLabel)); OnPropertyChanged(nameof(QualityTip)); OnPropertyChanged(nameof(IsBadAudio)); OnPropertyChanged(nameof(IsFairAudio)); }
    }
    public bool IsBadAudio => _quality?.IsBad == true;
    public bool IsFairAudio => _quality?.IsFair == true;
    /// <summary>The «Audio» column: ✓, or ⚠ and the first problem.</summary>
    public string QualityLabel => Audio is null ? "" : _quality switch
    {
        null => "…",
        { Level: AudioQualityLevel.Good } => "✓ buena",
        { IsBad: true } q => "⚠ mala: " + q.Problems[0],
        var q => "regular: " + q.Problems[0],
    };
    public string QualityTip => _quality is null ? "Analizando el audio…" : _quality.Problems.Count == 0
        ? $"Sin problemas: {Describe(_quality)}"
        : string.Join("\n", _quality.Problems) + "\n\n" + Describe(_quality) +
          "\nSe convierte igual; con mala calidad el karaoke puede sonar peor y los instrumentos generados salen menos precisos.";

    private static string Describe(AudioQualityReport q) =>
        $"{q.SampleRate / 1000.0:0.#} kHz, {(q.Channels == 1 ? "mono" : "estéreo")}" +
        (q.Kbps > 0 ? $", {q.Kbps} kbps" : "") +
        (q.CutoffHz is { } c ? $", agudos hasta {c / 1000:0.#} kHz" : ", agudos completos");

    public bool CanConvert => Audio is not null && NoteCount > 0;
    public string Display => Artist.Length > 0 ? $"{Artist} — {Title}" : Title.Length > 0 ? Title : Path.GetFileName(Folder);
    public string Info
    {
        get
        {
            var parts = new List<string> { $"{NoteCount} notas" };
            if (Singers > 1) parts.Add($"dueto ({Singers} cantantes)");
            parts.Add(Audio is null ? "⚠ sin audio" : Path.GetFileName(Audio));
            if (DurationMs > 0) parts.Add(MidiLyricService.FormatMs(DurationMs));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>The folder this song will be written to inside the destination.</summary>
    public string FolderName => SongExporter.SuggestFolderName(Artist, Title.Length > 0 ? Title : Path.GetFileName(Folder));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Finds the karaoke songs of a folder tree (an UltraStar "songs" directory).</summary>
public static class UltraStarScan
{
    /// <summary>How deep under the chosen folder a song can sit (songs/Artist - Title/ is depth 1).</summary>
    public const int MaxDepth = 4;

    public static List<BatchSong> Scan(string root, CancellationToken ct, Action<string>? log = null)
    {
        var found = new List<BatchSong>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Walk(root, MaxDepth, ct))
        {
            ct.ThrowIfCancellationRequested();
            var txt = UltraStarSong.FindIn(dir);
            if (txt is null) continue;
            try
            {
                var song = UltraStarSong.Load(txt);
                if (song.Notes.Count == 0) continue;
                if (!seen.Add(Path.GetFullPath(dir))) continue;
                found.Add(Make(song, dir));
            }
            catch (Exception ex)
            {
                log?.Invoke($"No se pudo leer {Path.GetFileName(txt)}: {ex.Message}");
            }
        }
        return found.OrderBy(s => s.Display, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>The song of one folder (the user dropped a single karaoke folder in).</summary>
    public static BatchSong? One(string folder)
    {
        var txt = UltraStarSong.FindIn(folder);
        if (txt is null) return null;
        try
        {
            var song = UltraStarSong.Load(txt);
            return song.Notes.Count == 0 ? null : Make(song, folder);
        }
        catch { return null; }
    }

    private static BatchSong Make(UltraStarSong song, string dir)
    {
        var audio = song.AudioFile();
        return new BatchSong
        {
            Folder = dir,
            TxtPath = song.Path,
            Audio = audio,
            Cover = Media(dir, [".jpg", ".jpeg", ".png"], song.CoverName),
            Video = Media(dir, [".mp4", ".avi", ".webm", ".mpg", ".mpeg"], ""),
            Artist = song.Artist,
            Title = song.Title.Length > 0 ? song.Title : Path.GetFileName(dir),
            NoteCount = song.Notes.Count,
            Singers = Math.Max(1, song.Players.Count),
            DurationMs = song.LastNoteMs,
        };
    }

    private static string? Media(string dir, string[] extensions, string preferred)
    {
        try
        {
            if (preferred.Length > 0)
            {
                var named = Path.Combine(dir, preferred);
                if (File.Exists(named)) return named;
            }
            return Directory.GetFiles(dir)
                .FirstOrDefault(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
        }
        catch { return null; }
    }

    private static IEnumerable<string> Walk(string root, int maxDepth, CancellationToken ct)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = stack.Pop();
            yield return dir;
            if (depth >= maxDepth) continue;
            string[] children;
            try { children = Directory.GetDirectories(dir); }
            catch { continue; }                      // no permission: skip that branch
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (name.StartsWith('.') || name.Equals("_trabajo", StringComparison.OrdinalIgnoreCase)) continue;
                stack.Push((child, depth + 1));
            }
        }
    }
}

/// <summary>What the batch does to every song it converts.</summary>
public sealed class BatchOptions
{
    public required string Destination { get; init; }
    /// <summary>Generate drums / bass / guitar / keys with the AI (the slow part: minutes per song).</summary>
    public bool GenerateInstruments { get; init; } = true;
    public bool Drums { get; init; } = true;
    public bool Bass { get; init; } = true;
    public bool Guitar { get; init; } = true;
    public bool Keys { get; init; }
    public bool GuitarFill { get; init; } = true;
    /// <summary>Who writes the guitar (the same choice as in the generator window).</summary>
    public string GuitarEngine { get; init; } = VocalAi.GuitarEngines.Fretformer3;
    /// <summary>Who writes the drums (the same choice as in the generator window).</summary>
    public string DrumEngine { get; init; } = VocalAi.DrumEngines.Fretformer3;
    /// <summary>Who hears the bass (the same choice as in the generator window).</summary>
    public string BassEngine { get; init; } = VocalAi.BassEngines.Normalize(null);
    /// <summary>
    /// The grid follows the beats heard in the audio (Beat This!) instead of the karaoke's BPM, which is
    /// only a timing unit for the lyrics and constant for the whole song.
    /// </summary>
    public bool BeatGrid { get; init; } = true;
    public bool Slides { get; init; }
    /// <summary>Star power, drum fills and vocal overdrive after importing.</summary>
    public bool StarPower { get; init; } = true;
    /// <summary>A song already in the destination is left alone (so a stopped batch can carry on).</summary>
    public bool SkipExisting { get; init; } = true;
    /// <summary>Keep the work folder with the separated stems (several hundred MB per song).</summary>
    public bool KeepWorkFiles { get; init; }
    public bool CopyCover { get; init; } = true;
    public bool CopyVideo { get; init; }
    public string Charter { get; init; } = "";
}

/// <summary>How far the batch has got, for the progress bar and the current-song line.</summary>
public sealed record BatchStep(int Index, int Total, string Song, string Stage, double SongPct)
{
    public double TotalPct => Total <= 0 ? 0 : 100.0 * (Index - 1 + Math.Clamp(SongPct / 100.0, 0, 1)) / Total;
}

public sealed class BatchSongReport
{
    public required BatchSong Song { get; init; }
    public bool Ok { get; set; }
    public bool Skipped { get; set; }
    public string Message { get; set; } = "";
    public string? Folder { get; set; }
    public int VocalNotes { get; set; }
    public int InstrumentNotes { get; set; }
    /// <summary>The grid follows the beats of the audio (false: the karaoke's BPM).</summary>
    public bool BeatMapped { get; set; }
    public double Seconds { get; set; }

    public string Line
    {
        get
        {
            var what = Skipped ? "—" : Ok ? "OK" : "ERROR";
            var detail = Message;
            if (Ok)
            {
                detail = $"{VocalNotes} notas de voz" + (InstrumentNotes > 0 ? $", {InstrumentNotes} de instrumentos" : "") +
                         $" · {Seconds / 60:0.0} min";
                if (Folder is not null) detail += " · " + System.IO.Path.GetFileName(Folder);
            }
            if (Song.Quality is { Level: AudioQualityLevel.Bad or AudioQualityLevel.Fair } q)
                detail += $" · ⚠ audio {(q.IsBad ? "de mala calidad" : "regular")}: {q.Summary}";
            return $"{what}\t{Song.Display}\t{detail}";
        }
    }
}

/// <summary>
/// Turns a pile of UltraStar folders into songs the game can play, one after another and without
/// touching the karaoke folders: for each one it creates the project (audio + song.ini + notes.mid),
/// imports the voice of the .txt (every singer of a duet), generates the instruments with the AI,
/// puts them in the chart and exports the finished folder to the destination.
/// </summary>
public sealed class UltraStarBatchRunner
{
    /// <summary>Where the work happens before each song is exported (stems, caches, drafts).</summary>
    public const string WorkFolderName = "_trabajo";

    public async Task<List<BatchSongReport>> RunAsync(IReadOnlyList<BatchSong> songs, BatchOptions o,
                                                      IProgress<BatchStep> step, IProgress<string> log,
                                                      CancellationToken ct)
    {
        var reports = new List<BatchSongReport>();
        Directory.CreateDirectory(o.Destination);
        int index = 0;

        foreach (var song in songs)
        {
            ct.ThrowIfCancellationRequested();
            index++;
            var report = new BatchSongReport { Song = song };
            reports.Add(report);
            var watch = Stopwatch.StartNew();
            step.Report(new BatchStep(index, songs.Count, song.Display, "Empezando…", 0));

            try
            {
                var dest = Path.Combine(o.Destination, song.FolderName);
                if (o.SkipExisting && File.Exists(Path.Combine(dest, "notes.mid")))
                {
                    report.Skipped = true;
                    report.Message = "ya estaba en la carpeta de destino";
                    report.Folder = dest;
                    song.Status = BatchSong.AlreadyDone;
                    log.Report($"— {song.Display}: ya estaba en el destino, se salta.");
                    continue;
                }
                if (song.Audio is null) throw new InvalidOperationException("la carpeta no tiene audio");

                // the list analyses the audio in the background; a batch started before it got here does it now
                song.Quality ??= await Task.Run(() => AudioQuality.Analyze(song.Audio, song.DurationMs), ct);
                if (song.IsBadAudio) log.Report($"⚠ {song.Display}: audio de mala calidad ({song.Quality!.Summary}); se convierte igual.");
                song.Status = "Convirtiendo…";
                await ConvertAsync(song, o, dest, report, step, log, index, songs.Count, ct);
                report.Ok = true;
                song.Status = "Lista";
                log.Report($"OK {song.Display}: {report.VocalNotes} notas de voz" +
                           (report.InstrumentNotes > 0 ? $", {report.InstrumentNotes} de instrumentos" : "") +
                           $" → {Path.GetFileName(report.Folder)} ({watch.Elapsed.TotalMinutes:0.0} min)" +
                           (song.IsBadAudio ? $" · ⚠ audio de mala calidad: {song.Quality!.Summary}" : ""));
                if (song.IsBadAudio) song.Status = "Lista ⚠";
            }
            catch (OperationCanceledException)
            {
                song.Status = "Cancelada";
                report.Message = "cancelada";
                throw;
            }
            catch (Exception ex)
            {
                report.Ok = false;
                report.Message = ex.Message;
                song.Status = "Error";
                log.Report($"ERROR {song.Display}: {ex.Message}");
                AppLog.Error("batch " + song.Display, ex);
                // half-finished work is of no use: it starts from scratch on the next run
                if (!o.KeepWorkFiles) TryDelete(Path.Combine(o.Destination, WorkFolderName, song.FolderName));
            }
            finally
            {
                report.Seconds = watch.Elapsed.TotalSeconds;
            }
        }
        CleanWorkRoot(o);
        return reports;
    }

    /// <summary>The work folder is left behind only when the user asked to keep the stems.</summary>
    private static void CleanWorkRoot(BatchOptions o)
    {
        if (o.KeepWorkFiles) return;
        var root = Path.Combine(o.Destination, WorkFolderName);
        try
        {
            if (Directory.Exists(root) && Directory.GetFileSystemEntries(root).Length == 0) Directory.Delete(root);
        }
        catch (Exception ex) { AppLog.Write("batch clean root: " + ex.Message); }
    }

    /// <summary>
    /// Every beat and downbeat of the song's audio (Beat This!), or (null, null) when the AI engine is not
    /// installed or cannot read it: the karaoke's BPM grid is used then, as before. The karaoke's notes
    /// are placed by time, so they land exactly where they did on either grid.
    /// </summary>
    internal static async Task<(List<double>?, List<double>?)> BeatGridAsync(string? audio, IProgress<string> log, CancellationToken ct)
    {
        if (audio is null || !File.Exists(audio) || !VocalAiEnvironment.IsInstalled) return (null, null);
        try
        {
            var t = await VocalAiRunner.EstimateTempoAsync(audio, ct);
            if (t.BeatTimes.Count < 8) return (null, null);
            log.Report($"   Pulso: {t.BeatTimes.Count} tiempos, {t.DownbeatTimes.Count} compases (≈ {t.Bpm:0.#} BPM)");
            return (t.BeatTimes.Select(s => s * 1000).ToList(), t.DownbeatTimes.Select(s => s * 1000).ToList());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.Report("   No se pudo leer el pulso (" + ex.Message + "): se usa el BPM del karaoke");
            return (null, null);
        }
    }

    private static async Task ConvertAsync(BatchSong song, BatchOptions o, string dest, BatchSongReport report,
                                           IProgress<BatchStep> step, IProgress<string> log,
                                           int index, int total, CancellationToken ct)
    {
        void Stage(string text, double pct) => step.Report(new BatchStep(index, total, song.Display, text, pct));

        // ── 1. a clean project folder to work in ──────────────────────
        var work = Path.Combine(o.Destination, WorkFolderName, song.FolderName);
        if (Directory.Exists(work)) TryDelete(work);
        Stage("Creando el proyecto…", 2);

        var karaoke = UltraStarSong.Load(song.TxtPath);
        if (o.BeatGrid) Stage("Escuchando el pulso de la canción…", 1);
        var (beats, downbeats) = o.BeatGrid ? await BeatGridAsync(song.Audio, log, ct) : (null, null);
        var project = SongProject.Create(new SongProject.Options
        {
            Folder = work,
            Title = song.Title,
            Artist = song.Artist,
            Charter = o.Charter,
            Genre = karaoke.Genre,
            Year = karaoke.Year,
            Bpm = karaoke.SuggestedSongBpm(),
            FirstBeatMs = karaoke.SuggestedFirstBeatMs(),
            BeatsMs = beats,
            DownbeatsMs = downbeats,
            AudioPath = song.Audio,
        });
        report.BeatMapped = beats is not null;
        if (o.CopyCover && song.Cover is not null) TryCopy(song.Cover, Path.Combine(work, "album" + Path.GetExtension(song.Cover).ToLowerInvariant()));
        if (o.CopyVideo && song.Video is not null) TryCopy(song.Video, Path.Combine(work, "video" + Path.GetExtension(song.Video).ToLowerInvariant()));

        // ── 2. the voice of the karaoke (every singer of a duet) ──────
        Stage("Importando la voz del karaoke…", 6);
        var service = new MidiLyricService();
        service.Load(project.MidiPath);

        var parts = UltraStarImport.BuildAll(karaoke, new UltraStarImportOptions
        {
            Voice = VoiceId.Main,
            GoldenAsOverdrive = true,
        });
        var notes = parts.SelectMany(p => p.Result.Notes).ToList();
        var phrases = parts.SelectMany(p => p.Result.Phrases).ToList();
        if (notes.Count == 0) throw new InvalidOperationException("el karaoke no tiene notas");

        // YARG scores HARM2 / HARM3 inside the HARM1 phrases
        var harmonies = notes.Where(n => n.Voice is VoiceId.Harmony2 or VoiceId.Harmony3).ToList();
        if (harmonies.Count > 0)
            VocalPhrase.EnsureCoverage(phrases, notes.Where(n => n.Voice == VoiceId.Harmony1).Concat(harmonies), VoiceId.Harmony1);

        double totalMs = SongProject.AudioLengthMs(project.CopiedAudio ?? song.Audio!) ?? (song.DurationMs + 10_000);

        // Star Power of the voice: the golden notes of the karaoke, or planned over whole phrases.
        var overdrive = parts[0].Result.Overdrive;
        if (o.StarPower && overdrive.Count == 0)
            overdrive = StarPowerPlanner
                .PlanVocalOverdrive(phrases.Where(p => p.Voice == VoiceId.Main).ToList(),
                                    notes.Where(n => n.Voice == VoiceId.Main).ToList(), totalMs)
                .Select(s => new VocalPhrase { Voice = VoiceId.Main, Pitch = MidiLyricService.OverdrivePitch, StartMs = s.StartMs, EndMs = s.EndMs })
                .ToList();

        service.ApplyVocals(notes, phrases, null, overdrive);
        report.VocalNotes = notes.Count;

        // ── 3. the instruments, with the AI ───────────────────────────
        var tracks = o.GenerateInstruments
            ? await InstrumentsAsync(service, work, project.CopiedAudio ?? SongProject.AudioFiles(work).FirstOrDefault() ?? song.Audio!,
                                     o, totalMs, karaoke.SuggestedSongBpm(), Stage, log, report, ct)
            : [];
        service.Write(project.MidiPath);

        // ── 4. song.ini with the difficulties, and the export ─────────
        Stage("Exportando la canción…", 94);
        report.Folder = ExportSong(service, work, dest, o, tracks, notes, totalMs);
        if (!o.KeepWorkFiles) TryDelete(work);
    }

    /// <summary>
    /// Generates the instruments with the AI for the chart in <paramref name="service"/> (its tempo map, its
    /// sung spans) and writes them into it. <paramref name="stage"/> gets 10 % … 90 % of the song.
    /// </summary>
    public static async Task<List<InstrumentTrack>> InstrumentsAsync(MidiLyricService service, string work, string audio,
        BatchOptions o, double totalMs, double fallbackBpm, Action<string, double> stage, IProgress<string> log,
        BatchSongReport report, CancellationToken ct)
    {
        var map = service.GetTempoMap();
        // inside the batch's own work folder (removed at the end unless kept), not the editor's data folder
        var workDir = Path.Combine(work, ".mle");
        Directory.CreateDirectory(workDir);
        ChartAiRequest Request(string mix) => new()
        {
            WorkDir = workDir,
            Drums = o.Drums, Bass = o.Bass, Guitar = o.Guitar, Keys = o.Keys,
            GuitarFill = o.GuitarFill, GuitarEngine = o.GuitarEngine, DrumEngine = o.DrumEngine, Slides = o.Slides, BassEngine = o.BassEngine,
            MixAudio = [mix],
            Tempo = map is null ? [] : ChartAiRunner.TempoRows(map),
            Signatures = map is null ? [] : ChartAiRunner.SignatureRows(map),
            // the sung spans tell a verse from a solo
            VocalSpans = service.GetAllVoiceVocalNotes().Where(n => n.DurationMs > 0)
                                .Select(n => (n.StartMs, n.StartMs + n.DurationMs)).ToList(),
            TicksPerBeat = (service.File?.TimeDivision as TicksPerQuarterNoteTimeDivision)?.TicksPerQuarterNote ?? 480,
        };

        var stageNames = new Dictionary<string, string>
        {
            ["stems"] = "Separando pistas", ["stems6"] = "Separando pistas",
            ["drums"] = "Batería", ["bass"] = "Bajo", ["guitar"] = "Guitarra", ["keys"] = "Teclado",
        };
        var inner = new Progress<VocalAiProgress>(p =>
        {
            if (p.Stage == "warn") { log.Report("AVISO: " + p.Message); return; }
            var label = stageNames.GetValueOrDefault(p.Stage, p.Stage);
            // the AI is most of the work of a song: 10 % … 85 %
            stage($"{label}: {p.Message}", 10 + 0.75 * Math.Clamp(p.Pct, 0, 100));
        });
        ChartAiResult result;
        try
        {
            result = await ChartAiRunner.RunAsync(Request(audio), inner, log, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Some mp3s the engine's reader chokes on ("LibsndfileError"): give it a plain wav.
            var wav = ToWav(audio, workDir, log);
            if (wav is null) throw;
            log.Report($"El motor no pudo leer {Path.GetFileName(audio)} ({ex.Message}); se reintenta con el audio convertido a WAV.");
            stage("Convirtiendo el audio y reintentando…", 12);
            result = await ChartAiRunner.RunAsync(Request(wav), inner, log, ct);
        }

        stage("Poniendo los instrumentos en el chart…", 88);
        var grid = map is null ? TempoGrid.Fixed(fallbackBpm, 4, totalMs) : TempoGrid.FromTempoMap(map, totalMs);
        var tracks = BuildTracks(result, o, grid, totalMs, report);
        if (tracks.Count > 0) InstrumentMidiParser.ApplyTracks(service.File!, tracks);
        return tracks;
    }

    /// <summary>song.ini with the difficulties and the length, then the finished folder at <paramref name="dest"/>.</summary>
    public static string ExportSong(MidiLyricService service, string work, string dest, BatchOptions o,
                                    IReadOnlyList<InstrumentTrack> tracks, IReadOnlyList<VocalNote> notes, double totalMs)
    {
        var ini = SongIni.TryLoad(work) ?? new SongIni();
        foreach (var track in tracks)
            ini.Set(IniKey(track.Instrument), SongExporter.EstimateIntensity(track).ToString());
        ini.Set("diff_vocals", VocalIntensity(notes, totalMs).ToString());
        if (o.Charter.Trim().Length > 0) ini.Set("charter", o.Charter.Trim());
        ini.Set("song_length", ((long)totalMs).ToString());
        ini.Save(Path.Combine(work, "song.ini"));

        var export = SongExporter.Export(work, new ExportOptions
        {
            DestinationFolder = dest,
            Ini = ini,
            CopyAudio = true,
            CopyImagesAndVideo = true,
            CopyOtherFiles = false,      // the karaoke .txt, the lyrics and the like stay out of the song folder
        }, path => service.WriteCopy(path));
        return export.Folder;
    }

    /// <summary>
    /// What the AI generated, as instrument tracks ready to be written into the chart: the notes of
    /// every difficulty on the song's tempo grid plus, when asked for, star power and drum fills.
    /// </summary>
    public static List<InstrumentTrack> BuildTracks(ChartAiResult result, BatchOptions o, TempoGrid grid,
                                                    double totalMs, BatchSongReport? report = null)
    {
        var tracks = new List<InstrumentTrack>();
        foreach (var (on, type) in new[] { (o.Drums, InstrumentType.Drums), (o.Bass, InstrumentType.Bass), (o.Guitar, InstrumentType.Guitar), (o.Keys, InstrumentType.Keys) })
        {
            if (!on || result.For(type) is null) continue;
            var track = new InstrumentTrack(type);
            foreach (var (difficulty, list) in ChartAiImporter.Build(result, type, grid))
            {
                var target = track.NotesByDifficulty[difficulty];
                foreach (var n in list.OrderBy(n => n.StartMs)) target.Add(n);
                if (report is not null && difficulty == Difficulty.Expert) report.InstrumentNotes += list.Count;   // Expert is the chart people read
            }
            if (o.StarPower) PlanPhrases(track, grid, totalMs);
            tracks.Add(track);
        }
        return tracks;
    }

    /// <summary>
    /// The song's audio as a plain 16-bit wav inside the work folder. The AI engine reads mp3 through
    /// libsndfile, which fails on some files the editor itself plays without trouble; decoding it here
    /// (with the same reader the editor uses) gets those songs through.
    /// </summary>
    private static string? ToWav(string audio, string workDir, IProgress<string> log)
    {
        try
        {
            Directory.CreateDirectory(workDir);
            var wav = Path.Combine(workDir, "mezcla.wav");
            if (File.Exists(wav)) return wav;
            using var reader = WaveformService.OpenReader(audio);
            NAudio.Wave.WaveFileWriter.CreateWaveFile16(wav, reader.ToSampleProvider());
            return File.Exists(wav) ? wav : null;
        }
        catch (Exception ex)
        {
            log.Report("No se pudo convertir el audio a WAV: " + ex.Message);
            AppLog.Error("batch wav", ex);
            return null;
        }
    }

    /// <summary>Star power, guitar solos kept as they are, and drum fills, like the single-song flow.</summary>
    private static void PlanPhrases(InstrumentTrack track, TempoGrid grid, double totalMs)
    {
        var expert = track.NotesByDifficulty[Difficulty.Expert];
        if (expert.Count == 0) return;
        var notes = expert.Select(n => (n.StartMs, n.EndMs)).ToList();
        var sp = StarPowerPlanner.PlanStarPower(notes, grid, totalMs, []);
        StarPowerPlanner.Apply(track, PhraseKind.StarPower, sp);
        if (track.Instrument == InstrumentType.Drums)
            StarPowerPlanner.Apply(track, PhraseKind.DrumFill, StarPowerPlanner.PlanDrumFills(notes, grid, totalMs, sp));
    }

    private static string IniKey(InstrumentType t) => t switch
    {
        InstrumentType.Drums => "diff_drums",
        InstrumentType.Bass => "diff_bass",
        InstrumentType.Keys => "diff_keys",
        _ => "diff_guitar",
    };

    /// <summary>A 0–6 rating for song.ini from how busy the lead voice is.</summary>
    private static int VocalIntensity(IReadOnlyList<VocalNote> notes, double totalMs)
    {
        var lead = notes.Where(n => n.Voice == VoiceId.Main).ToList();
        if (lead.Count == 0 || totalMs <= 1000) return -1;
        double nps = lead.Count / (totalMs / 1000.0);
        return nps switch { < 0.8 => 0, < 1.2 => 1, < 1.7 => 2, < 2.3 => 3, < 3.0 => 4, < 4.0 => 5, _ => 6 };
    }

    internal static void TryCopy(string from, string to)
    {
        try { File.Copy(from, to, overwrite: true); } catch (Exception ex) { AppLog.Write("batch copy: " + ex.Message); }
    }

    internal static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) { AppLog.Write("batch clean: " + ex.Message); }
    }

    /// <summary>The plain-text report left in the destination folder when the batch finishes.</summary>
    public static string WriteReport(string destination, IReadOnlyList<BatchSongReport> reports)
    {
        var path = Path.Combine(destination, $"informe-{DateTime.Now:yyyyMMdd-HHmm}.txt");
        var lines = new List<string>
        {
            $"Conversión de karaokes de UltraStar — {DateTime.Now:dd/MM/yyyy HH:mm}",
            $"{reports.Count(r => r.Ok)} hechas · {reports.Count(r => r.Skipped)} saltadas · {reports.Count(r => !r.Ok && !r.Skipped)} con error" +
            (reports.Count(r => r.Song.IsBadAudio) is var bad and > 0 ? $" · {bad} con audio de mala calidad" : ""),
            "",
        };
        lines.AddRange(reports.Select(r => r.Line));
        var flagged = reports.Where(r => r.Song.IsBadAudio).ToList();
        if (flagged.Count > 0)
        {
            lines.Add("");
            lines.Add("Audio de mala calidad (conviene buscar un audio mejor y volver a convertirlas):");
            lines.AddRange(flagged.Select(r => $"  ⚠ {r.Song.Display}: {r.Song.Quality!.Summary}"));
        }
        File.WriteAllText(path, string.Join(Environment.NewLine, lines), new UTF8Encoding(true));
        return path;
    }
}
