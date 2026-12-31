using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>Options and live preview of "import the voice from an UltraStar / WorldParty .txt".</summary>
public sealed class ImportUltraStarViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private UltraStarSong? _song;
    private VoiceId _voice;
    private int _player;
    private double _offsetMs;
    private int _transpose;
    private bool _useLines = true, _spoken = true, _growShort = true, _golden, _fitToRange = true, _replace;
    private bool _spreadDuet = true;
    private List<(UltraStarImportResult Result, VoiceId Voice)> _parts = [];
    private string _status = L.T("Elige el .txt de la canción de UltraStar.");
    private string _syncStatus = "";
    private bool _isSyncing;
    private float[]? _envelope;
    private string? _envelopePath;

    public ImportUltraStarViewModel(MainViewModel main, VoiceId voice)
    {
        _main = main;
        _voice = voice;
        _replace = main.NotesOf(voice).Count > 0;
        _golden = main.Overdrive.Count == 0;
        BrowseCommand        = new RelayCommand(() => BrowseRequested?.Invoke());
        ImportCommand        = new RelayCommand(Import, () => CanImport);
        AutoSyncCommand      = new RelayCommand(AutoSync, () => _song is not null && !_isSyncing && _main.VocalReferenceAudio is not null);
        AlignToCursorCommand = new RelayCommand(AlignFirstNoteToCursor, () => _song is not null);
        ZeroOffsetCommand    = new RelayCommand(() => OffsetMs = 0);
        NudgeCommand         = new RelayCommand<string>(s => { if (double.TryParse(s, out var d)) OffsetMs += d; });
        TransposeCommand     = new RelayCommand<string>(s => { if (int.TryParse(s, out var d)) Transpose += d; });
    }

    public event Action? BrowseRequested;
    public event Action? Imported;

    public ICommand BrowseCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand AutoSyncCommand { get; }
    public ICommand AlignToCursorCommand { get; }
    public ICommand ZeroOffsetCommand { get; }
    public ICommand NudgeCommand { get; }
    public ICommand TransposeCommand { get; }

    // ── the file ──────────────────────────────────────────────────────

    public bool HasFile => _song is not null;
    public string FileName => _song is null ? L.T("(ningún archivo)") : Path.GetFileName(_song.Path);

    public string FileInfo
    {
        get
        {
            if (_song is null) return "";
            var parts = new List<string>();
            var credits = $"{_song.Artist} — {_song.Title}".Trim(' ', '—');
            if (credits.Length > 0) parts.Add(credits);
            parts.Add(L.F($"{_song.Notes.Count} notas en {_song.Lines.Count} líneas"));
            parts.Add(L.F($"{_song.Bpm.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} BPM · empieza en {MidiLyricService.FormatMs(_song.FirstNoteMs)}"));
            if (_song.Creator.Length > 0) parts.Add(L.X("de {0}", _song.Creator));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>The first lines of the karaoke file, to be sure it is the right song before importing.</summary>
    public string LyricPreview => _song is null ? "" :
        string.Join(Environment.NewLine, _song.Lines.Where(l => _player == 0 || l.Player == _player).Take(3).Select(l => l.Text));

    public string Warnings => _song is null || _song.Warnings.Count == 0 ? "" :
        string.Join(Environment.NewLine, _song.Warnings.Take(4));
    public bool HasWarnings => Warnings.Length > 0;

    // ── duet singers ──────────────────────────────────────────────────

    public bool IsDuet => _song?.IsDuet == true;

    /// <summary>A duet file into the voices of the game: V0 with everything, one harmony per singer.</summary>
    public bool SpreadDuet
    {
        get => _spreadDuet && IsDuet;
        set { _spreadDuet = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanChoosePart)); RefreshPreview(); }
    }

    /// <summary>The singer and the target voice are only free when the duet is not being spread.</summary>
    public bool CanChoosePart => !SpreadDuet;

    public string DuetLabel
    {
        get
        {
            if (_song is null || !_song.IsDuet) return "";
            var voices = new[] { "V1", "V2", "V3" };
            var who = _song.Players.Take(3).Select((p, i) => $"{voices[i]} = {_song.PlayerName(p)}");
            return L.F($"Repartir el dueto en las voces del juego (V0 = los dos · {string.Join(" · ", who)})");
        }
    }
    public List<PlayerOption> PlayerOptions { get; private set; } = [];
    public PlayerOption? SelectedPlayer
    {
        get => PlayerOptions.FirstOrDefault(p => p.Number == _player);
        set { _player = value?.Number ?? 0; OnPropertyChanged(); OnPropertyChanged(nameof(LyricPreview)); RefreshPreview(); }
    }
    public sealed record PlayerOption(int Number, string Display);

    // ── target ────────────────────────────────────────────────────────

    public VoiceId Voice
    {
        get => _voice;
        set
        {
            if (_voice == value) return;
            _voice = value;
            Replace = _main.NotesOf(value).Count > 0;
            OnPropertyChanged(); OnPropertyChanged(nameof(IsV0)); OnPropertyChanged(nameof(IsV1));
            OnPropertyChanged(nameof(IsV2)); OnPropertyChanged(nameof(IsV3));
            OnPropertyChanged(nameof(ReplaceLabel)); OnPropertyChanged(nameof(CanGolden));
            RefreshPreview();
        }
    }
    public bool IsV0 { get => _voice == VoiceId.Main;     set { if (value) Voice = VoiceId.Main;     else OnPropertyChanged(); } }
    public bool IsV1 { get => _voice == VoiceId.Harmony1; set { if (value) Voice = VoiceId.Harmony1; else OnPropertyChanged(); } }
    public bool IsV2 { get => _voice == VoiceId.Harmony2; set { if (value) Voice = VoiceId.Harmony2; else OnPropertyChanged(); } }
    public bool IsV3 { get => _voice == VoiceId.Harmony3; set { if (value) Voice = VoiceId.Harmony3; else OnPropertyChanged(); } }

    public double OffsetMs
    {
        get => _offsetMs;
        set { _offsetMs = Math.Round(value); OnPropertyChanged(); RefreshPreview(); }
    }

    public int Transpose
    {
        get => _transpose;
        set { _transpose = Math.Clamp(value, -24, 24); OnPropertyChanged(); OnPropertyChanged(nameof(TransposeLabel)); RefreshPreview(); }
    }
    public string TransposeLabel => _transpose == 0 ? L.T("sin cambio") : L.F($"{_transpose:+0;-0} semitonos");

    public bool UseLines   { get => _useLines;   set { _useLines = value;   OnPropertyChanged(); RefreshPreview(); } }
    public bool Spoken     { get => _spoken;     set { _spoken = value;     OnPropertyChanged(); RefreshPreview(); } }
    public bool GrowShort  { get => _growShort;  set { _growShort = value;  OnPropertyChanged(); RefreshPreview(); } }
    public bool Golden     { get => _golden;     set { _golden = value;     OnPropertyChanged(); RefreshPreview(); } }
    public bool FitToRange { get => _fitToRange; set { _fitToRange = value; OnPropertyChanged(); RefreshPreview(); } }
    public bool Replace    { get => _replace;    set { _replace = value;    OnPropertyChanged(); } }

    public bool CanGolden => _voice == VoiceId.Main;
    public string ReplaceLabel => L.F($"Reemplazar las notas que ya tiene {VoiceConfig.GetShortLabel(_voice)} ({_main.NotesOf(_voice).Count})");
    public string GoldenLabel => Preview is { GoldenLines: > 0 }
        ? L.F($"Notas doradas → Star Power ({Preview.GoldenLines} frases)")
        : L.T("Notas doradas → Star Power");

    // ── preview ───────────────────────────────────────────────────────

    public UltraStarImportResult? Preview { get; private set; }
    public bool CanImport => Preview is { Notes.Count: > 0 };

    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }
    public string SyncStatus { get => _syncStatus; private set { _syncStatus = value; OnPropertyChanged(); } }
    public bool IsSyncing { get => _isSyncing; private set { _isSyncing = value; OnPropertyChanged(); Raise(); } }
    public string AutoSyncHint => VocalAiEnvironment.IsInstalled && _main.VocalReferenceAudio is not null
        ? L.X("Busca la voz en el audio con el modelo propio y coloca las notas encima{0}", _main.HasVocalStem ? "." : L.T(" (separa la voz antes: de medio minuto a unos minutos)."))
        : _main.HasVocalStem
        ? L.T("Usa vocals.ogg para estimar el desplazamiento.")
        : _main.VocalReferenceAudio is null ? L.T("Sin audio cargado: no se puede estimar.")
        : L.T("Sin pista de voz separada: la estimación usa la mezcla completa y es menos fiable.");

    public void LoadFile(string path)
    {
        try
        {
            var song = UltraStarSong.Load(path);
            if (song.Notes.Count == 0)
            {
                Status = L.T("Ese .txt no tiene notas de UltraStar (¿es solo la letra?).");
                _song = null;
                RaiseFile();
                return;
            }
            _song = song;
            _player = song.IsDuet ? song.Players[0] : 0;
            _spreadDuet = song.IsDuet;
            PlayerOptions = song.IsDuet
                ? [.. song.Players.Select(p => new PlayerOption(p, L.F($"{song.PlayerName(p)} ({song.Lines.Count(l => l.Player == p)} líneas)"))),
                   new PlayerOption(0, L.T("Los dos juntos en una sola voz"))]
                : [];
            RaiseFile();
            RefreshPreview();
        }
        catch (Exception ex)
        {
            _song = null;
            RaiseFile();
            Status = L.X("No se pudo leer el archivo: {0}", ex.Message);
            AppLog.Error("ultrastar read", ex);
        }
    }

    private void RaiseFile()
    {
        OnPropertyChanged(nameof(HasFile)); OnPropertyChanged(nameof(FileName)); OnPropertyChanged(nameof(FileInfo));
        OnPropertyChanged(nameof(LyricPreview)); OnPropertyChanged(nameof(Warnings)); OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(IsDuet)); OnPropertyChanged(nameof(PlayerOptions)); OnPropertyChanged(nameof(SelectedPlayer));
        OnPropertyChanged(nameof(SpreadDuet)); OnPropertyChanged(nameof(CanChoosePart)); OnPropertyChanged(nameof(DuetLabel));
    }

    private void RefreshPreview()
    {
        if (_song is null) { Preview = null; _parts = []; Raise(); return; }
        var options = new UltraStarImportOptions
        {
            Voice = SpreadDuet ? VoiceId.Main : _voice, Player = _player, OffsetMs = _offsetMs, Transpose = _transpose,
            FitToRange = _fitToRange, Spoken = _spoken, GrowShort = _growShort,
            UseLines = _useLines, GoldenAsOverdrive = _golden && (CanGolden || SpreadDuet),
        };
        if (SpreadDuet)
        {
            _parts = UltraStarImport.BuildAll(_song, options);
            Preview = _parts[0].Result;
        }
        else
        {
            _parts = [];
            Preview = UltraStarImport.Build(_song, options);
        }
        OnPropertyChanged(nameof(Preview)); OnPropertyChanged(nameof(GoldenLabel));

        var p = Preview;
        if (p.Notes.Count == 0) { Status = L.T("No hay notas que importar con estas opciones."); Raise(); return; }

        var parts = new List<string>
        {
            L.F($"{p.Notes.Count} notas · {p.Phrases.Count} frases"),
            L.F($"de {MidiLyricService.FormatMs(p.FirstMs)} a {MidiLyricService.FormatMs(p.LastMs)}"),
        };
        if (p.Continuations > 0) parts.Add(L.F($"{p.Continuations} prolongaciones «+»"));
        if (p.SpokenNotes > 0) parts.Add(L.F($"{p.SpokenNotes} habladas"));
        if (p.Overdrive.Count > 0) parts.Add(L.F($"{p.Overdrive.Count} de Star Power"));
        if (p.Octaves != 0) parts.Add(L.F($"{Math.Abs(p.Octaves)} octava(s) {(p.Octaves > 0 ? L.T("arriba") : L.T("abajo"))} para entrar en el rango cantable"));
        if (SpreadDuet)
            parts.Add(L.X("dueto: {0}", string.Join(" · ", _parts.Skip(1).Select(x => L.F($"{VoiceConfig.GetShortLabel(x.Voice)} {x.Result.Notes.Count} notas")))));
        Status = string.Join(" · ", parts) + ".";

        double audio = _main.AudioDurationMs;
        if (audio > 1000 && p.LastMs > audio + 1500)
            Status += L.F($" ⚠ Las notas terminan {(p.LastMs - audio) / 1000:0.0} s después del audio de la canción: puede que el mp3 del karaoke no sea la misma versión.");
        else if (p.FirstMs < 0)
            Status += L.T(" ⚠ Con este desplazamiento hay notas antes del comienzo.");
        Raise();
    }

    private void AlignFirstNoteToCursor()
    {
        if (_song is null) return;
        OffsetMs = _main.CurrentTimeMs - _song.FirstNoteMs;
        SyncStatus = L.F($"Primera nota colocada en {MidiLyricService.FormatMs(_main.CurrentTimeMs)}.");
    }

    private void AutoSync()
    {
        if (_song is null || Preview is null) return;
        var audio = _main.VocalReferenceAudio;
        if (audio is null) return;
        var raw = UltraStarImport.Build(_song, new UltraStarImportOptions { Voice = _voice, Player = _player, FitToRange = false }).Notes;
        if (raw.Count == 0) return;

        IsSyncing = true;
        if (VocalAiEnvironment.IsInstalled) { _ = AutoSyncByVoiceAsync(audio, raw); return; }
        SyncByLoudness(audio, raw);
    }

    /// <summary>The own vocal model hears the voice and the notes are slid over it; the loudness curve is the plan B.</summary>
    private async Task AutoSyncByVoiceAsync(string audio, List<VocalNote> raw)
    {
        SyncStatus = L.T("Escuchando la voz del audio…");
        var work = Path.Combine(Path.GetTempPath(), "mle_sync_" + Guid.NewGuid().ToString("N"));
        try
        {
            var progress = new Progress<VocalAiProgress>(p => { if (IsSyncing && p.Stage != "warn") SyncStatus = p.Message; });
            var sync = await VocalAiRunner.SyncAsync(audio, _main.HasVocalStem, raw, work, progress, CancellationToken.None);
            IsSyncing = false;
            if (sync.Sure) OffsetMs = Math.Round(sync.OffsetMs);
            SyncStatus = sync.Warning is { } w ? "⚠ " + char.ToUpper(w[0]) + w[1..] + "."
                : L.F($"Voz encontrada: {sync.OffsetMs:+0;-0;0} ms. Margen de error habitual: unos 20 ms.");
        }
        catch (Exception ex)
        {
            AppLog.Error("karaoke sync", ex);
            SyncByLoudness(audio, raw);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception ex) { AppLog.Write("karaoke sync clean: " + ex.Message); }
        }
    }

    private void SyncByLoudness(string audio, List<VocalNote> raw)
    {
        SyncStatus = L.T("Analizando el audio…");
        var dispatcher = Dispatcher.CurrentDispatcher;
        Task.Run(() =>
        {
            if (_envelope is null || _envelopePath != audio) { _envelope = VocalSync.Envelope(audio); _envelopePath = audio; }
            return VocalSync.EstimateOffset(_envelope, raw);
        }).ContinueWith(t => dispatcher.BeginInvoke(() =>
        {
            IsSyncing = false;
            if (!t.IsCompletedSuccessfully)
            {
                SyncStatus = L.X("No se pudo analizar el audio: {0}", t.Exception?.InnerException?.Message ?? "error");
                return;
            }
            var (off, conf) = t.Result;
            OffsetMs = off;
            SyncStatus = L.F($"Desplazamiento estimado: {off:+0;-0;0} ms (confianza {conf:P0}). Escucha y ajusta a oído.");
        }));
    }

    private void Import()
    {
        if (Preview is not { Notes.Count: > 0 } p) return;
        if (SpreadDuet && _parts.Count > 1) _main.ImportUltraStarDuet(_parts);
        else _main.ImportUltraStar(p, _voice, _replace);
        Imported?.Invoke();
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(CanImport));
        (ImportCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (AutoSyncCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (AlignToCursorCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
