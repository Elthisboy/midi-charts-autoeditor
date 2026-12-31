using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Data;
using System.Windows.Input;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>One thing «Arreglar» can do: ticked or not, and in how many of the marked songs it applies.</summary>
public sealed class LibraryFixOption(IReadOnlyList<LibraryProblem> kinds, string label, string tip, bool on) : INotifyPropertyChanged
{
    private bool _on = on;
    private int _count;
    private long _saving;

    public IReadOnlyList<LibraryProblem> Kinds { get; } = kinds;
    public string Name { get; } = label;
    public string Tip { get; } = tip;
    public bool On { get => _on; set { _on = value; Raise(); } }
    public int Count => _count;
    public bool Any => _count > 0;
    public string Label => $"{Name}  ({_count}{(_saving > 100_000 ? ", −" + LibraryCheck.Mb(_saving) : "")})";

    public void Set(int count, long saving)
    {
        (_count, _saving) = (count, saving);
        Raise(nameof(Label));
        Raise(nameof(Any));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>«Analizar una carpeta de canciones»: the list, the filter and the fixes.</summary>
public sealed class LibraryViewModel : INotifyPropertyChanged
{
    private sealed record Filter(string Name, Func<LibrarySong, bool> Match);

    private static Func<LibrarySong, bool> Has(params LibraryProblem[] kinds) => s => kinds.Any(s.Has);

    private static readonly Filter[] Filters =
    [
        new(L.T("Todas"), _ => true),
        new(L.T("Con algún problema"), s => s.Issues.Any(i => i.Level != CheckLevel.Info)),
        new(L.T("No se pueden jugar"), Has(LibraryProblem.Unplayable)),
        new(L.T("Audio de mala calidad"), Has(LibraryProblem.BadAudio, LibraryProblem.FairAudio)),
        new(L.T("Faltan dificultades"), Has(LibraryProblem.Difficulties, LibraryProblem.NoExpert)),
        new(L.T("Carátula que falta o es mala"), Has(LibraryProblem.NoCover, LibraryProblem.PoorCover)),
        new(L.T("Se pueden aligerar"), s => s.SavingBytes > 0),
        new(L.T("Notas después del audio"), Has(LibraryProblem.LateNotes)),
        new(L.T("Sin Star Power"), Has(LibraryProblem.NoStarPower)),
        new(L.T("Datos que faltan (song.ini)"), Has(LibraryProblem.Metadata)),
        new(L.T("Repetidas"), Has(LibraryProblem.Duplicate)),
        new(L.T("Audio .opus"), Has(LibraryProblem.Opus)),
    ];

    private readonly Func<string?> _openSong;
    private readonly LibraryAudioCache _cache;
    private readonly StringBuilder _log = new();
    private CancellationTokenSource? _cts;
    private string _root = "", _stage = L.T("Elige la carpeta donde están tus canciones: se analizan todas y no se cambia nada hasta que pulses «Arreglar».");
    private double _progress;
    private bool _busy;
    private int _filter;
    private LibrarySong? _current;

    /// <param name="openSong">The folder of the song open in the editor: it is analysed, never changed.</param>
    public LibraryViewModel(Func<string?> openSong, LibraryAudioCache? cache = null)
    {
        _openSong = openSong;
        _cache = cache ?? new LibraryAudioCache();
        View = (ListCollectionView)CollectionViewSource.GetDefaultView(Songs);
        View.Filter = o => o is LibrarySong s && Filters[_filter].Match(s);
        BrowseCommand = new RelayCommand(() => FolderRequested?.Invoke(), () => !_busy);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => _busy);
        MarkCommand = new RelayCommand(() => Mark(true), () => !_busy && Songs.Count > 0);
        UnmarkCommand = new RelayCommand(() => Mark(false), () => !_busy && Songs.Count > 0);
        FixCommand = new RelayCommand(() => FixRequested?.Invoke(), () => CanFix);
        OpenCommand = new RelayCommand(() => OpenRequested?.Invoke(_current!.Folder), () => _current is not null);
        ExportCommand = new RelayCommand(() => ExportRequested?.Invoke(), () => Songs.Count > 0);
        RemovedCommand = new RelayCommand(() => ShowFolderRequested?.Invoke(new LibraryFix(_root).RemovedFolder),
            () => _root.Length > 0 && Directory.Exists(new LibraryFix(_root).RemovedFolder));
        foreach (var f in Fixes) f.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LibraryFixOption.On)) RaiseCommands(); };
    }

    public event Action? FolderRequested;
    public event Action? FixRequested;
    public event Action? ExportRequested;
    public event Action<string>? OpenRequested;
    public event Action<string>? ShowFolderRequested;

    public ICommand BrowseCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand MarkCommand { get; }
    public ICommand UnmarkCommand { get; }
    public ICommand FixCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand RemovedCommand { get; }

    public ObservableCollection<LibrarySong> Songs { get; } = [];
    public ListCollectionView View { get; }

    public IReadOnlyList<LibraryFixOption> Fixes { get; } =
    [
        new([LibraryProblem.Difficulties], L.T("Crear las dificultades que faltan desde Experto"),
            L.T("Solo las que están vacías: las que ya existen no se tocan. El chart anterior queda en el historial de versiones"), true),
        new([LibraryProblem.NoCover, LibraryProblem.PoorCover], L.T("Buscar una carátula mejor en Internet"),
            L.T("Busca en Deezer (se le envían el artista, el título y el álbum). Solo se cambia si artista y título coinciden y la imagen es más grande que la actual"), false),
        new([LibraryProblem.Metadata], L.T("Completar song.ini (título, artista, duración)"), L.T("Con el nombre de la carpeta y la duración del audio. Lo que ya está escrito no cambia"), true),
        new([LibraryProblem.NoStarPower], L.T("Poner Star Power donde no hay"), L.T("Frases repartidas como en los charts oficiales"), false),
        new([LibraryProblem.LosslessAudio], L.T("Comprimir el audio .wav y .flac"), L.T("A .ogg de unos 160 kbps. La sincronía se comprueba antes de cambiar nada"), true),
        new([LibraryProblem.HeavyCover], L.T("Aligerar las carátulas muy pesadas"), L.T("Como mucho 1024 píxeles, en .jpg"), true),
        new([LibraryProblem.HighBitrate], L.T("Recomprimir el audio de más de 224 kbps"), L.T("A unos 160 kbps: ocupa menos, pero pierde un poco de calidad"), false),
        new([LibraryProblem.Video], L.T("Apartar los videos de fondo"), L.T("La canción se juega igual, sin video"), false),
        new([LibraryProblem.Leftovers], L.T("Apartar los archivos que el juego no usa"), L.T("Paquetes de Rock Band de los que salió el chart, copias .bak y restos de otros programas"), false),
    ];

    // ── state ─────────────────────────────────────────────────────────

    public string Root { get => _root; private set { _root = value; Raise(); } }
    public string Stage { get => _stage; private set { _stage = value; Raise(); } }
    public double Progress { get => _progress; private set { _progress = value; Raise(); } }
    public string Log => _log.ToString();
    public bool IsBusy { get => _busy; private set { _busy = value; Raise(); Raise(nameof(IsIdle)); RaiseCommands(); } }
    public bool IsIdle => !_busy;
    public LibrarySong? Current { get => _current; set { _current = value; Raise(); RaiseCommands(); } }

    public IReadOnlyList<string> FilterNames => Filters.Select(f => $"{f.Name}  ({Songs.Count(f.Match)})").ToList();
    public int FilterIndex
    {
        get => _filter;
        set { if (value < 0 || value == _filter) return; _filter = value; Raise(); View.Refresh(); }
    }

    public int MarkedCount => Songs.Count(s => s.Selected);

    public string Summary
    {
        get
        {
            if (Songs.Count == 0) return "";
            long saving = Songs.Sum(s => s.SavingBytes);
            return L.X("{0} canciones · {1}{2} · {3} con algún problema · {4} marcadas", Songs.Count, LibraryCheck.Mb(Songs.Sum(s => s.Bytes)), saving > 100_000 ? L.F($" · se pueden ahorrar {LibraryCheck.Mb(saving)}") : "", Songs.Count(s => s.Issues.Any(i => i.Level != CheckLevel.Info)), MarkedCount);
        }
    }

    private bool CanFix => !_busy && Fixes.Any(f => f.On && f.Any);

    // ── analysing ─────────────────────────────────────────────────────

    public async Task AnalyzeAsync(string root)
    {
        if (_busy) return;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        Root = root;
        Songs.Clear();
        _filter = 0;
        Raise(nameof(FilterIndex));
        Progress = 0;
        try
        {
            Stage = L.T("Buscando canciones…");
            var folders = await Task.Run(() => LibraryCheck.FindSongs(root, ct), ct);
            if (folders.Count == 0)
            {
                Stage = L.T("En esa carpeta no hay canciones de YARG / Clone Hero (para karaokes de UltraStar usa «Convertir karaokes de UltraStar en lote»).");
                return;
            }
            // the files of every song first: the list is useful in seconds, the audio takes minutes
            for (int i = 0; i < folders.Count; i += 40)
            {
                var part = folders.Skip(i).Take(40).ToList();
                foreach (var s in await Task.Run(() => InParallel(part, TryRead, ct), ct)) if (s is not null) Songs.Add(s);
                Progress = 100.0 * Songs.Count / folders.Count;
                Stage = L.F($"Leyendo charts y carátulas: {Songs.Count} de {folders.Count}");
                RaiseCounts(filters: i % 400 == 0);
            }
            LibraryCheck.MarkDuplicates(Songs);
            RefreshAll();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var all = Songs.ToList();
            for (int i = 0; i < all.Count; i += 8)
            {
                var part = all.Skip(i).Take(8).ToList();
                await Task.Run(() => InParallel(part, s => { TryAudio(s, ct); return 0; }, ct), ct);
                foreach (var s in part) s.Refresh();
                int done = i + part.Count;
                Progress = 100.0 * done / all.Count;
                double left = clock.Elapsed.TotalSeconds / done * (all.Count - done);
                Stage = L.X("Escuchando el audio: {0} de {1}{2}", done, all.Count, clock.Elapsed.TotalSeconds > 5 && left > 5 ? L.F($" · quedan {Span(left)}") : "");
                RaiseCounts(filters: i % 80 == 0);
            }
            Stage = L.T("Análisis terminado. Marca canciones, elige qué arreglar y pulsa «Arreglar».");
        }
        catch (OperationCanceledException) { Stage = L.T("Análisis parado: las canciones con el audio «pendiente» no se han escuchado."); }
        catch (Exception ex)
        {
            AppLog.Error("library", ex);
            Stage = L.X("No se pudo analizar la carpeta: {0}", ex.Message);
        }
        finally
        {
            await Task.Run(_cache.Save);
            RefreshAll();
            IsBusy = false;
        }
    }

    private static LibrarySong? TryRead(string folder)
    {
        try { return LibraryCheck.ReadFiles(folder); }
        catch (Exception ex) { AppLog.Write($"library: {folder}: {ex.Message}"); return null; }
    }

    private void TryAudio(LibrarySong song, CancellationToken ct)
    {
        try { LibraryCheck.ReadAudio(song, _cache, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Write($"library audio: {song.Folder}: {ex.Message}"); }
    }

    private static TOut[] InParallel<TIn, TOut>(IReadOnlyList<TIn> items, Func<TIn, TOut> work, CancellationToken ct)
    {
        var results = new TOut[items.Count];
        Parallel.For(0, items.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, i => results[i] = work(items[i]));
        return results;
    }

    private static string Span(double seconds) => seconds < 90 ? $"{seconds:0} s" : $"{seconds / 60:0} min";

    // ── choosing ──────────────────────────────────────────────────────

    /// <summary>Marks (or unmarks) the songs the filter shows; the hidden ones are unmarked, so nothing unseen is changed.</summary>
    private void Mark(bool on)
    {
        var shown = View.Cast<LibrarySong>().ToHashSet();
        foreach (var s in Songs) s.Selected = on && shown.Contains(s);
        RaiseCounts();
    }

    /// <summary>A tick changed in the list.</summary>
    public void RaiseCounts(bool filters = false)
    {
        foreach (var f in Fixes)
        {
            var songs = Songs.Where(s => s.Selected && f.Kinds.Any(s.Has)).ToList();
            f.Set(songs.Count, songs.SelectMany(s => s.Issues).Where(i => f.Kinds.Contains(i.Kind)).Sum(i => i.SavingBytes));
        }
        Raise(nameof(Summary));
        Raise(nameof(MarkedCount));
        if (filters)
        {
            Raise(nameof(FilterNames));
            Raise(nameof(FilterIndex));
        }
        RaiseCommands();
    }

    private void RefreshAll()
    {
        foreach (var s in Songs) s.Refresh();
        View.Refresh();
        RaiseCounts(filters: true);
    }

    // ── fixing ────────────────────────────────────────────────────────

    /// <summary>What «Arreglar» is about to do, to confirm it.</summary>
    public string Plan => string.Join("\n", Fixes.Where(f => f.On && f.Any).Select(f => "• " + f.Label));

    public async Task FixAsync(LibraryFix? fix = null)
    {
        if (!CanFix) return;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        fix ??= new LibraryFix(_root);
        var kinds = Fixes.Where(f => f.On).SelectMany(f => f.Kinds).ToHashSet();
        var queue = Songs.Where(s => s.Selected && kinds.Any(s.Has)).ToList();
        long before = queue.Sum(s => s.Bytes);
        int done = 0, warned = 0;
        try
        {
            foreach (var song in queue)
            {
                Stage = L.F($"Arreglando {done + 1} de {queue.Count}: {song.Display}");
                if (_openSong() is { } open && string.Equals(Path.GetFullPath(open).TrimEnd('\\'), Path.GetFullPath(song.Folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    song.Status = L.T("abierta en el editor: no se toca");
                    warned++;
                }
                else
                {
                    song.Status = "…";
                    List<string> said = [];
                    try { said = await Task.Run(() => fix.ApplyAsync(song, kinds, _cts.Token), _cts.Token); }
                    finally
                    {
                        // what is on the disk now, also when it was stopped halfway
                        await Task.Run(() => { LibraryCheck.ReadFiles(song); TryAudio(song, CancellationToken.None); });
                        song.Status = said.Count > 0 ? string.Join(" · ", said) : L.T("parada");
                        song.Refresh();
                    }
                    if (said.Any(t => t.StartsWith('⚠'))) warned++;
                }
                AppendLog($"{song.Display}: {song.Status}");
                Progress = 100.0 * ++done / queue.Count;
                RaiseCounts();
            }
            Stage = Result(L.T("Listo"));
        }
        catch (OperationCanceledException) { Stage = Result(L.T("Parado")); }
        catch (Exception ex)
        {
            AppLog.Error("library fix", ex);
            Stage = L.X("Se paró por un error: {0}", ex.Message);
        }
        finally
        {
            LibraryCheck.MarkDuplicates(Songs);
            await Task.Run(_cache.Save);
            RefreshAll();
            IsBusy = false;
        }

        string Result(string how)
        {
            long saved = before - queue.Sum(s => s.Bytes);
            return L.X("{0}: {1} de {2} canciones{3}{4}{5}", how, done, queue.Count, saved > 100_000 ? L.F($", {LibraryCheck.Mb(saved)} menos en la biblioteca") : "", warned > 0 ? L.F($" · {warned} con avisos (mira la columna «Resultado»)") : "", Directory.Exists(fix.RemovedFolder) ? L.F($". Lo que salió está en «{fix.RemovedFolder}»: bórralo tú cuando compruebes que todo va bien.") : ".");
        }
    }

    private void AppendLog(string line)
    {
        _log.AppendLine(line);
        Raise(nameof(Log));
    }

    /// <summary>The list as a table for a spreadsheet (semicolons, as Excel in Spanish expects).</summary>
    public string ToCsv()
    {
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder("Artista;Título;Partes;Audio;Carátula;Tamaño (MB);Ahorro (MB);Hallazgos;Carpeta\r\n");
        foreach (var s in View.Cast<LibrarySong>())
            sb.AppendJoin(';', Q(s.Artist), Q(s.Title), Q(s.Parts), Q(s.AudioLabel), Q(s.CoverLabel), (s.Bytes / 1e6).ToString("0.0", new System.Globalization.CultureInfo("es-ES")),
                          (s.SavingBytes / 1e6).ToString("0.0", new System.Globalization.CultureInfo("es-ES")), Q(string.Join(" · ", s.Issues.Select(i => i.Text))), Q(s.Folder)).Append("\r\n");
        return sb.ToString();
    }

    private void RaiseCommands()
    {
        foreach (var c in new[] { BrowseCommand, CancelCommand, MarkCommand, UnmarkCommand, FixCommand, OpenCommand, ExportCommand, RemovedCommand })
            (c as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
