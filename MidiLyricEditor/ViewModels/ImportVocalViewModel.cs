using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>Options and live preview of "import a voice from an external MIDI".</summary>
public sealed class ImportVocalViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private VocalMidiImporter? _importer;
    private ImportTrackInfo? _track;
    private VoiceId _voice;
    private bool _useSongGrid;
    private double _offsetMs;
    private bool _importLyrics = true;
    private bool _replace = true;
    private bool _fitToRange = true;
    private string _status = L.T("Elige un archivo MIDI.");
    private string _syncStatus = "";
    private bool _isSyncing;
    private float[]? _envelope;
    private string? _envelopePath;

    public ImportVocalViewModel(MainViewModel main, VoiceId voice)
    {
        _main = main;
        _voice = voice;
        BrowseCommand     = new RelayCommand(() => BrowseRequested?.Invoke());
        ImportCommand     = new RelayCommand(Import, () => CanImport);
        AutoSyncCommand   = new RelayCommand(AutoSync, () => _importer is not null && _track is not null && !_isSyncing && _main.VocalReferenceAudio is not null);
        AlignToCursorCommand = new RelayCommand(AlignFirstNoteToCursor, () => _track is not null);
        ZeroOffsetCommand = new RelayCommand(() => OffsetMs = 0);
        NudgeCommand      = new RelayCommand<string>(s => { if (double.TryParse(s, out var d)) OffsetMs += d; });
        Replace = main.NotesOf(voice).Count > 0;
    }

    public event Action? BrowseRequested;
    public event Action? Imported;

    public ICommand BrowseCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand AutoSyncCommand { get; }
    public ICommand AlignToCursorCommand { get; }
    public ICommand ZeroOffsetCommand { get; }
    public ICommand NudgeCommand { get; }

    public string FilePath => _importer?.Path ?? "";
    public string FileName => _importer is null ? L.T("(ningún archivo)") : Path.GetFileName(_importer.Path);
    public bool HasFile => _importer is not null;
    public List<ImportTrackInfo> Tracks => _importer?.Tracks ?? [];

    public string FileInfo => _importer is null ? "" :
        L.X("{0} pistas con notas · {1} ticks/negra · {2}", _importer.Tracks.Count, _importer.TicksPerQuarter, _importer.HasOwnTempo ? L.F($"tempo propio ({_importer.InitialBpm:0.#} BPM inicial)") : L.T("sin tempo (120 BPM por defecto)"));

    public ImportTrackInfo? Track
    {
        get => _track;
        set { _track = value; OnPropertyChanged(); RefreshPreview(); }
    }

    public VoiceId Voice
    {
        get => _voice;
        set
        {
            if (_voice == value) return;
            _voice = value;
            Replace = _main.NotesOf(value).Count > 0;
            OnPropertyChanged(); OnPropertyChanged(nameof(IsV0)); OnPropertyChanged(nameof(IsV1));
            OnPropertyChanged(nameof(IsV2)); OnPropertyChanged(nameof(IsV3)); OnPropertyChanged(nameof(ReplaceLabel));
        }
    }
    public bool IsV0 { get => _voice == VoiceId.Main;     set { if (value) Voice = VoiceId.Main;     else OnPropertyChanged(); } }
    public bool IsV1 { get => _voice == VoiceId.Harmony1; set { if (value) Voice = VoiceId.Harmony1; else OnPropertyChanged(); } }
    public bool IsV2 { get => _voice == VoiceId.Harmony2; set { if (value) Voice = VoiceId.Harmony2; else OnPropertyChanged(); } }
    public bool IsV3 { get => _voice == VoiceId.Harmony3; set { if (value) Voice = VoiceId.Harmony3; else OnPropertyChanged(); } }

    /// <summary>false = absolute ms from the external file's tempo; true = ticks on the song's tempo map.</summary>
    public bool UseSongGrid
    {
        get => _useSongGrid;
        set { _useSongGrid = value; OnPropertyChanged(); OnPropertyChanged(nameof(UseAbsolute)); RefreshPreview(); }
    }
    public bool UseAbsolute { get => !_useSongGrid; set { if (value) UseSongGrid = false; else OnPropertyChanged(); } }

    public double OffsetMs
    {
        get => _offsetMs;
        set { _offsetMs = Math.Round(value); OnPropertyChanged(); OnPropertyChanged(nameof(OffsetLabel)); RefreshPreview(); }
    }
    public string OffsetLabel => $"{_offsetMs:+0;-0;0} ms";

    public bool ImportLyrics { get => _importLyrics; set { _importLyrics = value; OnPropertyChanged(); RefreshPreview(); } }
    public bool Replace      { get => _replace;      set { _replace = value;      OnPropertyChanged(); } }
    public bool FitToRange   { get => _fitToRange;   set { _fitToRange = value;   OnPropertyChanged(); RefreshPreview(); } }
    public string ReplaceLabel => L.F($"Reemplazar las notas que ya tiene {VoiceConfig.GetShortLabel(_voice)} ({_main.NotesOf(_voice).Count})");
    public bool TrackHasLyrics => _track?.LyricCount > 0;

    public string Status     { get => _status;     private set { _status = value; OnPropertyChanged(); } }
    public string SyncStatus { get => _syncStatus; private set { _syncStatus = value; OnPropertyChanged(); } }
    public bool IsSyncing    { get => _isSyncing;  private set { _isSyncing = value; OnPropertyChanged(); Raise(); } }
    public bool CanAutoSync => _main.VocalReferenceAudio is not null;
    public string AutoSyncHint => _main.HasVocalStem
        ? L.T("Usa vocals.ogg para estimar el desplazamiento.")
        : _main.VocalReferenceAudio is null ? L.T("Sin audio cargado: no se puede estimar.") : L.T("Sin pista de voz separada: la estimación usa la mezcla completa y es menos fiable.");

    public bool CanImport => _importer is not null && _track is not null && Preview.Count > 0;
    public List<VocalNote> Preview { get; private set; } = [];

    public void LoadFile(string path)
    {
        try
        {
            _importer = new VocalMidiImporter(path);
            OnPropertyChanged(nameof(FilePath)); OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(HasFile)); OnPropertyChanged(nameof(Tracks)); OnPropertyChanged(nameof(FileInfo));
            if (_importer.Tracks.Count == 0)
            {
                Track = null;
                Status = L.T("Ese MIDI no tiene ninguna pista con notas.");
                return;
            }
            // A file made on the song's tempo map normally has no tempo of its own or the same PPQ.
            _useSongGrid = !_importer.HasOwnTempo;
            OnPropertyChanged(nameof(UseSongGrid)); OnPropertyChanged(nameof(UseAbsolute));
            Track = _importer.Tracks[_importer.SuggestTrack()];
        }
        catch (Exception ex)
        {
            _importer = null;
            Track = null;
            Status = L.X("No se pudo leer el MIDI: {0}", ex.Message);
        }
    }

    private void RefreshPreview()
    {
        if (_importer is null || _track is null) { Preview = []; Raise(); return; }
        Preview = _importer.GetNotes(_track.Index, _voice, _useSongGrid ? _main.SongTempoMap : null, _offsetMs, _importLyrics, _fitToRange);
        OnPropertyChanged(nameof(TrackHasLyrics));
        if (Preview.Count == 0) Status = L.T("Con este desplazamiento no queda ninguna nota dentro de la canción.");
        else
        {
            int withText = Preview.Count(n => !string.IsNullOrWhiteSpace(n.Text));
            Status = L.X("{0} notas · primera en {1} · última termina en {2}{3}", Preview.Count, MidiLyricService.FormatMs(Preview[0].StartMs), MidiLyricService.FormatMs(Preview[^1].EndMs), withText > 0 ? L.F($" · {withText} con letra") : L.T(" · sin letra (se escribe después en «Letra por frases»)"));
        }
        Raise();
    }

    private void AlignFirstNoteToCursor()
    {
        if (_importer is null || _track is null) return;
        var raw = _importer.GetNotes(_track.Index, _voice, _useSongGrid ? _main.SongTempoMap : null, 0, false, false);
        if (raw.Count == 0) return;
        OffsetMs = _main.CurrentTimeMs - raw[0].StartMs;
        SyncStatus = L.F($"Primera nota colocada en {MidiLyricService.FormatMs(_main.CurrentTimeMs)}.");
    }

    private void AutoSync()
    {
        if (_importer is null || _track is null) return;
        var audio = _main.VocalReferenceAudio;
        if (audio is null) return;
        var raw = _importer.GetNotes(_track.Index, _voice, _useSongGrid ? _main.SongTempoMap : null, 0, false, false);
        if (raw.Count == 0) return;

        IsSyncing = true;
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
        if (!CanImport) return;
        _main.ImportVocalNotes(Preview.Select(n => n.Clone()).ToList(), _voice, _replace);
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
