using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Input;
using System.Windows.Threading;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// "Convertir karaokes en lote": pick one or more UltraStar folders, and the app turns every song
/// into a folder the game can play — voice from the .txt, instruments from the AI, exported ready.
/// </summary>
public sealed class BatchImportViewModel : INotifyPropertyChanged
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly StringBuilder _log = new();
    private CancellationTokenSource? _cts;

    private string _destination = "";
    private string _charter = "";
    private bool _generateInstruments = true;
    private bool _drums = true, _bass = true, _guitar = true, _keys;
    private bool _guitarFill = true, _starPower = true, _beatGrid = true, _syncVoice = true;
    private string _guitarEngine = AppSettings.GuitarEngine;
    private string _drumEngine = AppSettings.DrumEngine;
    private string _bassEngine = AppSettings.BassEngine;
    private bool _skipExisting = true, _keepWorkFiles, _copyCover = true, _copyVideo;
    private bool _isBusy, _isScanning;
    private string _stage = "";
    private string _currentSong = "";
    private double _songProgress, _totalProgress;
    private string _summary = "";
    private string _envStatus = "";
    private string _eta = "";
    private bool _envReady;

    public BatchImportViewModel()
    {
        _destination = AppSettings.ExportFolder;
        _charter = AppSettings.Charter;
        AddFolderCommand   = new RelayCommand(() => AddFolderRequested?.Invoke(), () => !IsBusy && !_isScanning);
        BrowseDestCommand  = new RelayCommand(() => DestinationRequested?.Invoke(), () => !IsBusy);
        ClearCommand       = new RelayCommand(() => { Songs.Clear(); RaiseCounts(); }, () => Songs.Count > 0 && !IsBusy);
        SelectAllCommand   = new RelayCommand(() => SetAll(true), () => Songs.Count > 0 && !IsBusy);
        SelectNoneCommand  = new RelayCommand(() => SetAll(false), () => Songs.Count > 0 && !IsBusy);
        UnselectBadCommand = new RelayCommand(UnselectBadAudio, () => HasBadAudio && !IsBusy);
        StartCommand       = new RelayCommand(() => _ = RunAsync(), () => CanStart);
        CancelCommand      = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        OpenDestCommand    = new RelayCommand(OpenDestination, () => Directory.Exists(_destination));
        _ = CheckEnvironmentAsync();
    }

    public event Action? AddFolderRequested;
    public event Action? DestinationRequested;

    public ICommand AddFolderCommand { get; }
    public ICommand BrowseDestCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand SelectNoneCommand { get; }
    public ICommand UnselectBadCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenDestCommand { get; }

    public ObservableCollection<BatchSong> Songs { get; } = [];

    // ── the list ──────────────────────────────────────────────────────

    public int SelectedCount => Songs.Count(s => s.Selected && s.CanConvert);
    public string CountsLabel => Songs.Count == 0
        ? L.T("Añade la carpeta de canciones de UltraStar (por ejemplo la carpeta «songs»): se buscan todas las que tengan un .txt de karaoke.")
        : L.X("{0} canciones encontradas · {1} marcadas{2}{3}{4}{5}", Songs.Count, SelectedCount, Songs.Count(s => !s.CanConvert) is var bad && bad > 0 ? L.F($" · {bad} sin audio (no se pueden convertir)") : "", Songs.Count(s => s.Singers > 1) is var duets && duets > 0 ? duets == 1 ? L.T(" · 1 dueto") : L.F($" · {duets} duetos") : "", BadAudioCount is var poor && poor > 0 ? L.F($" · ⚠ {poor} con audio de mala calidad") : "", Songs.Count(s => s.Audio is not null && s.Quality is null) is var pending && pending > 0 ? L.F($" · analizando el audio ({pending})…") : "");

    /// <summary>Adds every karaoke of a folder tree (the songs already in the list are not repeated).</summary>
    public async Task AddFolderAsync(string folder)
    {
        _isScanning = true;
        Stage = L.F($"Buscando karaokes en {Path.GetFileName(folder.TrimEnd('\\', '/'))}…");
        Raise();
        try
        {
            var found = await Task.Run(() => UltraStarScan.Scan(folder, CancellationToken.None, AppendLog));
            int added = 0;
            foreach (var song in found)
            {
                if (Songs.Any(s => string.Equals(s.TxtPath, song.TxtPath, StringComparison.OrdinalIgnoreCase))) continue;
                song.Selected = song.CanConvert;
                song.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(BatchSong.Selected)) RaiseCounts(); };
                Songs.Add(song);
                added++;
            }
            Stage = added == 0 ? L.T("No se encontró ningún karaoke con notas en esa carpeta.") : L.F($"{added} canciones añadidas.");
            AppendLog(Stage);
            _ = AnalyzeAudioAsync();
        }
        catch (Exception ex)
        {
            Stage = L.X("No se pudo leer la carpeta: {0}", ex.Message);
            AppLog.Error("batch scan", ex);
        }
        finally
        {
            _isScanning = false;
            RaiseCounts();
        }
    }

    /// <summary>Another audio for one song (a better copy): its quality is looked at again and the voice is placed on it.</summary>
    public void UseAudio(BatchSong song, string path)
    {
        if (IsBusy || !File.Exists(path)) return;
        bool had = song.Audio is not null;
        song.OtherAudio = !string.Equals(song.Audio, path, StringComparison.OrdinalIgnoreCase) || song.OtherAudio;
        song.Audio = path;
        if (!had && song.CanConvert) song.Selected = true;
        AppendLog(L.F($"{song.Display}: audio cambiado por {Path.GetFileName(path)}. Al convertir se coloca la voz sobre él."));
        _ = AnalyzeAudioAsync();
        RaiseCounts();
    }

    private void SetAll(bool value)
    {
        foreach (var s in Songs) s.Selected = value && s.CanConvert;
        RaiseCounts();
    }

    private bool _analyzing;

    /// <summary>
    /// Looks at the audio of every song of the list that has not been looked at (three at a time, ~0.3 s
    /// each): the bad ones get a ⚠ in the list and in the report. They are still converted.
    /// </summary>
    private async Task AnalyzeAudioAsync()
    {
        if (_analyzing) return;
        _analyzing = true;
        try
        {
            while (Songs.FirstOrDefault(s => s.Quality is null && s.Audio is not null) is not null)
            {
                var batch = Songs.Where(s => s.Quality is null && s.Audio is not null).Take(3).ToList();
                var results = await Task.WhenAll(batch.Select(s => Task.Run(() => AudioQuality.Analyze(s.Audio!, s.DurationMs))));
                for (int i = 0; i < batch.Count; i++) batch[i].Quality = results[i];
                RaiseCounts();
            }
        }
        catch (Exception ex) { AppLog.Error("batch audio quality", ex); }
        finally { _analyzing = false; RaiseCounts(); }
    }

    public int BadAudioCount => Songs.Count(s => s.IsBadAudio);
    public bool HasBadAudio => BadAudioCount > 0;

    /// <summary>Unticks the songs whose audio is bad (the user decides: they are converted when ticked).</summary>
    private void UnselectBadAudio()
    {
        foreach (var s in Songs.Where(s => s.IsBadAudio)) s.Selected = false;
        RaiseCounts();
    }

    // ── options ───────────────────────────────────────────────────────

    public string Destination
    {
        get => _destination;
        set { _destination = value ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(DestinationInfo)); Raise(); }
    }
    public string DestinationInfo => _destination.Trim().Length == 0
        ? L.T("Elige la carpeta donde se guardarán las canciones listas para el juego.")
        : Directory.Exists(_destination) ? L.F($"Cada canción irá a «{_destination}\\Artista - Título».")
        : L.T("Esa carpeta no existe todavía: se creará.");

    public string Charter { get => _charter; set { _charter = value ?? ""; OnPropertyChanged(); } }

    public bool GenerateInstruments
    {
        get => _generateInstruments;
        set { _generateInstruments = value; OnPropertyChanged(); OnPropertyChanged(nameof(TimeHint)); Raise(); }
    }
    public bool Drums      { get => _drums;      set { _drums = value;      OnPropertyChanged(); OnPropertyChanged(nameof(TimeHint)); } }
    public bool Bass       { get => _bass;       set { _bass = value;       OnPropertyChanged(); OnPropertyChanged(nameof(TimeHint)); } }
    public bool Guitar     { get => _guitar;     set { _guitar = value;     OnPropertyChanged(); OnPropertyChanged(nameof(TimeHint)); } }
    public bool Keys       { get => _keys;       set { _keys = value;       OnPropertyChanged(); OnPropertyChanged(nameof(TimeHint)); } }
    public bool GuitarFill { get => _guitarFill; set { _guitarFill = value; OnPropertyChanged(); } }
    /// <summary>Who writes the guitar: the same setting as the generator window.</summary>
    public string GuitarEngine { get => _guitarEngine; set { _guitarEngine = GuitarEngines.Normalize(value); AppSettings.GuitarEngine = _guitarEngine; OnPropertyChanged(); } }
    public IReadOnlyList<EngineOption> GuitarEngineOptions => GuitarEngines.Options;
    /// <summary>Who writes the drums: the same setting as the generator window.</summary>
    public string DrumEngine { get => _drumEngine; set { _drumEngine = DrumEngines.Normalize(value); AppSettings.DrumEngine = _drumEngine; OnPropertyChanged(); } }
    public IReadOnlyList<EngineOption> DrumEngineOptions => DrumEngines.Options;
    /// <summary>Who hears the bass: the same setting as the generator window (MuScriptor needs the Hugging Face account connected there).</summary>
    public string BassEngine { get => _bassEngine; set { _bassEngine = BassEngines.Normalize(value); AppSettings.BassEngine = _bassEngine; OnPropertyChanged(); OnPropertyChanged(nameof(TimeHint)); } }
    public IReadOnlyList<EngineOption> BassEngineOptions => BassEngines.Options;
    /// <summary>The grid follows the beats of the audio (Beat This!) instead of the karaoke's BPM.</summary>
    public bool BeatGrid { get => _beatGrid; set { _beatGrid = value; OnPropertyChanged(); } }
    /// <summary>The karaoke's notes are checked against the voice of the audio and moved when they are off.</summary>
    public bool SyncVoice { get => _syncVoice; set { _syncVoice = value; OnPropertyChanged(); OnPropertyChanged(nameof(TimeHint)); } }
    public bool StarPower  { get => _starPower;  set { _starPower = value;  OnPropertyChanged(); } }
    public bool SkipExisting { get => _skipExisting; set { _skipExisting = value; OnPropertyChanged(); } }
    public bool KeepWorkFiles { get => _keepWorkFiles; set { _keepWorkFiles = value; OnPropertyChanged(); } }
    public bool CopyCover { get => _copyCover; set { _copyCover = value; OnPropertyChanged(); } }
    public bool CopyVideo { get => _copyVideo; set { _copyVideo = value; OnPropertyChanged(); } }

    /// <summary>What the queue means in time, so 150 songs are not a surprise.</summary>
    public string TimeHint
    {
        get
        {
            int n = SelectedCount;
            if (n == 0) return "";
            if (!_generateInstruments) return L.X("{0} canciones · {1}", n, _syncVoice && VocalAiEnvironment.IsInstalled
                ? L.T("uno o varios minutos cada una (solo la voz, comprobando que cuadre).") : L.T("unos segundos cada una (solo la voz)."));
            return L.X("{0} canciones · varios minutos cada una: separar las pistas es lo que más tarda y depende de tu equipo (con 150 canciones cuenta con dejarlo toda la noche). Puedes parar y seguir después: las que ya estén hechas se saltan.", n);
        }
    }

    /// <summary>Time left, measured while it runs (the guess before starting is worth little).</summary>
    public string Eta { get => _eta; private set { _eta = value; OnPropertyChanged(); } }

    // ── the engine ────────────────────────────────────────────────────

    public string EnvStatus { get => _envStatus; private set { _envStatus = value; OnPropertyChanged(); } }
    public bool EnvReady { get => _envReady; private set { _envReady = value; OnPropertyChanged(); Raise(); } }

    private async Task CheckEnvironmentAsync()
    {
        EnvStatus = L.T("Comprobando el motor de IA…");
        try
        {
            if (!VocalAiEnvironment.IsInstalled)
            {
                EnvReady = false;
                EnvStatus = L.T("El motor de IA no está instalado: instálalo desde IA → Instalar la IA y vuelve aquí. Sin él se pueden convertir las voces, pero no generar instrumentos.");
                return;
            }
            var models = await ChartAiRunner.CheckAsync(CancellationToken.None);
            EnvReady = models.Ready;
            EnvStatus = models.Ready ? L.T("Motor de IA listo.") : L.X("{0} Descárgalos desde IA → Instalar la IA.", models.Summary);
        }
        catch (Exception ex)
        {
            EnvReady = false;
            EnvStatus = L.X("No se pudo comprobar el motor: {0}", ex.Message);
        }
        finally { Raise(); }
    }

    // ── running ───────────────────────────────────────────────────────

    public bool IsBusy { get => _isBusy; private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIdle)); Raise(); } }
    public bool IsIdle => !_isBusy;
    public string Stage { get => _stage; private set { _stage = value; OnPropertyChanged(); } }
    public string CurrentSong { get => _currentSong; private set { _currentSong = value; OnPropertyChanged(); } }
    public double SongProgress { get => _songProgress; private set { _songProgress = value; OnPropertyChanged(); } }
    public double TotalProgress { get => _totalProgress; private set { _totalProgress = value; OnPropertyChanged(); } }
    public string Summary { get => _summary; private set { _summary = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasSummary)); } }
    public bool HasSummary => _summary.Length > 0;
    public string Log => _log.ToString();

    public bool CanStart => !IsBusy && !_isScanning && SelectedCount > 0 && _destination.Trim().Length > 0
                            && (!_generateInstruments || EnvReady);

    private async Task RunAsync()
    {
        var queue = Songs.Where(s => s.Selected && s.CanConvert).ToList();
        if (queue.Count == 0) return;

        IsBusy = true;
        Summary = "";
        _cts = new CancellationTokenSource();
        foreach (var s in queue) s.Status = L.T("En cola");
        AppendLog(L.F($"— {queue.Count} canciones · destino: {_destination}"));
        AppSettings.ExportFolder = _destination;
        if (_charter.Trim().Length > 0) AppSettings.Charter = _charter.Trim();

        var options = new BatchOptions
        {
            Destination = _destination,
            GenerateInstruments = _generateInstruments,
            Drums = _drums, Bass = _bass, Guitar = _guitar, Keys = _keys,
            GuitarFill = _guitarFill, GuitarEngine = _guitarEngine, DrumEngine = _drumEngine, BassEngine = _bassEngine, BeatGrid = _beatGrid, SyncVoice = _syncVoice, StarPower = _starPower,
            SkipExisting = _skipExisting, KeepWorkFiles = _keepWorkFiles,
            CopyCover = _copyCover, CopyVideo = _copyVideo,
            Charter = _charter,
        };

        var started = DateTime.Now;
        var step = new Progress<BatchStep>(s =>
        {
            CurrentSong = $"{s.Index}/{s.Total} · {s.Song}";
            Stage = s.Stage;
            SongProgress = s.SongPct;
            TotalProgress = s.TotalPct;

            // songs that were already in the destination take no time: they must not skew the estimate
            int skipped = Songs.Count(x => x.Status == BatchSong.AlreadyDone);
            double done = Math.Max(0, s.Index - 1 - skipped) + Math.Clamp(s.SongPct / 100.0, 0, 1);
            double left = Math.Max(0, s.Total - skipped - done);
            var elapsed = DateTime.Now - started;
            if (done > 0.08 && elapsed.TotalSeconds > 30)
                Eta = left < 0.01
                    ? L.F($"Llevas {Span(elapsed)}")
                    : L.F($"Llevas {Span(elapsed)} · quedan unas {Span(TimeSpan.FromSeconds(elapsed.TotalSeconds * left / done))} a este ritmo");
        });
        var log = new Progress<string>(AppendLog);

        List<BatchSongReport> reports = [];
        bool cancelled = false;
        try
        {
            var runner = new UltraStarBatchRunner();
            reports = await runner.RunAsync(queue, options, step, log, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            AppendLog(L.T("Cancelado: las canciones ya convertidas se quedan en el destino."));
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
            AppLog.Error("batch run", ex);
        }
        finally
        {
            IsBusy = false;
            TotalProgress = cancelled ? TotalProgress : 100;
            SongProgress = 0;
            CurrentSong = "";
            Eta = "";
        }

        int ok = reports.Count(r => r.Ok), skipped = reports.Count(r => r.Skipped), failed = reports.Count(r => !r.Ok && !r.Skipped);
        Summary = (cancelled ? L.T("Cancelado. ") : L.T("Terminado. ")) +
                  (ok == 1 ? L.T("1 canción lista") : L.F($"{ok} canciones listas")) +
                  (skipped > 0 ? skipped == 1 ? L.T(" · 1 ya estaba") : L.F($" · {skipped} ya estaban") : "") +
                  (failed > 0 ? failed == 1 ? L.T(" · 1 con error") : L.F($" · {failed} con error") : "") + ".";
        Stage = Summary;
        if (reports.Count > 0)
        {
            try { AppendLog(L.X("Informe: {0}", UltraStarBatchRunner.WriteReport(options.Destination, reports))); }
            catch (Exception ex) { AppLog.Write("batch report: " + ex.Message); }
        }
        RaiseCounts();
    }

    private static string Span(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s"
        : t.TotalHours < 1 ? $"{t.TotalMinutes:0} min"
        : $"{t.TotalHours:0.#} h";

    private void OpenDestination()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_destination) { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Write("batch open: " + ex.Message); }
    }

    private void AppendLog(string line)
    {
        void Add()
        {
            _log.AppendLine(line);
            OnPropertyChanged(nameof(Log));
        }
        if (_dispatcher.CheckAccess()) Add();
        else _dispatcher.BeginInvoke(Add);
    }

    public void RaiseCounts()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CountsLabel));
        OnPropertyChanged(nameof(TimeHint));
        OnPropertyChanged(nameof(BadAudioCount));
        OnPropertyChanged(nameof(HasBadAudio));
        Raise();
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(IsIdle));
        foreach (var c in new[] { AddFolderCommand, BrowseDestCommand, ClearCommand, SelectAllCommand, SelectNoneCommand, UnselectBadCommand, StartCommand, CancelCommand, OpenDestCommand })
            (c as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
