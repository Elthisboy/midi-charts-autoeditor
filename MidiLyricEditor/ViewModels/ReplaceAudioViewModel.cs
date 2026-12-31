using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// "Sustituir el audio": put a better copy of the song in the folder and line it up with the chart.
/// The offset is measured from the loudness of both recordings, and then either the audio is cut /
/// padded to sit where the old one did, or the chart is moved and the new file is left untouched.
/// </summary>
public sealed class ReplaceAudioViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private string? _newAudio;
    private double _newAudioMs;
    private string _newFormat = "";
    private double _offsetMs;
    private bool _moveChart;
    private bool _fixSpeed;
    private int _quality = 1;
    private AudioAlignResult? _align;
    private double _measuredOffsetMs;
    private bool _acceptRisk;
    private AudioQualityReport? _oldQuality, _newQuality;
    private bool _isBusy;
    private bool _isDetecting;
    private string _status = L.T("Elige el audio nuevo: puede ser .ogg, .mp3, .wav, .flac o .m4a.");
    private string _log = "";

    public ReplaceAudioViewModel(MainViewModel main)
    {
        _main = main;
        BrowseCommand = new RelayCommand(() => BrowseRequested?.Invoke(), () => !_isBusy);
        DetectCommand = new RelayCommand(() => _ = DetectAsync(), () => _newAudio is not null && !_isBusy && !_isDetecting);
        ZeroCommand = new RelayCommand(() => OffsetMs = 0, () => !_isBusy);
        NudgeCommand = new RelayCommand<string>(s => { if (double.TryParse(s, out var d)) OffsetMs += d; });
        ApplyCommand = new RelayCommand(() => _ = ApplyAsync(), () => CanApply);
    }

    public event Action? BrowseRequested;
    public event Action? Finished;

    public ICommand BrowseCommand { get; }
    public ICommand DetectCommand { get; }
    public ICommand ZeroCommand { get; }
    public ICommand NudgeCommand { get; }
    public ICommand ApplyCommand { get; }

    /// <summary>Extensions offered in the file dialog.</summary>
    public static string Filter =>
        L.T("Audio (*.ogg;*.mp3;*.wav;*.flac;*.m4a;*.wma)|*.ogg;*.mp3;*.wav;*.flac;*.m4a;*.wma|Todos los archivos (*.*)|*.*");

    // ── what the song has now ─────────────────────────────────────────

    public string CurrentInfo
    {
        get
        {
            var files = _main.LoadedAudioPaths;
            if (files.Length == 0) return L.T("La canción no tiene audio cargado.");
            var names = string.Join(" + ", files.Select(Path.GetFileName));
            return $"{names}  ·  {MidiLyricService.FormatMs(_main.AudioDurationMs)}";
        }
    }

    public string CurrentExtra => _main.LoadedAudioPaths.Length > 1
        ? L.F($"Son {_main.LoadedAudioPaths.Length} pistas separadas: el audio nuevo (una mezcla) las sustituye a todas. Las antiguas se guardan en {SongAudioEditor.BackupFolder}.")
        : L.F($"El archivo actual se guarda en {SongAudioEditor.BackupFolder} por si quieres volver atrás.");

    // ── the new file ──────────────────────────────────────────────────

    public bool HasNew => _newAudio is not null;
    public string NewName => _newAudio is null ? L.T("(ningún archivo)") : Path.GetFileName(_newAudio);
    public string NewInfo => _newAudio is null ? "" : $"{MidiLyricService.FormatMs(_newAudioMs)}  ·  {_newFormat}";

    /// <summary>Loads the chosen file and measures how it sits against the current audio.</summary>
    public void SetNewAudio(string path)
    {
        if (!AudioEdit.CanRead(path))
        {
            Status = L.F($"No se puede leer {Path.GetExtension(path)}. Usa .ogg, .mp3, .wav, .flac o .m4a.");
            return;
        }
        _newAudio = path;
        _newAudioMs = 0;
        _newFormat = "";
        try
        {
            using var reader = AudioEdit.OpenReader(path);
            _newAudioMs = reader.TotalTime.TotalMilliseconds;
            var format = reader.WaveFormat;
            _newFormat = $"{format.SampleRate / 1000.0:0.#} kHz · {(format.Channels == 1 ? L.T("mono") : L.T("estéreo"))} · {new FileInfo(path).Length / 1048576.0:0.0} MB";
        }
        catch (Exception ex)
        {
            Status = L.X("No se pudo leer el audio: {0}", ex.Message);
            _newAudio = null;
        }
        // a file the game already plays is copied as it is (no loss): moving the chart is then better
        _moveChart = _newAudio is not null && Playable(_newAudio);
        _align = null;
        _newQuality = null;
        _acceptRisk = false;
        _offsetMs = 0;
        _fixSpeed = false;
        RaiseAll();
        if (_newAudio is not null) _ = DetectAsync();
    }

    private static bool Playable(string path) =>
        new[] { ".ogg", ".mp3", ".wav" }.Contains(Path.GetExtension(path).ToLowerInvariant());

    // ── alignment ─────────────────────────────────────────────────────

    /// <summary>How much later the music starts in the new file than in the current one.</summary>
    public double OffsetMs
    {
        get => _offsetMs;
        set
        {
            value = Math.Round(Math.Clamp(value, -120_000, 120_000));
            if (Math.Abs(value - _offsetMs) < 0.001) return;
            _offsetMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OffsetLabel));
            OnPropertyChanged(nameof(ModeInfo));
            OnPropertyChanged(nameof(Warning));
            OnPropertyChanged(nameof(NeedsConfirm));
            Raise();
        }
    }

    public string OffsetLabel => $"{_offsetMs:+0;-0;0} ms";

    public string AlignInfo => _align is null
        ? L.T("Pulsa «Detectar» para comparar las dos grabaciones.")
        : _align.Kind == RecordingKind.Different ? SongAudioEditor.Mismatch(_align.Kind)
        : _align.Kind == RecordingKind.Edited ? SongAudioEditor.Mismatch(_align.Kind) + " " + SectionsText
        : Math.Abs(_align.OffsetMs) < 10
            ? L.F($"Las dos empiezan igual ({_align.ConfidenceLabel}). No hace falta mover nada.")
            : L.F($"El audio nuevo empieza {Math.Abs(_align.OffsetMs) / 1000.0:0.###} s {(_align.OffsetMs > 0 ? L.T("más tarde") : L.T("más pronto"))} ({_align.ConfidenceLabel}).");

    /// <summary>Which stretches line up and where, for a recording with something cut or added.</summary>
    private string SectionsText => string.Join("; ", (_align?.Sections ?? []).Select(s =>
        $"de {MidiLyricService.FormatMs(Math.Max(0, s.FromMs))} a {MidiLyricService.FormatMs(s.ToMs)}, {s.LagMs / 1000.0:+0.##;-0.##;0} s")) + ".";

    // ── quality ───────────────────────────────────────────────────────

    /// <summary>The new file against the current one: better, the same or worse, and in what.</summary>
    public string QualityInfo
    {
        get
        {
            if (_newQuality is not { } q) return _newAudio is null ? "" : L.T("Revisando la calidad…");
            var facts = new List<string>();
            if (q.Kbps > 0) facts.Add($"{q.Kbps} kbps");
            facts.Add(q.CutoffHz is { } c ? L.F($"agudos hasta {c / 1000:0.#} kHz") : L.T("agudos completos"));
            facts.AddRange(q.Problems);
            facts.AddRange(q.Notes);
            string verdict = _oldQuality is not { } old ? ""
                : old.WorseIn(q) is { Count: > 0 } worse ? L.X("⚠ Peor que el actual: {0}. ", string.Join(", ", worse))
                : q.WorseIn(old).Count > 0 ? L.T("✓ Mejor que el actual. ") : L.T("Calidad parecida a la del actual. ");
            return verdict + "(" + string.Join(" · ", facts) + ")";
        }
    }

    public bool IsWorse => _newQuality is { } q && (q.IsBad || _oldQuality?.WorseIn(q).Count > 0);

    /// <summary>The recordings do not match, or the shift was changed by hand: only on the user's word.</summary>
    public bool NeedsConfirm => _align is { } a && (a.Kind is RecordingKind.Different or RecordingKind.Edited
        || a.Kind == RecordingKind.Same && (Math.Abs(_offsetMs - _measuredOffsetMs) > SyncCheck.MaxErrorMs
                                            || HasDrift && !_fixSpeed && Math.Abs(a.DriftPercent) / 100 * a.ReferenceMs > SyncCheck.MaxErrorMs));

    /// <summary>«Sustituir de todas formas».</summary>
    public bool AcceptRisk
    {
        get => _acceptRisk;
        set { _acceptRisk = value; OnPropertyChanged(); Raise(); }
    }

    public bool HasDrift => _align?.HasDrift == true;

    public string DriftInfo => _align is not { HasDrift: true }
        ? ""
        : L.F($"La grabación nueva va un {Math.Abs(_align.DriftPercent):0.###} % más {(_align.DriftPercent > 0 ? L.T("lenta") : L.T("rápida"))}: sin corregirlo se desincroniza hacia el final.");

    /// <summary>Stretch the new audio so it runs at the speed of the old master.</summary>
    public bool FixSpeed
    {
        get => _fixSpeed && HasDrift;
        set
        {
            _fixSpeed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ModeInfo));
            OnPropertyChanged(nameof(NeedsConfirm));
            Raise();
        }
    }

    public bool IsDetecting { get => _isDetecting; private set { _isDetecting = value; OnPropertyChanged(); Raise(); } }

    private async Task DetectAsync()
    {
        if (_newAudio is null) return;
        IsDetecting = true;
        Status = L.T("Comparando las dos grabaciones…");
        try
        {
            var reference = _main.LoadedAudioPaths.ToList();
            var candidate = _newAudio;
            var (result, was, now) = await Task.Run(() =>
            {
                // of several stems, the biggest file speaks for the quality of the set
                var main = reference.Where(File.Exists).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
                return (AudioAlign.Estimate(reference, candidate),
                        _oldQuality ?? (main is null ? null : AudioQuality.Analyze(main)),
                        AudioQuality.Analyze(candidate));
            });
            if (candidate != _newAudio) return;             // another file was chosen meanwhile
            (_oldQuality, _newQuality) = (was, now);
            _align = result;
            _acceptRisk = false;
            OffsetMs = result.OffsetMs;
            _measuredOffsetMs = _offsetMs;
            // a big change of speed also changes the pitch: playing the audio back at its old speed fixes both
            if (Math.Abs(result.DriftPercent) >= 1) MoveChart = false;
            _fixSpeed = result.HasDrift;
            Status = result.Kind is RecordingKind.Different or RecordingKind.Edited
                ? L.T("Las dos grabaciones no cuadran enteras: elige otro archivo o confirma que lo quieres igualmente.")
                : result.Kind == RecordingKind.Same ? L.T("Comparación hecha: las dos grabaciones cuadran de principio a fin.")
                : result.Confidence < 0.2
                ? L.T("El resultado es poco fiable: repróducelo y ajusta los milisegundos a mano si hace falta.")
                : L.T("Comparación hecha.");
        }
        catch (Exception ex)
        {
            AppLog.Error("align audio", ex);
            Status = L.X("No se pudieron comparar: {0}", ex.Message);
        }
        finally
        {
            IsDetecting = false;
            RaiseAll();
        }
    }

    // ── what to move ──────────────────────────────────────────────────

    /// <summary>Cut or pad the new audio; the chart is not touched (the safe option).</summary>
    public bool AdjustAudio
    {
        get => !_moveChart;
        set { if (value) MoveChart = false; }
    }

    /// <summary>Move the chart and leave the new file exactly as it came (no re-encoding).</summary>
    public bool MoveChart
    {
        get => _moveChart;
        set
        {
            if (_moveChart == value) return;
            _moveChart = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ModeIndex));
            OnPropertyChanged(nameof(AdjustAudio));
            OnPropertyChanged(nameof(ModeInfo));
            OnPropertyChanged(nameof(Warning));
            OnPropertyChanged(nameof(NeedsQuality));
        }
    }

    /// <summary>0 = cut or pad the audio, 1 = move the chart (what the combo box in the dialog shows).</summary>
    public int ModeIndex
    {
        get => _moveChart ? 1 : 0;
        set => MoveChart = value == 1;
    }

    public string ModeInfo
    {
        get
        {
            if (_newAudio is null) return "";
            bool copy = _moveChart && Playable(_newAudio);
            if (copy && FixSpeed && HasDrift)
                return L.F($"Se copia tal cual (sin recodificar) y el chart se mueve {_offsetMs:+0;-0;0} ms y ajusta su tempo ({_align!.DriftPercent:+0.###;-0.###} %) para seguirlo.");
            if (copy)
                return Math.Abs(_offsetMs) < 0.5
                    ? L.T("Se copia tal cual, sin recodificar: calidad idéntica al archivo original.")
                    : L.F($"Se copia tal cual (sin recodificar) y el chart entero se mueve {_offsetMs:+0;-0} ms.");
            var reason = Playable(_newAudio) ? L.T("se recodifica a .ogg") : L.F($"{Path.GetExtension(_newAudio)} no lo lee el juego: se convierte a .ogg");
            return _moveChart
                ? L.F($"{reason} y el chart se mueve {_offsetMs:+0;-0} ms.")
                : L.F($"{reason} {(Math.Abs(_offsetMs) < 0.5 ? L.T("sin recortar nada") : _offsetMs > 0 ? L.F($"quitándole {_offsetMs / 1000.0:0.###} s del principio") : L.F($"añadiéndole {-_offsetMs / 1000.0:0.###} s de silencio al principio"))}; el chart no se toca.");
        }
    }

    public bool NeedsQuality => _newAudio is not null && !(_moveChart && Playable(_newAudio));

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


    public string Warning
    {
        get
        {
            if (_newAudio is null) return "";
            var lines = new List<string>();
            double chartEnd = _main.LastNoteMs;
            double audioEnd = _moveChart ? _newAudioMs + Math.Min(0, _offsetMs) : _newAudioMs - _offsetMs;
            if (chartEnd > 0 && audioEnd > 0 && chartEnd > audioEnd + 500)
                lines.Add(L.F($"El audio nuevo se queda {(chartEnd - audioEnd) / 1000.0:0.#} s corto: las últimas notas quedarían sin música."));
            if (_moveChart && _offsetMs < 0 && _main.FirstNoteMs < -_offsetMs)
                lines.Add(L.T("Al mover el chart hacia atrás se perderían las primeras notas: mejor ajusta el audio."));
            if (_main.LoadedAudioPaths.Length > 1)
                lines.Add(L.F($"Se sustituyen las {_main.LoadedAudioPaths.Length} pistas separadas por esta mezcla."));
            return string.Join(Environment.NewLine, lines);
        }
    }

    // ── apply ─────────────────────────────────────────────────────────

    public bool IsBusy { get => _isBusy; private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIdle)); Raise(); } }
    public bool IsIdle => !_isBusy;
    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }
    public string Log { get => _log; private set { _log = value; OnPropertyChanged(); } }

    public bool CanApply => _newAudio is not null && !_isBusy && !_isDetecting && _main.SongFolder is not null && (!NeedsConfirm || _acceptRisk);

    private async Task ApplyAsync()
    {
        if (_newAudio is null || _main.SongFolder is not { } folder || _main.LoadedFilePath is not { } midi) return;
        if (!_main.SaveBeforeFileWork()) return;

        IsBusy = true;
        Status = L.T("Sustituyendo el audio…");
        Append(L.F($"Audio nuevo: {_newAudio}"));
        try
        {
            _main.ReleaseAudioFiles();
            var report = await SongAudioEditor.ReplaceAudioAsync(new ReplaceAudioOptions
            {
                Folder = folder,
                MidiPath = midi,
                NewAudio = _newAudio,
                OffsetMs = _offsetMs,
                MoveChart = _moveChart,
                Speed = FixSpeed ? _align!.SpeedFix : 1.0,
                Quality = QualityValue,
                Lossless = Lossless,
                Force = _acceptRisk,
            }, new Progress<string>(Append));

            _main.ReloadSongFromDisk();
            foreach (var line in report.Lines) Append(line);
            _main.Notify(L.X("Audio sustituido  ·  {0}", report.Summary), ToastKind.Success);
            Finished?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error("replace audio", ex);
            Status = L.X("No se pudo sustituir el audio: {0}", ex.Message);
            Append(Status);
            _main.ReloadSongFromDisk();
        }
        finally { IsBusy = false; }
    }

    private void Append(string line) => Log = Log.Length == 0 ? line : Log + Environment.NewLine + line;

    private void Raise()
    {
        (BrowseCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (DetectCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ZeroCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ApplyCommand as RelayCommand)?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanApply));
    }

    private void RaiseAll()
    {
        foreach (var name in new[]
        {
            nameof(HasNew), nameof(NewName), nameof(NewInfo), nameof(OffsetMs), nameof(OffsetLabel), nameof(AlignInfo),
            nameof(HasDrift), nameof(DriftInfo), nameof(FixSpeed), nameof(MoveChart), nameof(AdjustAudio), nameof(ModeIndex),
            nameof(ModeInfo), nameof(NeedsQuality), nameof(Warning), nameof(CurrentInfo), nameof(CurrentExtra),
            nameof(QualityInfo), nameof(IsWorse), nameof(NeedsConfirm), nameof(AcceptRisk),
        })
            OnPropertyChanged(name);
        Raise();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
