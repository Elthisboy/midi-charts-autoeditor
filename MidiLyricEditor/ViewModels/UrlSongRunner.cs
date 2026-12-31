using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>One song of the link list: what was found and how its conversion went.</summary>
public sealed partial class UrlSong : INotifyPropertyChanged
{
    private bool _selected = true;
    private string _status = "";
    private bool? _duet;

    public required UrlSongInfo Info { get; init; }
    /// <summary>Two singers: each one gets a voice of their own (V1, V2). Starts as detected; the user has the last word.</summary>
    public bool Duet { get => _duet ?? Info.Duet; set { _duet = value; OnPropertyChanged(); } }
    public string DuetHint => (Info.Singers.Length > 0 ? L.F($"Artistas: {Info.Singers}.\n") : "") +
        (Info.Duet ? L.T("Detectada como dueto. Desmárcala si en realidad canta una sola persona.")
                   : L.T("No parece un dueto. Márcala si cantan dos personas por turnos."));
    public bool Selected { get => _selected; set { _selected = value; OnPropertyChanged(); } }
    /// <summary>Where the finished song is (null while it is not): «Abrir en el editor».</summary>
    public string? ResultFolder { get => _resultFolder; set { _resultFolder = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanOpen)); } }
    private string? _resultFolder;
    public bool CanOpen => _resultFolder is not null;
    public string Status { get => _status; set { _status = value; OnPropertyChanged(); } }

    public string Display => Info.Artist.Length > 0 ? $"{Info.Artist} — {Info.Title}" : Info.Title;
    public string DurationLabel => Info.Duration <= 0 ? "" : $"{(int)(Info.Duration / 60)}:{(int)Info.Duration % 60:D2}";
    public string SourceLabel => Info.Source == "spotify" ? "Spotify → YouTube" : "YouTube";
    public string FolderName => SongExporter.SuggestFolderName(Info.Artist, Info.Title.Length > 0 ? Info.Title : L.T("Canción"));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Songs from links, start to end: download the audio, the cover and the lyrics (LRCLIB), create the project
/// on the beat of the audio, generate the voice with the AI from the lyrics (the same import as the window:
/// lead; each singer apart in the songs marked as duets, backing vocals only when asked), the instruments with the AI, star power, and export
/// the finished folder. Nothing of the editor's open song is touched: each song is built off-screen.
/// </summary>
public sealed class UrlSongRunner(MainViewModel editor)
{
    /// <summary>Downloads a song with its lyrics and cover (the tests put their own).</summary>
    public Func<UrlSongInfo, string, IProgress<VocalAiProgress>?, IProgress<string>?, CancellationToken, Task<UrlSongInfo>> Fetch { get; init; }
        = VocalAiRunner.FetchUrlSongAsync;

    /// <summary>Looks for lyrics that say who sings each line of a duet (the tests put their own).</summary>
    public Func<string, IEnumerable<string>, double, CancellationToken, Task<List<List<ClueWord>>>> FindClues { get; init; }
        = AmllLyrics.Default.FindAsync;
    /// <summary>The search goes on while the voice is made; past this it is given up.</summary>
    private static readonly TimeSpan CluesTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The search of <see cref="FindClues"/>: whatever goes wrong, the song is made as without it.</summary>
    internal async Task<(List<List<ClueWord>> Found, string Problem)> SearchCluesAsync(string title, IEnumerable<string> artists, double seconds, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CluesTimeout);
        try { return (await FindClues(title, artists, seconds, limit.Token).WaitAsync(limit.Token), ""); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            AppLog.Write("amll: " + ex.Message);
            return ([], ex is OperationCanceledException ? L.T("tardó demasiado") : L.T("no hay conexión con ella"));
        }
        catch (OperationCanceledException) { return ([], ""); }       // the caller stops by itself
    }

    public async Task<List<BatchSongReport>> RunAsync(IReadOnlyList<UrlSong> songs, BatchOptions o, IProgress<BatchStep> step,
                                                      IProgress<string> log, CancellationToken ct)
    {
        var reports = new List<BatchSongReport>();
        Directory.CreateDirectory(o.Destination);
        int index = 0;
        foreach (var song in songs)
        {
            ct.ThrowIfCancellationRequested();
            index++;
            var report = new BatchSongReport { Song = new BatchSong { Folder = song.FolderName, TxtPath = "", Artist = song.Info.Artist, Title = song.Info.Title } };
            reports.Add(report);
            var watch = Stopwatch.StartNew();
            var dest = Path.Combine(o.Destination, song.FolderName);
            var work = Path.Combine(o.Destination, UltraStarBatchRunner.WorkFolderName, song.FolderName);
            try
            {
                if (o.SkipExisting && File.Exists(Path.Combine(dest, "notes.mid")))
                {
                    report.Skipped = true;
                    report.Message = L.T("ya estaba en la carpeta de destino");
                    report.Folder = dest;
                    song.Status = BatchSong.AlreadyDone;
                    song.ResultFolder = dest;
                    log.Report(L.F($"— {song.Display}: ya estaba en el destino, se salta."));
                    continue;
                }
                song.Status = L.T("Convirtiendo…");
                bool made = await ConvertAsync(song, o, dest, work, report, (text, pct) => step.Report(new BatchStep(index, songs.Count, song.Display, text, pct)), log, ct);
                if (!made) continue;          // no lyrics: it waits for the user, the others go on
                report.Ok = true;
                song.ResultFolder = report.Folder;
                song.Status = report.Message.Length > 0 ? L.T("Lista ⚠") : L.T("Lista");
                log.Report(L.X("OK {0}: {1} notas de voz{2} → {3} ({4:0.0} min){5}", song.Display, report.VocalNotes, report.InstrumentNotes > 0 ? L.F($", {report.InstrumentNotes} de instrumentos") : "", Path.GetFileName(report.Folder), watch.Elapsed.TotalMinutes, report.Message.Length > 0 ? " · " + report.Message : ""));
                if (report.Folder is not null) AppSettings.AddRecent(Path.Combine(report.Folder, "notes.mid"));
            }
            catch (OperationCanceledException)
            {
                song.Status = L.T("Cancelada");
                throw;
            }
            catch (Exception ex)
            {
                report.Ok = false;
                report.Message = ex.Message;
                song.Status = L.T("Error");
                log.Report($"ERROR {song.Display}: {ex.Message}");
                AppLog.Error("url song " + song.Display, ex);
            }
            finally
            {
                report.Seconds = watch.Elapsed.TotalSeconds;
                if (!o.KeepWorkFiles) UltraStarBatchRunner.TryDelete(work);
            }
        }
        var root = Path.Combine(o.Destination, UltraStarBatchRunner.WorkFolderName);
        try
        {
            var downloads = Path.Combine(root, "_descargas");
            if (!o.KeepWorkFiles && Directory.Exists(downloads) && Directory.GetFileSystemEntries(downloads).Length == 0) Directory.Delete(downloads);
            if (!o.KeepWorkFiles && Directory.Exists(root) && Directory.GetFileSystemEntries(root).Length == 0) Directory.Delete(root);
        }
        catch (Exception ex) { AppLog.Write("url clean root: " + ex.Message); }
        return reports;
    }

    /// <summary>False: nothing was made, because the lyrics were not found and the user has to say what to do.</summary>
    private async Task<bool> ConvertAsync(UrlSong song, BatchOptions o, string dest, string work, BatchSongReport report,
                                    Action<string, double> stage, IProgress<string> log, CancellationToken ct)
    {
        if (Directory.Exists(work)) UltraStarBatchRunner.TryDelete(work);
        // the download is kept apart until the song is finished: a failed or stopped song does not download again
        var dl = DownloadDir(o, song);

        // ── 1. audio, cover and lyrics ────────────────────────────────
        stage(L.T("Descargando…"), 1);
        var fetchProgress = new Progress<VocalAiProgress>(p => stage(p.Message, 1 + 0.11 * Math.Clamp(p.Pct, 0, 100)));
        var info = await Fetch(song.Request(), dl, fetchProgress, log, ct);
        var audio = Path.Combine(dl, "song.ogg");
        if (!File.Exists(audio)) throw new InvalidOperationException(L.T("no se pudo descargar el audio"));
        var title = info.Title.Length > 0 ? info.Title : song.Info.Title;
        var artist = info.Artist.Length > 0 ? info.Artist : song.Info.Artist;

        string lyrics = "", lang = "en";
        var lyricsPath = Path.Combine(dl, "lyrics.txt");
        bool given = song.Lyrics.Trim().Length > 0;
        if (!song.InstrumentsOnly && (given || (info.HasLyrics && File.Exists(lyricsPath))))
        {
            var raw = given ? song.Lyrics : await File.ReadAllTextAsync(lyricsPath, ct);
            if (LrcFile.LooksLikeLrc(raw)) raw = LrcFile.ToPlainLyrics(raw);
            lang = LyricsCheck.DetectLanguage(raw) ?? "en";
            // «[Intro]», «(Estrofa)», «[Coro x2]» go; «(oh oh)» stays: backing vocals
            lyrics = LyricsFixer.Fix(raw, lang, stripHeaders: true).Text;
            var from = given ? L.T("revisada en la lista") : info.LyricsSource switch
            {
                "youtube-subs" => L.T("de los subtítulos del vídeo"),
                "youtube-auto" => L.T("de los subtítulos automáticos del vídeo"),
                _ => "de LRCLIB",
            };
            log.Report(L.F($"   Letra {from}: {lyrics.Split('\n').Count(l => l.Trim().Length > 0)} líneas ({(lang == "es" ? L.T("español") : L.T("inglés"))})"));
            if (!given && info.LyricsSource == "youtube-auto")
                report.Message = L.T("letra de los subtítulos automáticos de YouTube: conviene revisarla");
            else if (!given && info.LyricsNote.Length > 0)
                report.Message = info.LyricsNote;
        }
        if (lyrics.Trim().Length == 0)
        {
            if (!song.InstrumentsOnly)
            {
                // minutes of work for a song without karaoke is not what was asked for: the user decides first
                song.AskForLyrics(info.LyricsNote);
                report.Message = L.T("falta la letra");
                log.Report(L.X("⚠ {0}: ni LRCLIB ni los subtítulos del vídeo tienen la letra{1}. No se ha creado: queda en la lista esperando la letra.", song.Display, info.LyricsNote.Length > 0 ? $" ({info.LyricsNote})" : ""));
                return false;
            }
            log.Report(L.T("   Solo instrumentos, sin voces."));
        }

        // ── 2. the project, on the beat of the audio ──────────────────
        stage(L.T("Escuchando el pulso de la canción…"), 13);
        double bpm = 120, firstBeat = 0;
        List<double>? beats = null, downbeats = null;
        if (o.BeatGrid)
        {
            try
            {
                var t = await VocalAiRunner.EstimateTempoAsync(audio, ct);
                bpm = t.Bpm > 0 ? t.Bpm : 120;
                firstBeat = t.FirstBeatMs;
                if (t.BeatTimes.Count >= 8)
                {
                    beats = t.BeatTimes.Select(s => s * 1000).ToList();
                    downbeats = t.DownbeatTimes.Select(s => s * 1000).ToList();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log.Report(L.X("   No se pudo leer el pulso ({0}): se usa un BPM fijo", ex.Message)); }
        }
        var project = SongProject.Create(new SongProject.Options
        {
            Folder = work,
            Title = title,
            Artist = artist,
            Charter = o.Charter,
            Genre = info.Genre,
            Year = info.Year,
            Bpm = bpm,
            FirstBeatMs = firstBeat,
            BeatsMs = beats,
            DownbeatsMs = downbeats,
            AudioPath = audio,
        });
        report.BeatMapped = beats is not null;
        if (info.Cover.Length > 0 && File.Exists(info.Cover))
            UltraStarBatchRunner.TryCopy(info.Cover, Path.Combine(work, "album" + Path.GetExtension(info.Cover).ToLowerInvariant()));
        if (info.Album.Length > 0 && SongIni.TryLoad(work) is { } albumIni)
        {
            albumIni.Set("album", info.Album);
            albumIni.Save(Path.Combine(work, "song.ini"));
        }
        var songAudio = project.CopiedAudio ?? SongProject.AudioFiles(work).FirstOrDefault() ?? audio;
        double totalMs = SongProject.AudioLengthMs(songAudio) ?? info.Duration * 1000;

        // ── 3. the voice, from the lyrics ─────────────────────────────
        if (lyrics.Length > 0)
        {
            stage(L.T("Voces: preparando…"), 16);
            var vm = new MainViewModel();
            editor.ReRegisterPlayback();          // the off-screen copy must not take over the editor's playback
            if (!vm.LoadMidiFile(project.MidiPath, remember: false)) throw new InvalidOperationException(L.T("no se pudo abrir el proyecto"));
            var ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false, workDir: Path.Combine(work, ".mle"),
                                          audio: (songAudio, false))
            {
                LyricsText = lyrics,
            };
            if (lang == "es") ai.IsSpanish = true; else ai.IsEnglish = true;
            bool duet = song.Duet;
            ai.SetSongVoices(duet, o.Harmonies);
            ai.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(VocalAiViewModel.Progress) or nameof(VocalAiViewModel.StageText))
                    stage(L.X("Voces: {0}", ai.StageText), 16 + 0.3 * Math.Clamp(ai.Progress, 0, 100));
            };
            // the marks the user wrote are the answer: nothing to look for
            bool marked = LyricsVoices.Parse(lyrics).Any(l => l.Singer is not null || l.BothLine);
            var clues = duet && o.SearchSingers && !marked
                ? SearchCluesAsync(title, [artist, song.Info.Artist, info.Singers, song.Info.Singers, .. info.AltArtists, .. song.Info.AltArtists], totalMs / 1000, ct)
                : null;
            await ai.GenerateAndWaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!ai.HasResult) throw new InvalidOperationException(L.X("las voces: {0}", ai.StageText));
            if (clues is not null)
            {
                var (found, problem) = await clues;
                ct.ThrowIfCancellationRequested();
                log.Report(L.X("   Quién canta (AMLL): {0}", problem.Length > 0 ? L.X("{0}, se deja el reparto detectado", problem)
                    : found.Count == 0 ? L.T("no tiene esta canción con dos cantantes, se deja el reparto detectado") : ai.UseFoundClues(found)));
            }
            ai.ImportResult();
            if (duet) log.Report(L.F($"   Dueto: V1 {vm.NotesOf(VoiceId.Harmony1).Count} notas, V2 {vm.NotesOf(VoiceId.Harmony2).Count} notas"));
            ai.Closed();
            vm.ExportMidiTo(project.MidiPath);
        }

        // ── 4. star power of the voice, the instruments, the export ───
        var service = new MidiLyricService();
        service.Load(project.MidiPath);
        var notes = service.GetAllVoiceVocalNotes();
        report.VocalNotes = notes.Count(n => n.Voice == VoiceId.Main);
        if (o.StarPower && notes.Count > 0)
        {
            var phrases = service.GetPhrases();
            var overdrive = StarPowerPlanner
                .PlanVocalOverdrive(phrases.Where(p => p.Voice == VoiceId.Main).ToList(), notes.Where(n => n.Voice == VoiceId.Main).ToList(), totalMs)
                .Select(s => new VocalPhrase { Voice = VoiceId.Main, Pitch = MidiLyricService.OverdrivePitch, StartMs = s.StartMs, EndMs = s.EndMs })
                .ToList();
            service.ApplyVocals(notes, phrases, null, overdrive);
        }
        var tracks = o.GenerateInstruments
            ? await UltraStarBatchRunner.InstrumentsAsync(service, work, songAudio, o, totalMs, bpm,
                (text, pct) => stage(text, 46 + 0.55 * Math.Clamp(pct - 10, 0, 80)), log, report, ct)
            : [];
        service.Write(project.MidiPath);

        stage(L.T("Exportando la canción…"), 94);
        report.Folder = UltraStarBatchRunner.ExportSong(service, work, dest, o, tracks, notes, totalMs);
        if (!o.KeepWorkFiles) UltraStarBatchRunner.TryDelete(dl);
        stage(L.T("Lista"), 100);
        return true;
    }

    public static string DownloadDir(BatchOptions o, UrlSong song) =>
        Path.Combine(o.Destination, UltraStarBatchRunner.WorkFolderName, "_descargas", song.DownloadName);
}
