using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// "Recortar la canción": cut a long intro and/or the ending. The cut lands on a bar line so the
/// grid of the chart stays clean, and the audio of every stem is cut at exactly the same
/// millisecond as the chart is moved.
/// </summary>
public sealed class TrimSongViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private readonly TempoGrid _grid;
    private double _startMs;
    private double _endMs;                 // 0 = the ending stays
    private bool _snapToBar = true;
    private bool _fadeOut = true;
    private int _quality = 1;
    private bool _isBusy;
    private string _status = L.T("Indica cuánto quitar del principio y/o dónde debe acabar.");
    private string _log = "";

    public TrimSongViewModel(MainViewModel main)
    {
        _main = main;
        _grid = main.BuildTempoGrid();
        StartFromCursorCommand = new RelayCommand(() => StartMs = _main.CurrentTimeMs, () => !_isBusy);
        StartBeforeFirstNoteCommand = new RelayCommand(() => StartMs = Math.Max(0, _main.FirstNoteMs - 2000), () => !_isBusy && _main.FirstNoteMs > 2500);
        StartNoneCommand = new RelayCommand(() => StartMs = 0, () => !_isBusy);
        EndFromCursorCommand = new RelayCommand(() => EndMs = _main.CurrentTimeMs, () => !_isBusy);
        EndAfterLastNoteCommand = new RelayCommand(() => EndMs = Math.Min(Duration, _main.LastNoteMs + 2000), () => !_isBusy && _main.LastNoteMs > 0);
        EndNoneCommand = new RelayCommand(() => EndMs = 0, () => !_isBusy);
        ApplyCommand = new RelayCommand(() => _ = ApplyAsync(), () => CanApply);
    }

    public event Action? Finished;

    public ICommand StartFromCursorCommand { get; }
    public ICommand StartBeforeFirstNoteCommand { get; }
    public ICommand StartNoneCommand { get; }
    public ICommand EndFromCursorCommand { get; }
    public ICommand EndAfterLastNoteCommand { get; }
    public ICommand EndNoneCommand { get; }
    public ICommand ApplyCommand { get; }

    private double Duration => _main.AudioDurationMs;

    public string SongInfo =>
        L.F($"Duración {MidiLyricService.FormatMs(Duration)}  ·  primera nota en {MidiLyricService.FormatMs(_main.FirstNoteMs)}  ·  última en {MidiLyricService.FormatMs(_main.LastNoteMs)}");

    public string FilesInfo
    {
        get
        {
            var files = SongAudioEditor.SongAudio(_main.SongFolder ?? "");
            var names = string.Join(", ", files.Select(System.IO.Path.GetFileName));
            return files.Count == 0 ? "" : L.F($"Se recortan {files.Count} archivo(s) de audio: {names}. Los originales se guardan en {SongAudioEditor.BackupFolder}.");
        }
    }

    // ── the two cuts ──────────────────────────────────────────────────

    /// <summary>Time cut from the beginning, in ms.</summary>
    public double StartMs
    {
        get => _startMs;
        set
        {
            value = Math.Clamp(Math.Round(value), 0, Math.Max(0, Duration - 2000));
            if (Math.Abs(value - _startMs) < 0.001) return;
            _startMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StartSeconds));
            Changed();
        }
    }

    /// <summary>Where the song ends, in ms (0 = the ending stays as it is).</summary>
    public double EndMs
    {
        get => _endMs;
        set
        {
            value = value <= 0 ? 0 : Math.Clamp(Math.Round(value), _startMs + 2000, Duration);
            if (Math.Abs(value - _endMs) < 0.001) return;
            _endMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EndSeconds));
            Changed();
        }
    }

    /// <summary>Same cut in seconds, for typing it in.</summary>
    public double StartSeconds
    {
        get => Math.Round(_startMs / 1000.0, 2);
        set => StartMs = value * 1000.0;
    }

    public double EndSeconds
    {
        get => Math.Round(_endMs / 1000.0, 2);
        set => EndMs = value * 1000.0;
    }

    public bool SnapToBar
    {
        get => _snapToBar;
        set { _snapToBar = value; OnPropertyChanged(); Changed(); }
    }

    public bool FadeOut
    {
        get => _fadeOut;
        set { _fadeOut = value; OnPropertyChanged(); }
    }

    public int Quality
    {
        get => _quality;
        set { _quality = Math.Clamp(value, 0, 2); OnPropertyChanged(); }
    }

    public string[] QualityNames { get; } = ["Normal (~130 kbps)", L.T("Alta (~160 kbps)"), L.T("Sin pérdida (.wav, ocupa mucho)")];

    /// <summary>The .ogg quality asked for; index 2 writes .wav and this is not used.</summary>
    private float QualityValue => _quality == 0 ? 0.4f : AudioEdit.MaxQuality;

    /// <summary>Keep the audio uncompressed (.wav): bigger files, nothing lost.</summary>
    private bool Lossless => _quality == 2;


    /// <summary>The cut the chart will really use (the bar line, when snapping is on).</summary>
    private double SnappedStart => Snapped(_startMs);
    private double? SnappedEnd => _endMs <= 0 ? null : Snapped(_endMs);

    private double Snapped(double ms)
    {
        if (!_snapToBar || ms <= 0.5) return ms;
        var bar = _grid.BarAt(ms);
        return ms - bar.StartMs <= bar.NextMs - ms ? bar.StartMs : bar.NextMs;
    }

    public string StartLabel => _startMs <= 0.5
        ? L.T("No se corta el principio")
        : L.F($"Corta en {MidiLyricService.FormatMs(SnappedStart)} (compás {_grid.Label(SnappedStart)})");

    public string EndLabel => _endMs <= 0.5
        ? L.T("No se corta el final")
        : L.F($"Acaba en {MidiLyricService.FormatMs(SnappedEnd!.Value)} (compás {_grid.Label(SnappedEnd.Value)})");

    public string Summary
    {
        get
        {
            double newLength = (SnappedEnd ?? Duration) - SnappedStart;
            if (newLength <= 0) return L.T("El recorte no deja nada de canción.");
            var parts = new List<string> { L.F($"La canción pasa de {MidiLyricService.FormatMs(Duration)} a {MidiLyricService.FormatMs(newLength)}") };
            var (before, after) = _main.NotesOutside(SnappedStart, SnappedEnd);
            if (before + after > 0) parts.Add(L.F($"se pierden {before + after} notas ({before} antes del corte, {after} después)"));
            return string.Join("  ·  ", parts);
        }
    }

    public string Warning
    {
        get
        {
            var lines = new List<string>();
            if (_startMs > 0.5 && _main.FirstNoteMs > 0 && SnappedStart > _main.FirstNoteMs)
                lines.Add(L.T("El corte del principio se lleva notas por delante: revisa si es lo que quieres."));
            if (_endMs > 0.5 && SnappedEnd < _main.LastNoteMs)
                lines.Add(L.T("El final se corta antes de la última nota del chart."));
            var folder = _main.SongFolder;
            if (folder is not null && System.IO.Directory.GetFiles(folder).Any(f => new[] { ".webm", ".mp4", ".avi", ".mpeg", ".mpg", ".ogv" }.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant())))
                lines.Add(L.T("El vídeo de fondo no se recorta: quedará desfasado."));
            foreach (var opus in SongAudioEditor.Unreadable(folder ?? ""))
                lines.Add(L.F($"{System.IO.Path.GetFileName(opus)} no se puede recortar (.opus): conviértelo a .ogg primero."));
            return string.Join(Environment.NewLine, lines);
        }
    }

    // ── apply ─────────────────────────────────────────────────────────

    public bool IsBusy { get => _isBusy; private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIdle)); Raise(); } }
    public bool IsIdle => !_isBusy;
    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }
    public string Log { get => _log; private set { _log = value; OnPropertyChanged(); } }

    public bool CanApply => !_isBusy && (_startMs > 0.5 || _endMs > 0.5) && _main.SongFolder is not null;

    private async Task ApplyAsync()
    {
        if (_main.SongFolder is not { } folder || _main.LoadedFilePath is not { } midi) return;
        if (!_main.SaveBeforeFileWork()) return;

        IsBusy = true;
        Status = L.T("Recortando la canción…");
        try
        {
            _main.ReleaseAudioFiles();
            var report = await SongAudioEditor.TrimAsync(new TrimSongOptions
            {
                Folder = folder,
                MidiPath = midi,
                StartMs = _startMs,
                EndMs = _endMs <= 0 ? null : _endMs,
                SnapToBar = _snapToBar,
                FadeOutMs = _fadeOut ? 1200 : 15,
                Quality = QualityValue,
                Lossless = Lossless,
            }, new Progress<string>(Append));

            _main.ReloadSongFromDisk();
            foreach (var line in report.Lines) Append(line);
            _main.Notify(L.X("Canción recortada  ·  {0}", report.Summary), ToastKind.Success);
            Finished?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error("trim song", ex);
            Status = L.X("No se pudo recortar: {0}", ex.Message);
            Append(Status);
            _main.ReloadSongFromDisk();
        }
        finally { IsBusy = false; }
    }

    private void Append(string line) => Log = Log.Length == 0 ? line : Log + Environment.NewLine + line;

    private void Changed()
    {
        OnPropertyChanged(nameof(StartLabel));
        OnPropertyChanged(nameof(EndLabel));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Warning));
        Raise();
    }

    private void Raise()
    {
        foreach (var command in new[] { StartFromCursorCommand, StartBeforeFirstNoteCommand, StartNoneCommand, EndFromCursorCommand, EndAfterLastNoteCommand, EndNoneCommand, ApplyCommand })
            (command as RelayCommand)?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanApply));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
