using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Melanchall.DryWetMidi.Core;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// Audio → «Re-sincronizar el chart con el audio…»: measures how far the chart is from the audio
/// along the whole song and moves it back in time (only the tempo map changes, see <see cref="ChartResync"/>).
/// </summary>
public sealed class ResyncViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private readonly SongData.AudioChange? _change;
    private int _sourceIndex;
    private int _modeIndex;
    private double _extraMs;
    private bool _force;
    private bool _isBusy;
    private ResyncAnalysis? _analysis;
    private string _status = "";
    private CancellationTokenSource? _cts;

    public ResyncViewModel(MainViewModel main)
    {
        _main = main;
        _change = main.SongFolder is { } folder ? SongData.LastAudioChange(folder) : null;
        _sourceIndex = _change is not null ? 0 : 1;
        AnalyzeCommand = new RelayCommand(() => _ = AnalyzeAsync(), () => !_isBusy);
        NudgeCommand = new RelayCommand<string>(s => { if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) ExtraMs += d; });
        ApplyCommand = new RelayCommand(() => _ = ApplyAsync(), () => CanApply);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? Finished;

    public ICommand AnalyzeCommand { get; }
    public ICommand NudgeCommand { get; }
    public ICommand ApplyCommand { get; }

    // ── what it is compared with ──────────────────────────────────────

    public bool HasReference => _change is not null;

    public string ReferenceInfo => _change is { } c
        ? L.F($"{string.Join(" + ", c.OldAudio.Select(Path.GetFileName))}, guardado al cambiar el audio el {c.When:dd/MM/yyyy HH:mm}")
        : L.T("Esta canción no tiene copia del audio anterior (se guarda al sustituir o recortar el audio desde la versión 1.7.4).");

    /// <summary>0 = the old audio (exact), 1 = the chart's notes against the audio (approximate).</summary>
    public int SourceIndex
    {
        get => _sourceIndex;
        set
        {
            if (value == 0 && _change is null) value = 1;
            if (_sourceIndex == value) return;
            _sourceIndex = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceAudio));
            OnPropertyChanged(nameof(SourceChart));
            _ = AnalyzeAsync();
        }
    }

    public bool SourceAudio { get => _sourceIndex == 0; set { if (value) SourceIndex = 0; } }
    public bool SourceChart { get => _sourceIndex == 1; set { if (value) SourceIndex = 1; } }

    public string SourceInfo => _sourceIndex == 0
        ? L.T("Compara la grabación con la que se hizo el chart con la de ahora, tramo a tramo: es lo más exacto.")
        : L.T("Compara los golpes de las notas del chart (batería, guitarras, voz) con los del audio. Es aproximado (unos ±10 ms) y funciona mejor con batería; con solo voz puede no ser fiable.");

    // ── the measure ───────────────────────────────────────────────────

    public bool IsBusy
    {
        get => _isBusy;
        private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIdle)); RaiseCommands(); }
    }

    public bool IsIdle => !_isBusy;
    public bool HasResult => _analysis is { Usable: true };
    public ResyncAnalysis? Analysis => _analysis;

    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }

    public async Task AnalyzeAsync()
    {
        if (_main.LoadedFilePath is not { } midi || _main.LoadedAudioPaths.Length == 0) { Status = L.T("La canción no tiene audio cargado."); return; }
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        IsBusy = true;
        _analysis = null;
        RaiseResult();
        Status = _sourceIndex == 0 ? L.T("Comparando las dos grabaciones…") : L.T("Comparando las notas con el audio…");
        var audio = _main.LoadedAudioPaths.ToList();
        var change = _change;
        bool fromAudio = _sourceIndex == 0 && change is not null;
        try
        {
            var result = await Task.Run(() =>
            {
                var current = MidiFile.Read(midi, MidiLyricService.ReadingSettings);
                if (fromAudio)
                {
                    var before = MidiFile.Read(change!.ChartBefore, MidiLyricService.ReadingSettings);
                    double shift = ChartResync.ChartShift(before, current);
                    return ChartResync.FromAudio(change.OldAudio, audio, shift, cts.Token);
                }
                return ChartResync.FromChart(current, audio, cts.Token);
            }, cts.Token);
            if (cts.IsCancellationRequested) return;
            _analysis = result;
            _modeIndex = (int)result.Recommended;
            _extraMs = 0;
            _force = false;
            AppLog.Write($"resync: {(fromAudio ? "audio" : "chart")} {result.Points.Count}/{result.Windows} windows, " +
                         $"constant {result.ConstantMs:0.0}±{result.SpreadConstant:0.0}, drift {result.DriftA:0.0}+{result.DriftB * 60000:0.0}/min±{result.SpreadDrift:0.0}, " +
                         $"follow ±{result.SpreadFollow:0.0} → {result.Recommended}, reliable {result.Reliable}");
            Status = result.Usable ? "" : L.T("No se ha podido medir: casi ningún tramo coincide.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("resync analyze", ex);
            Status = L.X("No se pudo medir: {0}", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) IsBusy = false;
            RaiseResult();
        }
    }

    /// <summary>What was measured, in words.</summary>
    public string Summary
    {
        get
        {
            if (_analysis is not { Usable: true } a) return "";
            string agree = L.F($"{a.Points.Count} de {a.Windows} tramos de 12 s coinciden");
            double start = a.LagAt(a.Recommended, a.Points[0].AtMs), end = a.LagAt(a.Recommended, a.Points[^1].AtMs);
            if (Math.Abs(start) < 4 && Math.Abs(end) < 4)
                return L.F($"El chart ya está en su sitio: se desvía menos de 4 ms ({agree}).");
            string Late(double ms) => ms > 0 ? L.F($"{ms:0} ms antes de tiempo") : L.F($"{-ms:0} ms tarde");
            return a.Recommended switch
            {
                ResyncMode.Constant => L.F($"El chart va {Late(a.ConstantMs)}, igual en toda la canción ({agree})."),
                ResyncMode.Drift => L.F($"El desfase cambia poco a poco: {Late(start)} al principio y {Late(end)} al final; la grabación nueva va a otra velocidad ({agree})."),
                _ => L.F($"El desfase cambia a lo largo de la canción (entre {a.Curve.Min(p => p.LagMs):+0;-0} y {a.Curve.Max(p => p.LagMs):+0;-0} ms) ({agree})."),
            };
        }
    }

    public string Warning
    {
        get
        {
            if (_analysis is not { } a) return "";
            if (!a.Usable)
                return a.FromAudio
                    ? L.T("Las dos grabaciones no se parecen lo bastante (¿es otra versión de la canción, en vivo o con otro arreglo?). Prueba con «las notas del chart» o ajusta a mano.")
                    : L.T("Las notas y el audio no coinciden en casi ningún tramo: con esto no se puede re-sincronizar. Si tienes el audio anterior, sustitúyelo de nuevo para que quede guardado.");
            if (!a.Reliable)
                return L.T("Resultado poco fiable: pocos tramos coinciden o no encajan bien entre sí. Escucha antes de aplicarlo.");
            return "";
        }
    }

    public bool NeedsForce => _analysis is { Usable: true, Reliable: false };

    public bool Force
    {
        get => _force;
        set { _force = value; OnPropertyChanged(); RaiseCommands(); }
    }

    // ── what to do ────────────────────────────────────────────────────

    public int ModeIndex
    {
        get => _modeIndex;
        set { _modeIndex = value; OnPropertyChanged(); RaiseResult(); }
    }

    public ResyncMode Mode => (ResyncMode)_modeIndex;

    public bool ModeConstant { get => _modeIndex == 0; set { if (value) ModeIndex = 0; } }
    public bool ModeDrift { get => _modeIndex == 1; set { if (value) ModeIndex = 1; } }
    public bool ModeFollow { get => _modeIndex == 2; set { if (value) ModeIndex = 2; } }

    public string ConstantLabel => _analysis is { Usable: true } a ? L.F($"Mover todo igual ({a.ConstantMs:+0;-0;0} ms, encaja ±{a.SpreadConstant:0.#} ms)") : L.T("Mover todo igual");
    public string DriftLabel => _analysis is { Usable: true } a
        ? L.F($"Corregir la velocidad ({a.LagAt(ResyncMode.Drift, a.Points[0].AtMs):+0;-0;0} → {a.LagAt(ResyncMode.Drift, a.Points[^1].AtMs):+0;-0;0} ms, encaja ±{a.SpreadDrift:0.#} ms)")
        : L.T("Corregir la velocidad");
    public string FollowLabel => _analysis is { Usable: true } a
        ? L.F($"Seguir la canción tramo a tramo (encaja ±{a.SpreadFollow:0.#} ms)")
        : L.T("Seguir la canción tramo a tramo");

    /// <summary>A manual correction on top of the measure (ms, positive = later).</summary>
    public double ExtraMs
    {
        get => _extraMs;
        set { _extraMs = Math.Clamp(Math.Round(value), -2000, 2000); OnPropertyChanged(); OnPropertyChanged(nameof(ExtraLabel)); OnPropertyChanged(nameof(Plot)); }
    }

    public string ExtraLabel => $"{_extraMs:+0;-0;0} ms";

    /// <summary>The lag applied at chart time ms.</summary>
    public double LagAt(double ms) => (_analysis?.LagAt(Mode, ms) ?? 0) + _extraMs;

    /// <summary>Bumped whenever the plot has to be drawn again.</summary>
    public int Plot => _analysis?.GetHashCode() ^ _modeIndex ^ (int)_extraMs ?? 0;

    public bool CanApply => !_isBusy && _analysis is { Usable: true } a && (a.Reliable || _force) && _main.LoadedFilePath is not null;

    private async Task ApplyAsync()
    {
        if (_analysis is not { } a || _main.LoadedFilePath is not { } midi || _main.SongFolder is not { } folder) return;
        if (!_main.SaveBeforeFileWork()) return;
        IsBusy = true;
        Status = L.T("Moviendo el chart…");
        var mode = Mode;
        double extra = _extraMs;
        var bends = mode == ResyncMode.Follow ? a.Curve.Select(p => p.AtMs).ToList() : [];
        try
        {
            var result = await Task.Run(() =>
            {
                var file = MidiFile.Read(midi, MidiLyricService.ReadingSettings);
                var r = ChartResync.Apply(file, ms => a.LagAt(mode, ms) + extra, bends);
                SongVersions.Snapshot(midi);
                try { File.Copy(midi, midi + ".bak", overwrite: true); } catch { /* best effort */ }
                MidiLyricService.PinTrackNames(file);
                file.Write(midi, overwriteFile: true, settings: MidiLyricService.WritingSettings);
                SongVersions.Snapshot(midi);

                // the preview starts where the same music now is
                var ini = SongIni.TryLoad(folder);
                int preview = ini?.GetInt("preview_start_time", -1) ?? -1;
                if (ini is not null && preview > 0)
                {
                    ini.Set("preview_start_time", ((long)Math.Round(preview + a.LagAt(mode, preview) + extra)).ToString());
                    ini.Save(Path.Combine(folder, "song.ini"));
                }
                return r;
            });
            AppLog.Write($"resync: applied {mode} {result.Text} (+{extra} ms manual), {result.TempoEvents} tempo events");
            _main.ReloadSongFromDisk();
            _main.Notify(L.F($"Chart re-sincronizado: {result.Text}. Si no te convence: Archivo → Versiones guardadas."), ToastKind.Success);
            Finished?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error("resync apply", ex);
            Status = ex is InvalidOperationException ? ex.Message : L.X("No se pudo re-sincronizar: {0}", ex.Message);
        }
        finally { IsBusy = false; }
    }

    public void Cancel() => _cts?.Cancel();

    private void RaiseResult()
    {
        foreach (var name in new[] { nameof(HasResult), nameof(Analysis), nameof(Summary), nameof(Warning), nameof(NeedsForce),
                                     nameof(ModeIndex), nameof(ModeConstant), nameof(ModeDrift), nameof(ModeFollow), nameof(ConstantLabel), nameof(DriftLabel), nameof(FollowLabel),
                                     nameof(ExtraMs), nameof(ExtraLabel), nameof(Plot), nameof(Force), nameof(SourceInfo) })
            OnPropertyChanged(name);
        RaiseCommands();
    }

    private void RaiseCommands()
    {
        (AnalyzeCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ApplyCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
