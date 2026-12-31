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
    private string? _audio;
    /// <summary>The audio of the karaoke folder, or the one the user picked instead.</summary>
    public string? Audio
    {
        get => _audio;
        set
        {
            _audio = value;
            _quality = null;
            foreach (var p in new[] { nameof(Audio), nameof(Info), nameof(CanConvert), nameof(Quality), nameof(QualityLabel), nameof(QualityTip), nameof(IsBadAudio), nameof(IsFairAudio) })
                OnPropertyChanged(p);
        }
    }
    /// <summary>The audio is not the karaoke's own: the voice has to be placed on it before anything else.</summary>
    public bool OtherAudio { get; set; }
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
    public static string AlreadyDone => L.T("Ya estaba");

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
        { Level: AudioQualityLevel.Good } => L.T("✓ buena"),
        { IsBad: true } q => L.X("⚠ mala: {0}", q.Problems[0]),
        var q => L.X("regular: {0}", q.Problems[0]),
    };
    public string QualityTip => _quality is null ? L.T("Analizando el audio…") : _quality.Problems.Count == 0
        ? L.F($"Sin problemas: {Describe(_quality)}")
        : L.X("{0}\n\n{1}\nSe convierte igual; con mala calidad el karaoke puede sonar peor y los instrumentos generados salen menos precisos.", string.Join("\n", _quality.Problems), Describe(_quality));

    private static string Describe(AudioQualityReport q) =>
        $"{q.SampleRate / 1000.0:0.#} kHz, {(q.Channels == 1 ? L.T("mono") : L.T("estéreo"))}" +
        (q.Kbps > 0 ? $", {q.Kbps} kbps" : "") +
        (q.CutoffHz is { } c ? L.F($", agudos hasta {c / 1000:0.#} kHz") : L.T(", agudos completos")) +
        (q.IsUpscaled ? L.T(" (re-codificado desde una copia peor)") : "");

    public bool CanConvert => Audio is not null && NoteCount > 0;
    public string Display => Artist.Length > 0 ? $"{Artist} — {Title}" : Title.Length > 0 ? Title : Path.GetFileName(Folder);
    public string Info
    {
        get
        {
            var parts = new List<string> { L.F($"{NoteCount} notas") };
            if (Singers > 1) parts.Add(L.F($"dueto ({Singers} cantantes)"));
            parts.Add(Audio is null ? L.T("⚠ sin audio") : Path.GetFileName(Audio));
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
                log?.Invoke(L.F($"No se pudo leer {Path.GetFileName(txt)}: {ex.Message}"));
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
    public string DrumEngine { get; init; } = VocalAi.DrumEngines.Fusion;
    /// <summary>Who hears the bass (the same choice as in the generator window).</summary>
    public string BassEngine { get; init; } = VocalAi.BassEngines.Fusion;
    /// <summary>
    /// The grid follows the beats heard in the audio (Beat This!) instead of the karaoke's BPM, which is
    /// only a timing unit for the lyrics and constant for the whole song.
    /// </summary>
    public bool BeatGrid { get; init; } = true;
    /// <summary>Check the karaoke's notes against the voice of the audio, and move them when they are off.</summary>
    public bool SyncVoice { get; init; } = true;
    /// <summary>Songs from links: also the backing vocals. Off: only the lead (and each singer of a duet).</summary>
    public bool Harmonies { get; init; }
    /// <summary>Songs from links marked as duets: look on the Internet for who sings each line.</summary>
    public bool SearchSingers { get; init; }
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
    /// <summary>What was moved to make the voice match the audio (ms).</summary>
    public double VoiceOffsetMs { get; set; }
    /// <summary>What the user should look at in the finished song.</summary>
    public List<string> Warnings { get; } = [];

    public string Line
    {
        get
        {
            var what = Skipped ? "—" : Ok ? "OK" : "ERROR";
            var detail = Message;
            if (Ok)
            {
                detail = L.X("{0} notas de voz{1} · {2:0.0} min", VocalNotes, InstrumentNotes > 0 ? L.F($", {InstrumentNotes} de instrumentos") : "", Seconds / 60);
                if (VoiceOffsetMs != 0) detail += L.F($" · voz movida {VoiceOffsetMs:+0;-0} ms");
                if (Folder is not null) detail += " · " + System.IO.Path.GetFileName(Folder);
                foreach (var w in Warnings) detail += " · ⚠ " + w;
            }
            if (Song.Quality is { Level: AudioQualityLevel.Bad or AudioQualityLevel.Fair } q)
                detail += L.F($" · ⚠ audio {(q.IsBad ? L.T("de mala calidad") : L.T("regular"))}: {q.Summary}");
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
            step.Report(new BatchStep(index, songs.Count, song.Display, L.T("Empezando…"), 0));

            try
            {
                var dest = Path.Combine(o.Destination, song.FolderName);
                if (o.SkipExisting && File.Exists(Path.Combine(dest, "notes.mid")))
                {
                    report.Skipped = true;
                    report.Message = L.T("ya estaba en la carpeta de destino");
                    report.Folder = dest;
                    song.Status = BatchSong.AlreadyDone;
                    log.Report(L.F($"— {song.Display}: ya estaba en el destino, se salta."));
                    continue;
                }
                if (song.Audio is null) throw new InvalidOperationException(L.T("la carpeta no tiene audio"));

                // the list analyses the audio in the background; a batch started before it got here does it now
                song.Quality ??= await Task.Run(() => AudioQuality.Analyze(song.Audio, song.DurationMs), ct);
                if (song.IsBadAudio) log.Report(L.F($"⚠ {song.Display}: audio de mala calidad ({song.Quality!.Summary}); se convierte igual."));
                song.Status = L.T("Convirtiendo…");
                await ConvertAsync(song, o, dest, report, step, log, index, songs.Count, ct);
                report.Ok = true;
                song.Status = L.T("Lista");
                log.Report(L.X("OK {0}: {1} notas de voz{2} → {3} ({4:0.0} min){5}", song.Display, report.VocalNotes, report.InstrumentNotes > 0 ? L.F($", {report.InstrumentNotes} de instrumentos") : "", Path.GetFileName(report.Folder), watch.Elapsed.TotalMinutes, song.IsBadAudio ? L.F($" · ⚠ audio de mala calidad: {song.Quality!.Summary}") : ""));
                if (song.IsBadAudio || report.Warnings.Count > 0) song.Status = L.T("Lista ⚠");
                foreach (var w in report.Warnings) log.Report($"   ⚠ {w}");
            }
            catch (OperationCanceledException)
            {
                song.Status = L.T("Cancelada");
                report.Message = L.T("cancelada");
                throw;
            }
            catch (Exception ex)
            {
                report.Ok = false;
                report.Message = ex.Message;
                song.Status = L.T("Error");
                log.Report($"ERROR {song.Display}: {ex.Message}");
                AppLog.Error("batch " + song.Display, ex);
                // half-finished work is of no use: it starts from scratch on the next run
                if (!o.KeepWorkFiles) TryDelete(Path.Combine(o.Destination, WorkFolderName, song.FolderName));
                TryDelete(VoiceFolder(o, song));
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
            log.Report(L.F($"   Pulso: {t.BeatTimes.Count} tiempos, {t.DownbeatTimes.Count} compases (≈ {t.Bpm:0.#} BPM)"));
            return (t.BeatTimes.Select(s => s * 1000).ToList(), t.DownbeatTimes.Select(s => s * 1000).ToList());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.Report(L.X("   No se pudo leer el pulso ({0}): se usa el BPM del karaoke", ex.Message));
            return (null, null);
        }
    }

    /// <summary>Where the voice is separated to check the karaoke against it; always removed.</summary>
    private static string VoiceFolder(BatchOptions o, BatchSong song) => Path.Combine(o.Destination, WorkFolderName, song.FolderName + " (voz)");

    /// <summary>
    /// How much the karaoke has to move to sit on the voice of the audio (0 when it is fine, when it cannot be
    /// told or without the AI engine). An audio the user picked must match: there a doubt stops the song.
    /// </summary>
    private static async Task<double> VoiceOffsetAsync(BatchSong song, BatchOptions o, UltraStarSong karaoke, BatchSongReport report,
                                                       Action<string, double> stage, IProgress<string> log, CancellationToken ct)
    {
        if (!(o.SyncVoice || song.OtherAudio) || song.Audio is null) return 0;
        if (!VocalAiEnvironment.IsInstalled)
        {
            if (song.OtherAudio) report.Warnings.Add(L.T("audio cambiado sin comprobar la voz (hace falta el motor de IA): escucha si cuadra"));
            return 0;
        }
        var folder = VoiceFolder(o, song);
        try
        {
            stage(L.T("Comparando el karaoke con la voz del audio…"), 2);
            var notes = UltraStarImport.Build(karaoke, new UltraStarImportOptions { FitToRange = false }).Notes;
            var progress = new Progress<VocalAiProgress>(p => { if (p.Stage != "warn") stage(L.X("Voz: {0}", p.Message), 2 + 0.03 * Math.Clamp(p.Pct, 0, 100)); });
            var sync = await VocalAiRunner.SyncAsync(song.Audio, false, notes, folder, progress, ct);
            if (song.OtherAudio && !sync.Sure)
                throw new WrongAudioException(L.T("en el audio elegido no se reconoce la voz de este karaoke"));
            if (sync.Warning is { } w) report.Warnings.Add(w);
            report.VoiceOffsetMs = Math.Round(sync.CorrectionMs);
            log.Report(!sync.Sure ? L.T("   Voz: no se pudo comprobar la sincronía") : report.VoiceOffsetMs != 0
                ? L.F($"   Voz: el karaoke estaba a {-report.VoiceOffsetMs:+0;-0} ms de la voz; corregido")
                : L.F($"   Voz: el karaoke cuadra ({sync.OffsetMs:+0;-0;0} ms)"));
            return report.VoiceOffsetMs;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not WrongAudioException)
        {
            log.Report(L.X("   No se pudo comparar el karaoke con la voz ({0}): se dejan sus tiempos", ex.Message));
            if (song.OtherAudio) report.Warnings.Add(L.T("audio cambiado sin comprobar la voz: escucha si cuadra"));
            return 0;
        }
        finally { TryDelete(folder); }
    }

    private sealed class WrongAudioException(string message) : Exception(message);

    /// <summary>Notes moved before the start of the audio are cut there; the ones left with nothing go.</summary>
    internal static void TrimToStart(List<VocalNote> notes, List<VocalPhrase> phrases)
    {
        notes.RemoveAll(n => n.EndMs <= 10);
        foreach (var n in notes) if (n.StartMs < 0) n.StartMs = 0;
        phrases.RemoveAll(p => p.EndMs <= 10);
        foreach (var p in phrases) if (p.StartMs < 0) p.StartMs = 0;
    }

    /// <summary>Parts that came out nearly empty in a whole song: the instrument may hardly play, or was not heard.</summary>
    internal static IEnumerable<string> ThinParts(IEnumerable<InstrumentTrack> tracks, double totalMs)
    {
        if (totalMs < 60_000) yield break;
        foreach (var t in tracks)
        {
            int n = t.NotesByDifficulty[Difficulty.Expert].Count;
            if (n >= 30 * totalMs / 60_000) continue;
            var name = t.Instrument switch { InstrumentType.Drums => L.T("batería"), InstrumentType.Bass => L.T("bajo"), InstrumentType.Keys => L.T("teclado"), _ => L.T("guitarra") };
            yield return L.F($"{name} casi sin notas ({n} en Experto): revisa si de verdad suena tan poco");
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
        Stage(L.T("Creando el proyecto…"), 2);

        var karaoke = UltraStarSong.Load(song.TxtPath);
        double voiceOffset = await VoiceOffsetAsync(song, o, karaoke, report, Stage, log, ct);
        if (o.BeatGrid) Stage(L.T("Escuchando el pulso de la canción…"), 5);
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
            FirstBeatMs = FirstBeat(karaoke, voiceOffset),
            BeatsMs = beats,
            DownbeatsMs = downbeats,
            AudioPath = song.Audio,
        });
        report.BeatMapped = beats is not null;
        if (o.CopyCover && song.Cover is not null) TryCopy(song.Cover, Path.Combine(work, "album" + Path.GetExtension(song.Cover).ToLowerInvariant()));
        if (o.CopyVideo && song.Video is not null) TryCopy(song.Video, Path.Combine(work, "video" + Path.GetExtension(song.Video).ToLowerInvariant()));

        // ── 2. the voice of the karaoke (every singer of a duet) ──────
        Stage(L.T("Importando la voz del karaoke…"), 6);
        var service = new MidiLyricService();
        service.Load(project.MidiPath);

        var parts = UltraStarImport.BuildAll(karaoke, new UltraStarImportOptions
        {
            Voice = VoiceId.Main,
            GoldenAsOverdrive = true,
            OffsetMs = voiceOffset,
        });
        foreach (var (part, _) in parts)
        {
            TrimToStart(part.Notes, part.Phrases);
            TrimToStart([], part.Overdrive);
        }
        var notes = parts.SelectMany(p => p.Result.Notes).ToList();
        var phrases = parts.SelectMany(p => p.Result.Phrases).ToList();
        if (notes.Count == 0) throw new InvalidOperationException(L.T("el karaoke no tiene notas"));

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
        report.Warnings.AddRange(ThinParts(tracks, totalMs));

        // ── 4. song.ini with the difficulties, and the export ─────────
        Stage(L.T("Exportando la canción…"), 94);
        report.Folder = ExportSong(service, work, dest, o, tracks, notes, totalMs);
        if (!o.KeepWorkFiles) TryDelete(work);
    }

    /// <summary>The first beat of the karaoke's own grid, moved with the voice (whole beats keep it at the start).</summary>
    internal static double FirstBeat(UltraStarSong karaoke, double offsetMs)
    {
        double first = karaoke.SuggestedFirstBeatMs();
        if (offsetMs == 0) return first;
        double quarter = 60000.0 / Math.Max(1e-6, karaoke.SuggestedSongBpm());
        double moved = (first + offsetMs) % quarter;
        if (moved < 0) moved += quarter;
        return moved < 40 ? moved + quarter : moved;      // SongProject ignores a lead-in under 40 ms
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
            ["stems"] = L.T("Separando pistas"), ["stems6"] = L.T("Separando pistas"),
            ["drums"] = L.T("Batería"), ["bass"] = L.T("Bajo"), ["guitar"] = L.T("Guitarra"), ["keys"] = L.T("Teclado"),
        };
        var inner = new Progress<VocalAiProgress>(p =>
        {
            if (p.Stage == "warn") { log.Report(L.T("AVISO: ") + p.Message); return; }
            // the AI is most of the work of a song: 10 % … 85 %
            // the other stages (Fretformer 3, own model…) already say who is speaking
            stage(stageNames.TryGetValue(p.Stage, out var label) ? $"{label}: {p.Message}" : p.Message, 10 + 0.75 * Math.Clamp(p.Pct, 0, 100));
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
            log.Report(L.F($"El motor no pudo leer {Path.GetFileName(audio)} ({ex.Message}); se reintenta con el audio convertido a WAV."));
            stage(L.T("Convirtiendo el audio y reintentando…"), 12);
            result = await ChartAiRunner.RunAsync(Request(wav), inner, log, ct);
        }

        stage(L.T("Poniendo los instrumentos en el chart…"), 88);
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
            log.Report(L.X("No se pudo convertir el audio a WAV: {0}", ex.Message));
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
            L.F($"Conversión de karaokes de UltraStar — {DateTime.Now:dd/MM/yyyy HH:mm}"),
            L.X("{0} hechas · {1} saltadas · {2} con error{3}", reports.Count(r => r.Ok), reports.Count(r => r.Skipped), reports.Count(r => !r.Ok && !r.Skipped), reports.Count(r => r.Song.IsBadAudio) is var bad and > 0 ? L.F($" · {bad} con audio de mala calidad") : ""),
            "",
        };
        lines.AddRange(reports.Select(r => r.Line));
        var flagged = reports.Where(r => r.Song.IsBadAudio).ToList();
        if (flagged.Count > 0)
        {
            lines.Add("");
            lines.Add(L.T("Audio de mala calidad (conviene buscar un audio mejor y volver a convertirlas):"));
            lines.AddRange(flagged.Select(r => $"  ⚠ {r.Song.Display}: {r.Song.Quality!.Summary}"));
        }
        var check = reports.Where(r => r.Ok && r.Warnings.Count > 0).ToList();
        if (check.Count > 0)
        {
            lines.Add("");
            lines.Add(L.T("Para revisar:"));
            lines.AddRange(check.SelectMany(r => r.Warnings.Select(w => $"  ⚠ {r.Song.Display}: {w}")));
        }
        File.WriteAllText(path, string.Join(Environment.NewLine, lines), new UTF8Encoding(true));
        return path;
    }
}
