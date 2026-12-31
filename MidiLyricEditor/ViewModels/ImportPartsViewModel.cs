using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Melanchall.DryWetMidi.Core;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>One instrument of the other chart in the list: take it or not, and what it would replace.</summary>
public sealed class ImportPartRow : INotifyPropertyChanged
{
    private bool _take = true, _expert = true, _hard = true, _medium = true, _easy = true;
    public required PartSummary Part { get; init; }
    public required int Replaces { get; init; }
    public string Name => InstrumentMeta.DisplayName(Part.Instrument);
    public string Counts => $"Expert {Part.Expert} · Hard {Part.Hard} · Medium {Part.Medium} · Easy {Part.Easy}" +
                            (Part.Phrases > 0 ? L.F($" · {Part.Phrases} Star Power / solos / fills") : "");
    public string ReplacesLabel => Replaces > 0 ? L.F($"sustituye las {Replaces} notas que tiene ahora") : L.T("esta canción no tiene esta parte");
    public bool Take { get => _take; set { _take = value; OnPropertyChanged(); OnPropertyChanged(nameof(Scope)); Changed?.Invoke(); } }
    public bool Expert { get => _expert; set { _expert = value; OnDiff(); } }
    public bool Hard { get => _hard; set { _hard = value; OnDiff(); } }
    public bool Medium { get => _medium; set { _medium = value; OnDiff(); } }
    public bool Easy { get => _easy; set { _easy = value; OnDiff(); } }

    /// <summary>The difficulties ticked (what replaces what).</summary>
    public List<Difficulty> Difficulties =>
        [.. (_expert ? [Difficulty.Expert] : Array.Empty<Difficulty>()), .. (_hard ? [Difficulty.Hard] : Array.Empty<Difficulty>()),
         .. (_medium ? [Difficulty.Medium] : Array.Empty<Difficulty>()), .. (_easy ? [Difficulty.Easy] : Array.Empty<Difficulty>())];

    /// <summary>Taken with at least one difficulty.</summary>
    public bool Imports => _take && Difficulties.Count > 0;

    public string Scope => !_take ? "" : Difficulties.Count switch
    {
        4 => L.T("Las cuatro: se copia la pista entera, también su Star Power, solos y fills."),
        0 => L.T("Marca al menos una dificultad."),
        _ => L.F($"Solo {string.Join(", ", Difficulties)}: se sustituyen esas notas; las demás dificultades, el Star Power, los solos y los fills se quedan los de esta canción."),
    };

    private void OnDiff([CallerMemberName] string? n = null)
    {
        OnPropertyChanged(n);
        OnPropertyChanged(nameof(Scope));
        Changed?.Invoke();
    }
    public event Action? Changed;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>
/// «Importar instrumentos de otro chart»: pick another song's chart, tick the parts to bring
/// (guitar, bass, drums, keys) and they replace this song's, moved to this song's time. When the other
/// song has its own audio, the two recordings are compared to find the offset (and a speed difference)
/// so the notes land where they sound here.
/// </summary>
public sealed class ImportPartsViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private MidiFile? _source;
    private string? _sourcePath;
    private List<string> _sourceAudio = [];
    private double _offsetMs, _drift;
    private bool _fixSpeed, _snap = true, _copyIni = true, _busy, _detected;
    private string _status = "", _alignInfo = "";
    private AudioAlignResult? _align;

    public ImportPartsViewModel(MainViewModel main)
    {
        _main = main;
        BrowseCommand = new RelayCommand(() => BrowseRequested?.Invoke(), () => !_busy);
        DetectCommand = new RelayCommand(() => _ = DetectAsync(), () => !_busy && CanDetect);
        NudgeCommand = new RelayCommand<string>(s => { if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) OffsetMs += d; });
        ZeroCommand = new RelayCommand(() => OffsetMs = 0);
        ImportCommand = new RelayCommand(Import, () => !_busy && Rows.Any(r => r.Imports));
    }

    public ObservableCollection<ImportPartRow> Rows { get; } = [];
    public ICommand BrowseCommand { get; }
    public ICommand DetectCommand { get; }
    public ICommand NudgeCommand { get; }
    public ICommand ZeroCommand { get; }
    public ICommand ImportCommand { get; }
    public event Action? BrowseRequested;
    public event Action? Finished;

    public bool HasSource => _source is not null;
    public string SourceName { get; private set; } = L.T("Ningún chart elegido.");
    public string SourceInfo { get; private set; } = "";
    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }
    public string AlignInfo { get => _alignInfo; private set { _alignInfo = value; OnPropertyChanged(); } }
    public bool IsBusy { get => _busy; private set { _busy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIdle)); Raise(); } }
    public bool IsIdle => !_busy;
    public bool CanDetect => _sourceAudio.Count > 0 && _main.LoadedAudioPaths.Length > 0;

    public double OffsetMs { get => _offsetMs; set { _offsetMs = Math.Round(value, 1); OnPropertyChanged(); OnPropertyChanged(nameof(OffsetLabel)); } }
    public string OffsetLabel => $"{_offsetMs:+0;-0;0} ms";
    public bool HasDrift => _align?.HasDrift == true;
    public string DriftInfo => !HasDrift ? "" :
        L.F($"La grabación del otro chart va un {Math.Abs(_drift):0.###} % más {(_drift > 0 ? L.T("lenta") : L.T("rápida"))}: sin corregirlo las notas se van desplazando hacia el final.");
    public bool FixSpeed { get => _fixSpeed && HasDrift; set { _fixSpeed = value; OnPropertyChanged(); } }
    public bool Snap { get => _snap; set { _snap = value; OnPropertyChanged(); } }
    public bool CopyIni { get => _copyIni; set { _copyIni = value; OnPropertyChanged(); } }
    public string Warning { get; private set; } = "";

    /// <summary>Loads the other chart (a song folder, a notes.mid or a notes.chart) and lists its parts.</summary>
    public void SetSource(string pathOrFolder)
    {
        Rows.Clear();
        _source = null;
        _align = null;
        _detected = false;
        OffsetMs = 0;
        Warning = "";
        try
        {
            var chart = PartImporter.ChartIn(pathOrFolder) ?? throw new FileNotFoundException(L.T("No hay notes.mid ni notes.chart en esa carpeta."));
            if (_main.LoadedFilePath is { } mine && string.Equals(Path.GetFullPath(chart), Path.GetFullPath(mine), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(L.T("Es el chart que tienes abierto."));
            _source = PartImporter.LoadSource(chart);
            _sourcePath = chart;
            var folder = Path.GetDirectoryName(chart)!;
            _sourceAudio = SongProject.AudioFiles(folder);
            var ini = SongIni.TryLoad(folder);
            SourceName = ini?.Get("name") is { Length: > 0 } n ? $"{ini.Get("artist")} — {n}" : Path.GetFileName(folder);
            SourceInfo = $"{Path.GetFileName(chart)} · " + (_sourceAudio.Count > 0
                ? L.F($"{_sourceAudio.Count} archivo(s) de audio: se compara con el de esta canción para sincronizar")
                : L.T("sin audio en su carpeta: se coloca por tiempo (mismo audio) con el desfase que pongas"));
            foreach (var p in PartImporter.Summarize(_source))
            {
                var mineTrack = _main.InstrumentTracks.FirstOrDefault(t => t.Instrument == p.Instrument);
                var row = new ImportPartRow { Part = p, Replaces = mineTrack?.NotesByDifficulty.Values.Sum(c => c.Count) ?? 0 };
                row.Changed += Raise;
                Rows.Add(row);
            }
            Warning = DelayWarning(folder, chart);
            Status = Rows.Count == 0 ? L.T("Ese chart no tiene guitarra, bajo, batería ni teclado.") : "";
            AlignInfo = CanDetect ? L.T("Comparando las dos grabaciones…") : _sourceAudio.Count == 0
                ? L.T("Sin audio del otro chart: las notas se colocan en el mismo tiempo que tenían.")
                : L.T("Esta canción no tiene audio cargado: no se puede comparar.");
        }
        catch (Exception ex)
        {
            _source = null;
            SourceName = L.X("No se pudo leer: {0}", ex.Message);
            SourceInfo = "";
            AppLog.Error("import parts: source", ex);
        }
        RaiseAll();
        if (CanDetect) _ = DetectAsync();
    }

    /// <summary>The song.ini delay / .chart Offset of each song, when they differ (the game applies them).</summary>
    private string DelayWarning(string folder, string chart)
    {
        int theirs = SongIni.TryLoad(folder)?.GetInt("delay", 0) ?? 0;
        int mine = _main.LoadedFilePath is { } p ? SongIni.TryLoad(Path.GetDirectoryName(p))?.GetInt("delay", 0) ?? 0 : 0;
        double chartOffset = ChartFile.IsChartFile(chart) ? ChartFile.Load(chart).OffsetSeconds * 1000 : 0;
        var parts = new List<string>();
        if (theirs != mine) parts.Add(L.F($"el «delay» del song.ini es {theirs} ms en el otro y {mine} ms en esta"));
        if (Math.Abs(chartOffset) > 0.5) parts.Add(L.F($"el .chart trae un Offset de {chartOffset:0} ms"));
        return parts.Count == 0 ? "" :
            L.X("Ojo: {0}. El juego los aplica al tocar: si al probar las notas van adelantadas o atrasadas, corrige con los botones de milisegundos.", string.Join(L.T(" y "), parts));
    }

    private async Task DetectAsync()
    {
        IsBusy = true;
        AlignInfo = L.T("Comparando las dos grabaciones…");
        try
        {
            var reference = _main.LoadedAudioPaths.ToList();
            var theirs = _sourceAudio.ToList();
            var result = await Task.Run(() => AudioAlign.Estimate(AudioAlign.Envelope(reference), AudioAlign.Envelope(theirs)));
            _align = result;
            _drift = result.DriftPercent;
            _fixSpeed = result.HasDrift;
            _detected = true;
            OffsetMs = result.OffsetMs;
            AlignInfo = L.X("{0} (comparación {1}){2}", Math.Abs(result.OffsetMs) < 10 && !result.HasDrift
                    ? L.T("Es la misma grabación: las notas van al mismo tiempo.")
                    : L.F($"El audio del otro chart empieza {Math.Abs(result.OffsetMs) / 1000.0:0.###} s {(result.OffsetMs > 0 ? L.T("más tarde") : L.T("más pronto"))}: las notas se mueven eso."), result.ConfidenceLabel, result.Confidence < 0.2 ? L.T(" — puede que sean versiones distintas de la canción: revisa el desfase.") : "");
        }
        catch (Exception ex)
        {
            AppLog.Error("import parts: align", ex);
            AlignInfo = L.X("No se pudieron comparar: {0}", ex.Message);
        }
        finally
        {
            IsBusy = false;
            RaiseAll();
        }
    }

    private void Import()
    {
        if (_source is null) return;
        var chosen = Rows.Where(r => r.Imports).ToList();
        var parts = chosen.Select(r => r.Part.Instrument).ToList();
        var map = new PartTimeMap(_offsetMs, FixSpeed && _align is not null ? _align.SpeedFix : 1.0);
        try
        {
            var report = _main.ImportParts(_source,
                chosen.ToDictionary(r => r.Part.Instrument, r => (IReadOnlyCollection<Difficulty>)r.Difficulties), map, _snap);
            var copied = new List<string>();
            if (_copyIni && _sourcePath is not null && _main.LoadedFilePath is { } mine
                && SongIni.TryLoad(Path.GetDirectoryName(_sourcePath)) is { } from)
            {
                var folder = Path.GetDirectoryName(mine)!;
                var to = SongIni.TryLoad(folder);
                if (to is not null)
                {
                    copied = PartImporter.CopyIniKeys(from, to, parts);
                    if (copied.Count > 0) to.Save(Path.Combine(folder, "song.ini"));
                }
            }
            _main.Notify(L.X("Importado de «{0}»: {1}{2}{3}{4}. Guarda para dejarlo en el chart.", SourceName, string.Join(", ", chosen.Select(r => r.Difficulties.Count == 4 ? r.Name : $"{r.Name} ({string.Join("/", r.Difficulties)})")), report.TickExact ? L.T(" (mismo mapa de tempo: copia exacta)") : map.IsIdentity ? "" : $" movido {map.OffsetMs:+0;-0} ms", report.Dropped > 0 ? L.F($"; {report.Dropped} notas quedaban antes del inicio y se quitaron") : "", copied.Count > 0 ? $"; song.ini: {string.Join(", ", copied)}" : ""),
                         ToastKind.Success);
            Finished?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error("import parts", ex);
            Status = L.X("No se pudo importar: {0}", ex.Message);
        }
    }

    private void Raise()
    {
        (BrowseCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (DetectCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ImportCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void RaiseAll()
    {
        foreach (var n in new[] { nameof(HasSource), nameof(SourceName), nameof(SourceInfo), nameof(CanDetect), nameof(HasDrift),
                                  nameof(DriftInfo), nameof(FixSpeed), nameof(Warning), nameof(OffsetLabel) })
            OnPropertyChanged(n);
        Raise();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
