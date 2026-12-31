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
/// «Crear canciones desde YouTube / Spotify»: paste links (songs or playlists), check the songs found, and
/// each one is downloaded with its lyrics and cover and turned into a finished song (voice + instruments).
/// </summary>
public sealed class UrlImportViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _editor;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly StringBuilder _log = new();
    private CancellationTokenSource? _cts;

    private string _links = "";
    private string _destination, _charter;
    private bool _drums = true, _bass = true, _guitar = true, _keys = true;
    private bool _harmonies;           // experimental: always starts off
    private bool _starPower = true, _skipExisting = true, _keepWorkFiles;
    private bool _isBusy, _isResolving, _toolsReady, _engineReady, _installing;
    private string _stage = "", _currentSong = "", _summary = "", _envStatus = "", _eta = "";
    private double _songProgress, _totalProgress;

    public UrlImportViewModel(MainViewModel editor)
    {
        _editor = editor;
        _destination = AppSettings.ExportFolder;
        _charter = AppSettings.Charter;
        ResolveCommand = new RelayCommand(() => _ = ResolveAsync(), () => !IsBusy && !_isResolving && _links.Trim().Length > 0 && _toolsReady);
        InstallCommand = new RelayCommand(() => _ = InstallAsync(), () => !IsBusy && !_installing && !_toolsReady && VocalAiEnvironment.IsInstalled);
        BrowseDestCommand = new RelayCommand(() => DestinationRequested?.Invoke(), () => !IsBusy);
        ClearCommand = new RelayCommand(() => { Current = null; Songs.Clear(); RaiseCounts(); }, () => Songs.Count > 0 && !IsBusy);
        SelectAllCommand = new RelayCommand(() => SetAll(true), () => Songs.Count > 0 && !IsBusy);
        SelectNoneCommand = new RelayCommand(() => SetAll(false), () => Songs.Count > 0 && !IsBusy);
        StartCommand = new RelayCommand(() => _ = RunAsync(), () => CanStart);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy || _isResolving);
        OpenDestCommand = new RelayCommand(OpenDestination, () => Directory.Exists(_destination));
        OpenSongCommand = new RelayCommand<UrlSong>(s => { if (s?.ResultFolder is { } f) OpenSongRequested?.Invoke(f); });
        FindLyricsCommand = new RelayCommand(() => _ = FindLyricsAsync(), () => CanEditSong && _toolsReady && _current!.Title.Length > 0);
        _ = CheckAsync();
    }

    public event Action? DestinationRequested;
    /// <summary>The run ended with songs whose lyrics were not found.</summary>
    public event Action? LyricsNeeded;

    public ObservableCollection<UrlSong> Songs { get; } = [];
    public ICommand ResolveCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand BrowseDestCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand SelectNoneCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenDestCommand { get; }
    public ICommand FindLyricsCommand { get; }
    public ICommand OpenSongCommand { get; }
    /// <summary>A finished song is wanted in the editor (its folder).</summary>
    public event Action<string>? OpenSongRequested;

    /// <summary>One link per line: YouTube / YouTube Music videos or playlists, Spotify tracks, albums or playlists.</summary>
    public string Links { get => _links; set { _links = value; OnPropertyChanged(); Raise(); } }
    public string Destination { get => _destination; set { _destination = value; OnPropertyChanged(); OnPropertyChanged(nameof(DestinationInfo)); Raise(); } }
    public string DestinationInfo => _destination.Trim().Length == 0
        ? L.T("Elige dónde se crean las canciones (por ejemplo la carpeta Songs de Clone Hero o YARG).")
        : L.T("Cada canción queda en su carpeta «Artista - Título» dentro de esta.");
    public string Charter { get => _charter; set { _charter = value; OnPropertyChanged(); } }
    public bool Drums { get => _drums; set { _drums = value; OnPropertyChanged(); } }
    public bool Bass { get => _bass; set { _bass = value; OnPropertyChanged(); } }
    public bool Guitar { get => _guitar; set { _guitar = value; OnPropertyChanged(); } }
    public bool Keys { get => _keys; set { _keys = value; OnPropertyChanged(); } }
    /// <summary>Also the backing vocals as harmonies. Off unless asked: experimental.</summary>
    public bool Harmonies { get => _harmonies; set { _harmonies = value; OnPropertyChanged(); } }
    /// <summary>In the duets, look in AMLL for who sings each line. Remembered: it is a matter of privacy.</summary>
    public bool SearchSingers { get => AppSettings.SearchSingers; set { AppSettings.SearchSingers = value; OnPropertyChanged(); } }
    public bool StarPower { get => _starPower; set { _starPower = value; OnPropertyChanged(); } }
    public bool SkipExisting { get => _skipExisting; set { _skipExisting = value; OnPropertyChanged(); } }
    public bool KeepWorkFiles { get => _keepWorkFiles; set { _keepWorkFiles = value; OnPropertyChanged(); } }

    public int SelectedCount => Songs.Count(s => s.Selected);
    public string CountsLabel => Songs.Count == 0 ? "" : L.F($"{Songs.Count} canciones encontradas · {SelectedCount} marcadas");
    public string TimeHint => SelectedCount == 0 ? ""
        : L.F($"{SelectedCount} canciones · unos minutos cada una (descargar, la voz y los instrumentos con IA). Puedes parar y seguir: las que ya estén se saltan.");

    // ── the tools ─────────────────────────────────────────────────────

    public string EnvStatus { get => _envStatus; private set { _envStatus = value; OnPropertyChanged(); } }
    /// <summary>The engine or the instrument models are missing: the quick installer puts them all.</summary>
    public bool CanInstallAll => _checked && !(_toolsReady && _engineReady);
    private bool _checked;
    public bool NeedsInstall => VocalAiEnvironment.IsInstalled && !_toolsReady;

    /// <summary>The quick installer finished: look again.</summary>
    public void Recheck() { if (!IsBusy && !_installing) _ = CheckAsync(); }

    private async Task CheckAsync()
    {
        if (!VocalAiEnvironment.IsInstalled)
        {
            _checked = true;
            OnPropertyChanged(nameof(CanInstallAll));
            EnvStatus = L.T("El motor de IA no está instalado: instálalo desde IA → Instalar la IA.");
            return;
        }
        EnvStatus = L.T("Comprobando el motor…");
        _toolsReady = await VocalAiRunner.UrlToolsReadyAsync(CancellationToken.None);
        try { _engineReady = (await ChartAiRunner.CheckAsync(CancellationToken.None)).Ready; }
        catch { _engineReady = false; }
        EnvStatus = !_toolsReady
            ? L.T("Falta el descargador (yt-dlp y ffmpeg, unos 45 MB): pulsa «Instalar el descargador».")
            : _engineReady ? L.T("Listo.") : L.T("Faltan los modelos de instrumentos: descárgalos desde IA → Instalar la IA.");
        _checked = true;
        OnPropertyChanged(nameof(CanInstallAll));
        OnPropertyChanged(nameof(NeedsInstall));
        Raise();
        if (_resolveWhenReady && _toolsReady)
        {
            _resolveWhenReady = false;
            if (ResolveCommand.CanExecute(null)) ResolveCommand.Execute(null);
        }
    }

    private async Task InstallAsync()
    {
        _installing = true;
        Raise();
        try
        {
            await VocalAiEnvironment.InstallUrlToolsAsync(new Progress<string>(AppendLog), CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
            AppLog.Error("url tools install", ex);
        }
        finally { _installing = false; }
        await CheckAsync();
    }

    private bool _resolveWhenReady;

    /// <summary>Links pasted somewhere else (the start screen): they are read as soon as the tools are ready.</summary>
    public void AddLinks(string links)
    {
        if (links.Trim().Length == 0) return;
        Links = Links.Trim().Length == 0 ? links : Links.TrimEnd() + "\n" + links;
        if (_toolsReady) { if (ResolveCommand.CanExecute(null)) ResolveCommand.Execute(null); }
        else _resolveWhenReady = true;
    }

    // ── finding the songs ─────────────────────────────────────────────

    private async Task ResolveAsync()
    {
        var links = _links.Split(['\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
                          .Where(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase)).ToList();
        if (links.Count == 0) { Stage = L.T("Pega enlaces que empiecen por https://"); return; }
        _isResolving = true;
        _cts = new CancellationTokenSource();
        Raise();
        Stage = links.Count == 1 ? L.T("Leyendo el enlace…") : L.F($"Leyendo {links.Count} enlaces…");
        try
        {
            var found = await VocalAiRunner.ResolveUrlsAsync(links, new Progress<string>(AppendLog), _cts.Token);
            int added = 0;
            foreach (var f in found)
            {
                if (Songs.Any(s => s.Info.Url.Length > 0 ? s.Info.Url == f.Url : s.Display == $"{f.Artist} — {f.Title}")) continue;
                var song = new UrlSong { Info = f };
                song.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(UrlSong.Selected)) RaiseCounts(); };
                Songs.Add(song);
                added++;
            }
            Stage = added == 0 ? L.T("No se encontraron canciones nuevas en esos enlaces.") : L.F($"{added} canciones añadidas a la lista.");
            Links = "";
            Current ??= Songs.FirstOrDefault();
        }
        catch (OperationCanceledException) { Stage = L.T("Cancelado."); }
        catch (Exception ex)
        {
            Stage = L.X("No se pudo leer: {0}", ex.Message);
            AppLog.Error("url resolve", ex);
        }
        finally
        {
            _isResolving = false;
            RaiseCounts();
        }
    }

    private void SetAll(bool on)
    {
        foreach (var s in Songs) s.Selected = on;
        RaiseCounts();
    }

    // ── the names and the lyrics of the chosen song ───────────────────

    private UrlSong? _current;
    private bool _findingLyrics;

    /// <summary>The song of the list whose names and lyrics are shown below it.</summary>
    public UrlSong? Current
    {
        get => _current;
        set
        {
            _current = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCurrent));
            Raise();
        }
    }
    public bool HasCurrent => _current is not null;
    public bool CanEditSong => _current is not null && !IsBusy && !_findingLyrics;

    private async Task FindLyricsAsync()
    {
        if (_current is not { } song) return;
        _findingLyrics = true;
        Raise();
        song.LyricsNote = L.T("Buscando la letra en LRCLIB…");
        try
        {
            var options = new BatchOptions { Destination = _destination };
            var found = await VocalAiRunner.FindUrlLyricsAsync(song.Info, UrlSongRunner.DownloadDir(options, song), CancellationToken.None);
            if (found.Plain.Trim().Length > 0)
            {
                song.Lyrics = found.Plain;
                song.LyricsNote = found.Note.Length > 0 ? L.X("Revisa la letra: {0}.", found.Note) : L.T("Letra encontrada en LRCLIB.");
            }
            else song.LyricsNote = L.X("{0}. Pega la letra abajo o marca «Solo instrumentos».", found.Note.Length > 0 ? found.Note : L.T("LRCLIB no la tiene con ese artista y título"));
        }
        catch (Exception ex)
        {
            song.LyricsNote = L.X("No se pudo buscar: {0}", ex.Message);
            AppLog.Error("url lyrics", ex);
        }
        finally
        {
            _findingLyrics = false;
            Raise();
        }
    }

    // ── running ───────────────────────────────────────────────────────

    public bool IsBusy { get => _isBusy; private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIdle)); Raise(); } }
    public bool IsIdle => !_isBusy;
    public string Stage { get => _stage; private set { _stage = value; OnPropertyChanged(); } }
    public string CurrentSong { get => _currentSong; private set { _currentSong = value; OnPropertyChanged(); } }
    public double SongProgress { get => _songProgress; private set { _songProgress = value; OnPropertyChanged(); } }
    public double TotalProgress { get => _totalProgress; private set { _totalProgress = value; OnPropertyChanged(); } }
    public string Eta { get => _eta; private set { _eta = value; OnPropertyChanged(); } }
    public string Summary { get => _summary; private set { _summary = value; OnPropertyChanged(); } }
    public string Log => _log.ToString();

    public bool CanStart => !IsBusy && !_isResolving && SelectedCount > 0 && _destination.Trim().Length > 0 && _toolsReady && _engineReady;

    private async Task RunAsync()
    {
        var queue = Songs.Where(s => s.Selected).ToList();
        if (queue.Count == 0) return;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        foreach (var s in queue) s.Status = L.T("En cola");
        AppendLog(L.F($"— {queue.Count} canciones · destino: {_destination}"));
        AppSettings.ExportFolder = _destination;
        if (_charter.Trim().Length > 0) AppSettings.Charter = _charter.Trim();

        var options = new BatchOptions
        {
            Destination = _destination,
            GenerateInstruments = _drums || _bass || _guitar || _keys,
            Drums = _drums, Bass = _bass, Guitar = _guitar, Keys = _keys,
            GuitarEngine = AppSettings.GuitarEngine, DrumEngine = AppSettings.DrumEngine, BassEngine = AppSettings.BassEngine,
            SearchSingers = SearchSingers,
            Harmonies = _harmonies, StarPower = _starPower, SkipExisting = _skipExisting, KeepWorkFiles = _keepWorkFiles,
            Charter = _charter,
        };
        var started = DateTime.Now;
        var step = new Progress<BatchStep>(s =>
        {
            CurrentSong = $"{s.Index}/{s.Total} · {s.Song}";
            Stage = s.Stage;
            SongProgress = s.SongPct;
            TotalProgress = s.TotalPct;
            double done = s.Index - 1 + Math.Clamp(s.SongPct / 100.0, 0, 1);
            var elapsed = DateTime.Now - started;
            if (done > 0.08 && elapsed.TotalSeconds > 30)
                Eta = L.F($"Llevas {Span(elapsed)} · quedan unas {Span(TimeSpan.FromSeconds(elapsed.TotalSeconds * Math.Max(0, s.Total - done) / done))} a este ritmo");
        });

        List<BatchSongReport> reports = [];
        bool cancelled = false;
        try
        {
            reports = await new UrlSongRunner(_editor).RunAsync(queue, options, step, new Progress<string>(AppendLog), _cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            AppendLog(L.T("Cancelado: las canciones ya creadas se quedan en el destino."));
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
            AppLog.Error("url run", ex);
        }
        finally
        {
            IsBusy = false;
            SongProgress = 0;
            CurrentSong = "";
            Eta = "";
            _editor.LoadRecentSongs();
        }
        var waiting = queue.Where(s => s.NeedsLyrics).ToList();
        int ok = reports.Count(r => r.Ok), skipped = reports.Count(r => r.Skipped), failed = reports.Count(r => !r.Ok && !r.Skipped) - waiting.Count;
        if (waiting.Count > 0) Current = waiting[0];
        Summary = (cancelled ? L.T("Cancelado. ") : L.T("Terminado. ")) + (ok == 1 ? L.T("1 canción lista") : L.F($"{ok} canciones listas")) +
                  (skipped > 0 ? L.F($" · {skipped} ya estaban") : "") + (failed > 0 ? L.F($" · {failed} con error") : "") + "." +
                  (waiting.Count == 0 ? "" : waiting.Count == 1 ? L.F($" ⚠ Falta la letra de «{waiting[0].Title}»: mira debajo de la lista.")
                                                                : L.F($" ⚠ {waiting.Count} canciones esperan su letra: elígelas en la lista."));
        if (waiting.Count > 0) LyricsNeeded?.Invoke();
        Stage = Summary;
        if (!cancelled) TotalProgress = 100;
    }

    private static string Span(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s" : t.TotalHours < 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalHours:0.#} h";

    private void OpenDestination()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_destination) { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Write("url open: " + ex.Message); }
    }

    private void AppendLog(string line)
    {
        void Add()
        {
            var text = line.Contains('\r') ? line[(line.LastIndexOf('\r') + 1)..] : line;
            _log.AppendLine(text);
            if (_log.Length > 80_000) _log.Remove(0, _log.Length - 60_000);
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
        Raise();
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanEditSong));
        foreach (var c in new[] { ResolveCommand, InstallCommand, BrowseDestCommand, ClearCommand, SelectAllCommand, SelectNoneCommand, StartCommand, CancelCommand, OpenDestCommand, FindLyricsCommand })
            (c as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
