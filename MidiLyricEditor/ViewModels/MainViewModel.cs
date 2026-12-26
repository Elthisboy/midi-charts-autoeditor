using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using System.Windows;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

public enum HighwayMode { Raw, Yarg }

public enum ToastKind { Info, Success, Error }

/// <summary>
/// Root ViewModel. Owns the song model:
///   • <see cref="Notes"/>          — every sung note of every voice (source of truth for vocals)
///   • <see cref="InstrumentTracks"/> — guitar/bass/drums/keys notes per difficulty
/// The lyrics grid (<see cref="Events"/>), the highway, the piano roll and the instrument
/// editors are all views over these two collections, so edits made anywhere are saved
/// by the single <see cref="Save"/> path.
/// </summary>
public partial class MainViewModel : INotifyPropertyChanged, IPlaybackController
{
    private const int MaxUndoHistory = 50;
    private const double DefaultNewNoteMs = 250.0;

    private readonly MidiLyricService _service = new();
    private readonly AudioPlaybackService _audio = new();
    private readonly DispatcherTimer _playbackTimer;

    // Undo/redo: each snapshot is a deep copy of every vocal note.
    private record VocalSnapshot(List<VocalNote> Notes, List<VocalPhrase> Phrases, List<VocalPhrase> Overdrive);

    /// <summary>Star power (overdrive) phrases of the vocals; written to every vocal track when changed.</summary>
    public List<VocalPhrase> Overdrive { get; private set; } = [];
    private bool _overdriveDirty;
    private readonly Stack<VocalSnapshot> _undoStack = new();
    private readonly Stack<VocalSnapshot> _redoStack = new();

    private string _statusText = "Listo. Abre una carpeta de canción o un archivo .mid.";
    private string _audioTimeDisplay = "—";
    private string _playPauseLabel = "Reproducir";
    private bool _autoFollow = true;
    private int _snapIntervalMs = 50;
    private double _playbackProgress;
    private double _currentTimeMs;
    private double[]? _lyricMarkers;
    private WaveformData? _waveformData;
    private string? _loadedAudioPath;
    private string[]? _loadedStemPaths;
    private LyricEntryViewModel? _selectedEvent;
    private AudioDeviceInfo? _selectedAudioDevice;
    private int _currentHighlightIndex = -1;
    private bool _isPlaying;
    private HighwayMode _highwayMode = HighwayMode.Yarg;
    private double _highwayPixelsPerSecond = 200;
    private string _lastUndoAction = "";
    private bool _isDirty;
    private double _uiScale = 1.0;

    // A/B loop
    private double _loopStartMs = -1;
    private double _loopEndMs = -1;
    private bool _loopEnabled;
    private string _loopDisplay = "";

    // Smart auto-follow: suppressed while editing
    private bool _isEditingCell;

    private const double PreRollMs = 1000.0;

    private readonly VoiceManager _voiceManager = new();

    // Toast notifications (non-blocking feedback) + busy indicator
    private readonly DispatcherTimer _toastTimer;
    private string _toastText = "";
    private ToastKind _toastKind = ToastKind.Info;
    private bool _isToastVisible;
    private bool _isBusy;
    private string _busyText = "";

    public MainViewModel()
    {
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); IsToastVisible = false; };

        OpenCommand = new RelayCommand(Open);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        SaveCommand = new RelayCommand(Save, () => _service.IsLoaded);
        SaveAsCommand = new RelayCommand(SaveAs, () => _service.IsLoaded);
        AddCommand = new RelayCommand(AddEvent, () => _service.IsLoaded);
        RemoveCommand = new RelayCommand(RemoveEvent, () => SelectedEvent is not null);

        LoadAudioCommand = new RelayCommand(LoadAudio);
        MuteToggleCommand = new RelayCommand(() => IsMuted = !IsMuted);
        SetScale75Command  = new RelayCommand(() => UiScale = 0.75);
        SetScale100Command = new RelayCommand(() => UiScale = 1.00);
        SetScale125Command = new RelayCommand(() => UiScale = 1.25);
        SetScale150Command = new RelayCommand(() => UiScale = 1.50);
        PlayPauseCommand = new RelayCommand(PlayPause, () => _audio.IsLoaded);
        StopAudioCommand = new RelayCommand(StopAudio, () => _audio.IsLoaded);
        SetTimeFromAudioCommand = new RelayCommand(SetTimeFromAudio,
            () => _audio.IsLoaded && SelectedEvent is not null);
        InsertAtAudioTimeCommand = new RelayCommand(InsertAtAudioTime,
            () => _audio.IsLoaded && _service.IsLoaded);
        UndoCommand = new RelayCommand(Undo, () => _undoStack.Count > 0);
        RedoCommand = new RelayCommand(Redo, () => _redoStack.Count > 0);
        SeekToSelectedCommand = new RelayCommand(SeekToSelected,
            () => _audio.IsLoaded && SelectedEvent is not null);
        PlayFromSelectedCommand = new RelayCommand(PlayFromSelected,
            () => _audio.IsLoaded && SelectedEvent is not null);
        DistributeLyricsCommand = new RelayCommand(DistributeLyrics, () => Events.Count > 0);
        ImportLyricsCommand = new RelayCommand(ImportLyrics, () => Events.Count > 0);
        RefreshDevicesCommand = new RelayCommand(RefreshAudioDevices);
        LoopSetACommand = new RelayCommand(LoopSetA, () => _audio.IsLoaded);
        LoopSetBCommand = new RelayCommand(LoopSetB, () => _audio.IsLoaded);
        ToggleLoopCommand = new RelayCommand(ToggleLoop, () => _loopStartMs >= 0 && _loopEndMs > _loopStartMs);

        ToggleVoiceModeCommand = new RelayCommand(ToggleVoiceMode);
        SetActiveVoiceCommand = new RelayCommand<VoiceId>(SetActiveVoice);
        DuplicateVoiceCommand = new RelayCommand(DuplicateMainToHarmony,
            () => Notes.Any(n => n.Voice == VoiceId.Main) && _voiceManager.IsHarmonyMode);
        MergeVoicesCommand = new RelayCommand(MergeAllVoicesToMain,
            () => Notes.Any(n => n.Voice != VoiceId.Main));

        OpenMidiEditorCommand        = new RelayCommand(OpenMidiEditor,       () => _service.IsLoaded);
        OpenInstrumentEditorCommand  = new RelayCommand(OpenInstrumentEditor, () => _service.IsLoaded);

        foreach (var inst in new[] { InstrumentType.Guitar, InstrumentType.Bass,
                                      InstrumentType.Drums,  InstrumentType.Keys })
            InstrumentTracks.Add(new InstrumentTrack(inst));

        PlaybackManager.Instance.Register(this);

        _voiceManager.ModeChanged += OnVoiceModeChanged;
        _voiceManager.ActiveVoiceChanged += OnActiveVoiceChanged;
        _voiceManager.VisibilityChanged += OnVoiceVisibilityChanged;

        _audio.Owner = "vocals";
        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _playbackTimer.Tick += OnPlaybackTick;

        _audio.PlaybackStopped += (_, e) =>
            App.Current.Dispatcher.Invoke(() =>
            {
                IsPlaying = false;
                PlayPauseLabel = "Reproducir";
                _playbackTimer.Stop();
                UpdateAudioTimeDisplay();
                if (e.Exception is not null)
                    Notify($"El audio se detuvo por un error: {e.Exception.Message}. Prueba Audio → Dispositivo de salida.", ToastKind.Error);
                else if (_audio.IsAtEnd)
                    StatusText = "Fin de la canción. Reproducir vuelve a empezar desde el principio.";
            });

        AudioMixer.Changed += () => OnPropertyChanged(nameof(MixerLabel));

        RefreshAudioDevices();

        // Explicit ListCollectionView with live sorting so a time edit re-orders the row
        // without a manual Refresh (which would drop the DataGrid's edit state).
        var view = new ListCollectionView(Events) { Filter = VoiceFilter };
        view.SortDescriptions.Add(new SortDescription(nameof(LyricEntryViewModel.StartMs), ListSortDirection.Ascending));
        view.IsLiveSorting = true;
        view.LiveSortingProperties.Add(nameof(LyricEntryViewModel.StartMs));
        FilteredEvents = view;

        Events.CollectionChanged += (_, _) =>
        {
            RebuildHighwayData();
            OnPropertyChanged(nameof(HasContent));
            OnPropertyChanged(nameof(HasNoContent));
            RefreshCommands();
        };

        LoadSettings();
        LoadRecentSongs();
    }

    // ── Model ─────────────────────────────────────────────────────────

    /// <summary>All sung notes, all voices. Source of truth for vocals.</summary>
    public List<VocalNote> Notes { get; private set; } = [];

    /// <summary>Phrase markers of every voice (the game shows lyrics only inside phrases).</summary>
    public List<VocalPhrase> Phrases { get; private set; } = [];

    /// <summary>Instrument tracks (one per instrument), shared with the instrument editors.</summary>
    public ObservableCollection<InstrumentTrack> InstrumentTracks { get; } = [];

    /// <summary>
    /// Grid rows — one per note. Never bind the DataGrid directly to this; use FilteredEvents.
    /// </summary>
    public ObservableCollection<LyricEntryViewModel> Events { get; } = [];

    public ICollectionView FilteredEvents { get; private set; } = null!;

    /// <summary>True when there are unsaved changes (vocals or instruments).</summary>
    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (_isDirty == value) return;
            _isDirty = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WindowTitle));
        }
    }

    public string LoadedFileName => _service.GetLoadedFilePath() is { } p ? Path.GetFileName(p) : "";

    public string LoadedFolderName => _service.GetLoadedFilePath() is { } p
        ? Path.GetFileName(Path.GetDirectoryName(p) ?? "") : "";

    public string WindowTitle
    {
        get
        {
            var name = _service.GetLoadedFilePath() is { } p
                ? $"{LoadedFolderName}\\{Path.GetFileName(p)}" : "";
            var dirty = _isDirty ? " ●" : "";
            return name.Length > 0
                ? $"{name}{dirty} — {Edition.AppName} v{AppVersion}"
                : $"{Edition.AppName} v{AppVersion} — YARG / Clone Hero";
        }
    }

    private void MarkDirty()
    {
        IsDirty = true;
        RefreshSongParts();
    }

    private bool VoiceFilter(object obj) =>
        obj is LyricEntryViewModel entry && _voiceManager.IsEventVisible(entry.Voice);

    private List<LyricEntryViewModel> GetVisibleEvents()
        => FilteredEvents.Cast<LyricEntryViewModel>().ToList();

    // ── Highway data ──────────────────────────────────────────────────

    private IReadOnlyList<LyricEntryViewModel> _visibleEvents = [];
    public  IReadOnlyList<LyricEntryViewModel>  VisibleEvents
    {
        get => _visibleEvents;
        private set { _visibleEvents = value; OnPropertyChanged(); }
    }

    private List<VocalNote>? _filteredVocalNotes;
    public  List<VocalNote>?  FilteredVocalNotes
    {
        get => _filteredVocalNotes;
        private set { _filteredVocalNotes = value; OnPropertyChanged(); }
    }

    /// <summary>All notes (for bindings that want everything, e.g. the highway in dual mode).</summary>
    public List<VocalNote>? VocalNotes => Notes;

    private void RebuildHighwayData()
    {
        VisibleEvents = Events
            .Where(e => _voiceManager.IsEventVisible(e.Voice))
            .OrderBy(e => e.StartMs)
            .ToList();

        FilteredVocalNotes = Notes
            .Where(n => _voiceManager.IsEventVisible(n.Voice))
            .OrderBy(n => n.StartMs)
            .ToList();
        OnPropertyChanged(nameof(VocalNotes));
    }

    /// <summary>Call after any in-place note mutation (time/text/pitch) so every view refreshes.</summary>
    public void NotifyNotesChanged()
    {
        RebuildLyricMarkers();
        RebuildHighwayData();
        MarkDirty();
    }

    private void RefreshVoiceFilter()
    {
        if (IsEditingCell)
            CommitEditRequested?.Invoke();

        FilteredEvents.Refresh();
        RebuildLyricMarkers();
        RebuildHighwayData();

        if (SelectedEvent is not null && !VoiceFilter(SelectedEvent))
            SelectedEvent = FilteredEvents.Cast<LyricEntryViewModel>().FirstOrDefault();
    }

    public LyricEntryViewModel? SelectedEvent
    {
        get => _selectedEvent;
        set
        {
            _selectedEvent = value;
            OnPropertyChanged();
            (RemoveCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (SetTimeFromAudioCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (PlayFromSelectedCommand as RelayCommand)?.RaiseCanExecuteChanged();

            if (_voiceManager.IsDualMode && value is not null)
                _voiceManager.ActiveVoice = value.Voice;
        }
    }

    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); }
    }

    // ── Feedback: toasts + busy ───────────────────────────────────────

    public string    ToastText      { get => _toastText;      private set { _toastText = value;      OnPropertyChanged(); } }
    public ToastKind ToastKind      { get => _toastKind;      private set { _toastKind = value;      OnPropertyChanged(); } }
    public bool      IsToastVisible { get => _isToastVisible; private set { _isToastVisible = value; OnPropertyChanged(); } }
    public bool      IsBusy         { get => _isBusy;         private set { _isBusy = value;         OnPropertyChanged(); } }
    public string    BusyText       { get => _busyText;       private set { _busyText = value;       OnPropertyChanged(); } }

    /// <summary>Shows a short non-blocking message (also mirrored to the status bar).</summary>
    public void Notify(string message, ToastKind kind = ToastKind.Info)
    {
        StatusText = message;
        ToastText = message;
        ToastKind = kind;
        IsToastVisible = true;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(kind == ToastKind.Error ? 6 : 3.2);
        _toastTimer.Start();
    }

    private void SetBusy(bool busy, string text = "")
    {
        IsBusy = busy;
        BusyText = text;
    }

    public void SetBusyPublic(bool busy, string text = "") => SetBusy(busy, text);

    public ICommand OpenCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand SaveAsCommand { get; }
    public ICommand AddCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand LoadAudioCommand { get; }
    public ICommand PlayPauseCommand { get; }
    public ICommand StopAudioCommand { get; }
    public ICommand SetTimeFromAudioCommand { get; }
    public ICommand InsertAtAudioTimeCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand SeekToSelectedCommand { get; }
    public ICommand PlayFromSelectedCommand { get; }
    public ICommand DistributeLyricsCommand { get; }
    public ICommand ImportLyricsCommand { get; }
    public ICommand RefreshDevicesCommand { get; }
    public ICommand LoopSetACommand { get; }
    public ICommand LoopSetBCommand { get; }
    public ICommand ToggleLoopCommand { get; }
    public ICommand ToggleVoiceModeCommand { get; }
    public ICommand SetActiveVoiceCommand { get; }
    public ICommand DuplicateVoiceCommand { get; }
    public ICommand MergeVoicesCommand { get; }
    public ICommand OpenMidiEditorCommand       { get; }
    public ICommand OpenInstrumentEditorCommand { get; }

    /// <summary>Primary audio path (single file, or the first stem). Null when no audio.</summary>
    public string? LoadedAudioPath => _loadedAudioPath;

    /// <summary>All loaded stems (or the single file). Secondary editors load the same set.</summary>
    public string[] LoadedAudioPaths => _loadedStemPaths ?? (_loadedAudioPath is null ? [] : [_loadedAudioPath]);

    public double AudioDurationMs => _audio.TotalTime.TotalMilliseconds;

    public VoiceManager VoiceManager => _voiceManager;

    public bool HasContent   => _service.IsLoaded;
    public bool HasNoContent => !_service.IsLoaded;

    /// <summary>Tempo info for the editors' beat grid.</summary>
    public double InitialBpm => _service.GetInitialBpm();
    public int InitialBeatsPerBar => _service.GetInitialBeatsPerBar();

    /// <summary>Tempo/time-signature aware grid built from the loaded MIDI (fixed 120 BPM when none).</summary>
    public TempoGrid BuildTempoGrid()
    {
        double total = AudioDurationMs > 0 ? AudioDurationMs
            : Math.Max(Notes.Select(n => n.EndMs).DefaultIfEmpty(0).Max(),
                       InstrumentTracks.SelectMany(t => t.NotesByDifficulty.Values.SelectMany(c => c)).Select(n => n.EndMs).DefaultIfEmpty(0).Max()) + 10_000;
        var map = _service.GetTempoMap();
        return map is null ? TempoGrid.Fixed(120, 4, total) : TempoGrid.FromTempoMap(map, total);
    }

    public event Action<PianoRollViewModel>?        OpenMidiEditorRequested;
    public event Action<InstrumentEditorViewModel>? OpenInstrumentEditorRequested;

    public ObservableCollection<AudioDeviceInfo> AudioDevices { get; } = [];

    public AudioDeviceInfo? SelectedAudioDevice
    {
        get => _selectedAudioDevice;
        set
        {
            if (_selectedAudioDevice == value) return;
            _selectedAudioDevice = value;
            _audio.SelectedDeviceId = value?.Id;
            OnPropertyChanged();

            if (_audio.IsLoaded)
            {
                _playbackTimer.Stop();
                IsPlaying = false;
                PlayPauseLabel = "Reproducir";
                try
                {
                    _audio.ReloadOnCurrentDevice();
                    CurrentTimeMs = _audio.CurrentTime.TotalMilliseconds;
                    var total = _audio.TotalTime.TotalMilliseconds;
                    PlaybackProgress = total > 0 ? CurrentTimeMs / total : 0;
                    UpdateAudioTimeDisplay();
                    StatusText = $"Salida: {value?.Name ?? "Default"} — pulsa Play para continuar.";
                }
                catch (Exception ex)
                {
                    StatusText = $"No se pudo cambiar de dispositivo: {ex.Message}";
                }
            }
        }
    }

    public string AudioTimeDisplay { get => _audioTimeDisplay; set { _audioTimeDisplay = value; OnPropertyChanged(); } }
    public string PlayPauseLabel   { get => _playPauseLabel;   set { _playPauseLabel = value;   OnPropertyChanged(); } }
    public bool   AutoFollow       { get => _autoFollow;       set { _autoFollow = value;       OnPropertyChanged(); } }
    public int    SnapIntervalMs   { get => _snapIntervalMs;   set { _snapIntervalMs = Math.Clamp(value, 1, 5000); OnPropertyChanged(); } }
    public double PlaybackProgress { get => _playbackProgress; set { _playbackProgress = value; OnPropertyChanged(); } }
    public double CurrentTimeMs    { get => _currentTimeMs;    set { _currentTimeMs = value;    OnPropertyChanged(); } }
    public WaveformData? WaveformData { get => _waveformData; set { _waveformData = value; OnPropertyChanged(); } }
    public double[]? LyricMarkers  { get => _lyricMarkers;     set { _lyricMarkers = value;     OnPropertyChanged(); } }
    public bool   IsPlaying        { get => _isPlaying;        set { _isPlaying = value;        OnPropertyChanged(); OnPropertyChanged(nameof(PlayIcon)); } }

    // ── Master volume + mute ──────────────────────────────────────────

    public ICommand MuteToggleCommand { get; }

    public double MasterVolume
    {
        get => _audio.Volume;
        set
        {
            _audio.Volume = (float)value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MuteIcon));
            SaveSettings();
        }
    }

    public bool IsMuted
    {
        get => _audio.IsMuted;
        set { _audio.IsMuted = value; OnPropertyChanged(); OnPropertyChanged(nameof(MuteIcon)); }
    }

    /// <summary>Segoe MDL2 glyphs for the toolbar.</summary>
    public string MuteIcon => _audio.IsMuted ? "" : "";
    public string PlayIcon => _isPlaying ? "" : "";

    // ── UI Scale ──────────────────────────────────────────────────────

    public double UiScale
    {
        get => _uiScale;
        set
        {
            _uiScale = Math.Clamp(value, 0.5, 2.0);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsScale75));
            OnPropertyChanged(nameof(IsScale100));
            OnPropertyChanged(nameof(IsScale125));
            OnPropertyChanged(nameof(IsScale150));
            SaveSettings();
        }
    }

    public bool IsScale75  => Math.Abs(_uiScale - 0.75) < 0.01;
    public bool IsScale100 => Math.Abs(_uiScale - 1.00) < 0.01;
    public bool IsScale125 => Math.Abs(_uiScale - 1.25) < 0.01;
    public bool IsScale150 => Math.Abs(_uiScale - 1.50) < 0.01;

    public ICommand SetScale75Command  { get; }
    public ICommand SetScale100Command { get; }
    public ICommand SetScale125Command { get; }
    public ICommand SetScale150Command { get; }

    // ── Settings persistence ──────────────────────────────────────────

    private static string SettingsPath => AppPaths.SettingsFile;

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            using var stream = File.OpenRead(SettingsPath);
            var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("Volume", out var v))
                MasterVolume = Math.Clamp(v.GetDouble(), 0.0, 1.0);
            if (doc.RootElement.TryGetProperty("HighwayMode", out var hm) && hm.ValueKind == JsonValueKind.Number)
                _highwayMode = hm.GetInt32() == 0 ? HighwayMode.Raw : HighwayMode.Yarg;
            if (doc.RootElement.TryGetProperty("HighwayZoom", out var hz) && hz.ValueKind == JsonValueKind.Number)
                _highwayPixelsPerSecond = Math.Clamp(hz.GetDouble(), HighwayZoomMin, HighwayZoomMax);
            if (doc.RootElement.TryGetProperty("UiScale", out var s))
            {
                _uiScale = Math.Clamp(s.GetDouble(), 0.5, 2.0);
                OnPropertyChanged(nameof(UiScale));
                OnPropertyChanged(nameof(IsScale75));
                OnPropertyChanged(nameof(IsScale100));
                OnPropertyChanged(nameof(IsScale125));
                OnPropertyChanged(nameof(IsScale150));
            }
        }
        catch { /* corrupt or missing — keep defaults */ }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath,
                JsonSerializer.Serialize(AppSettings.Merge(new Dictionary<string, object?>
                {
                    ["Volume"] = MasterVolume, ["UiScale"] = _uiScale,
                    ["HighwayMode"] = (int)_highwayMode, ["HighwayZoom"] = _highwayPixelsPerSecond,
                })));
        }
        catch { /* best-effort */ }
    }

    public HighwayMode HighwayMode { get => _highwayMode; set { _highwayMode = value; OnPropertyChanged(); SaveSettings(); } }

    /// <summary>Zoom of the main highway (pixels per second of song).</summary>
    public double HighwayPixelsPerSecond
    {
        get => _highwayPixelsPerSecond;
        set
        {
            value = Math.Clamp(value, HighwayZoomMin, HighwayZoomMax);
            if (Math.Abs(value - _highwayPixelsPerSecond) < 0.01) return;
            _highwayPixelsPerSecond = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HighwayZoomLabel));
        }
    }
    public const double HighwayZoomMin = 40, HighwayZoomMax = 1200, HighwayZoomDefault = 200;
    public string HighwayZoomLabel => $"{_highwayPixelsPerSecond / HighwayZoomDefault * 100:0} %";
    public void HighwayZoomIn()  { HighwayPixelsPerSecond *= 1.25; SaveSettings(); }
    public void HighwayZoomOut() { HighwayPixelsPerSecond /= 1.25; SaveSettings(); }
    public void HighwayZoomReset() { HighwayPixelsPerSecond = HighwayZoomDefault; SaveSettings(); }

    /// <summary>Tempo map of the loaded song (null before a file is loaded).</summary>
    public Melanchall.DryWetMidi.Interaction.TempoMap? SongTempoMap => _service.GetTempoMap();
    public string LastUndoAction   { get => _lastUndoAction; set { _lastUndoAction = value; OnPropertyChanged(); } }
    public string LoopDisplay      { get => _loopDisplay;    set { _loopDisplay = value;    OnPropertyChanged(); } }
    public bool   LoopEnabled      { get => _loopEnabled;    set { _loopEnabled = value;    OnPropertyChanged(); } }
    public bool   IsEditingCell    { get => _isEditingCell;  set { _isEditingCell = value;  OnPropertyChanged(); } }

    public string AppVersion { get; } =
        typeof(MainViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    public KaraokeViewModel Karaoke { get; } = new();

    public event Action<object>? ScrollIntoViewRequested;
    public event Action? CommitEditRequested;

    // ── Open / load ───────────────────────────────────────────────────

    private void Open()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Charts y audio (*.mid;*.midi;*.chart;*.ogg;*.mp3;*.opus;*.wav)|*.mid;*.midi;*.chart;*.ogg;*.mp3;*.opus;*.wav|MIDI (*.mid;*.midi)|*.mid;*.midi|Clone Hero .chart (*.chart)|*.chart|Audio (*.ogg;*.mp3;*.opus;*.wav)|*.ogg;*.mp3;*.opus;*.wav|All files (*.*)|*.*",
            Title = "Abrir archivo MIDI, .chart o audio (empezar desde cero)"
        };
        if (dialog.ShowDialog() != true) return;
        LoadMidiFile(dialog.FileName);
    }

    // ── a song from nothing but audio ─────────────────────────────────

    /// <summary>
    /// Asked when a folder (or an audio file) has no chart: show the "start from scratch" dialog and
    /// return the created project, or null when the user declined.
    /// </summary>
    public Func<string, IReadOnlyList<string>, SongProject.Result?>? NewProjectRequested { get; set; }

    /// <summary>An audio file was opened: part of a song folder → load the folder; alone → offer a new project.</summary>
    public void OpenAudio(string audioPath)
    {
        var folder = Path.GetDirectoryName(audioPath);
        if (folder is null) return;
        if (SongProject.HasChart(folder)) { LoadFolder(folder); return; }
        OfferNewProject(folder, [audioPath, .. SongProject.AudioFiles(folder).Where(f => !f.Equals(audioPath, StringComparison.OrdinalIgnoreCase))]);
    }

    private void OfferNewProject(string folder, IReadOnlyList<string> audio)
    {
        if (NewProjectRequested is null)
        {
            Notify("No hay ningún .mid ni .chart en la carpeta seleccionada.", ToastKind.Error);
            return;
        }
        var result = NewProjectRequested(folder, audio);
        if (result is null) return;
        Notify($"Proyecto nuevo: notes.mid y song.ini creados en {result.Folder}.", ToastKind.Success);
        LoadFolder(result.Folder);
        if (result.UltraStarPath is { } karaoke) ImportUltraStarFile(karaoke);
    }

    public event Action? ProjectSettingsRequested;
    public ICommand ProjectSettingsCommand => _projectSettingsCommand ??= new RelayCommand(
        () => ProjectSettingsRequested?.Invoke(), () => _service.IsLoaded);
    private RelayCommand? _projectSettingsCommand;

    public event Action? AppSettingsRequested;
    public ICommand AppSettingsCommand => _appSettingsCommand ??= new RelayCommand(() => AppSettingsRequested?.Invoke());
    private RelayCommand? _appSettingsCommand;

    /// <summary>
    /// Writes notes.mid next to a notes.chart (never overwrites an existing notes.mid) and
    /// returns its path, or null after telling the user why it failed.
    /// </summary>
    public string? ConvertChart(string chartPath)
    {
        try
        {
            var midi = ChartToMidi.EnsureMidiFor(chartPath, out var report);
            if (midi is null) return null;
            if (report is null)
            {
                Notify($"Ya existe notes.mid junto a {Path.GetFileName(chartPath)}: se abre ese.", ToastKind.Info);
                return midi;
            }
            var parts = new List<string>();
            if (report.Tracks.Count > 0) parts.Add(string.Join(", ", report.Tracks.Select(t => t.Replace("PART ", ""))));
            if (report.LyricCount > 0) parts.Add($"{report.LyricCount} sílabas de letra (sin tono)");
            if (report.Skipped.Count > 0) parts.Add("omitido: " + string.Join(", ", report.Skipped));
            var msg = $"{Path.GetFileName(chartPath)} convertido a notes.mid" + (parts.Count > 0 ? " — " + string.Join(" · ", parts) : "") + ".";
            if (Math.Abs(report.OffsetSeconds) > 0.0005)
                msg += $" El .chart tenía Offset = {report.OffsetSeconds:0.###} s: pon delay = {Math.Round(report.OffsetSeconds * 1000)} en song.ini.";
            Notify(msg, ToastKind.Success);
            AppLog.Write($"chart→mid: {chartPath} → {midi}");
            return midi;
        }
        catch (Exception ex)
        {
            Notify($"No se pudo convertir el .chart: {ex.Message}", ToastKind.Error);
            AppLog.Error("chart→mid", ex);
            return null;
        }
    }

    public bool LoadMidiFile(string filePath) => LoadMidiFile(filePath, remember: true);

    /// <summary><paramref name="remember"/> false: not added to the recent songs (a batch's work copy).</summary>
    public bool LoadMidiFile(string filePath, bool remember)
    {
        // another song replaces this one: its unsaved changes are asked about first (once)
        if (remember && !_dirtyConfirmed && !ConfirmDiscardChanges()) return false;
        _dirtyConfirmed = false;
        if (remember) AppSettings.AddRecent(filePath);
        if (SongProject.IsAudioFile(filePath)) { OpenAudio(filePath); return _service.IsLoaded; }
        if (ChartFile.IsChartFile(filePath))
        {
            var converted = ConvertChart(filePath);
            if (converted is null) return false;
            filePath = converted;
        }
        try
        {
            MoveOldSongData(filePath);
            _service.Load(filePath);

            // Vocals: notes are the model; orphan lyric events (text without a note)
            // become notes so nothing the file contained is lost.
            var notes = _service.GetAllVoiceVocalNotes();
            AdoptOrphanLyrics(notes, _service.GetAllVoiceLyricEvents());
            Notes = notes.OrderBy(n => n.StartMs).ToList();
            Phrases = _service.GetPhrases();
            Overdrive = _service.GetOverdrive();
            _overdriveDirty = false;
            OnPropertyChanged(nameof(Overdrive));
            OnPropertyChanged(nameof(Phrases));

            // Instruments
            InstrumentMidiParser.PopulateTracks(_service.File!, InstrumentTracks);
            LoadSections();

            _deletedVoices.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            RebuildEvents();
            _voiceManager.RefreshVoiceData(Events);

            if (_service.HasHarmonyTracks && !_voiceManager.IsHarmonyMode)
                _voiceManager.Mode = VoiceMode.Harmony;

            int mainCount = Notes.Count(n => n.Voice == VoiceId.Main);
            int harmCount = Notes.Count - mainCount;
            int instCount = InstrumentTracks.Sum(t => t.NotesByDifficulty.Values.Sum(c => c.Count));

            StatusText = $"Cargado {Path.GetFileName(filePath)} — {mainCount} notas vocales";
            if (harmCount > 0) StatusText += $" + {harmCount} de armonías";
            if (instCount > 0) StatusText += $", {instCount} notas de instrumentos";
            StatusText += ".";
            if (Notes.Count == 0)
                StatusText += " (Sin pista vocal: se creará PART VOCALS al guardar.)";

            IsDirty = false;
            OnPropertyChanged(nameof(WindowTitle));
            OnPropertyChanged(nameof(HasContent));
            OnPropertyChanged(nameof(HasNoContent));
            RebuildLyricMarkers();
            RebuildHighwayData();
            RefreshSongInfo();
            RefreshCommands();
            RefreshUndoRedoCommands();
            return true;
        }
        catch (Exception ex)
        {
            Notify($"No se pudo abrir el MIDI: {ex.Message}", ToastKind.Error);
            return false;
        }
    }

    /// <summary>
    /// Clone Hero charts may have lyric text events with no sung notes at all (vocals are
    /// display-only there). For such voices every lyric becomes a short note so it can be
    /// edited and saved (still valid for CH, and now playable in YARG). Voices that do have
    /// notes keep their stray text events ("+", etc.) untouched in the file.
    /// </summary>
    private static void AdoptOrphanLyrics(List<VocalNote> notes, List<LyricEntry> lyrics)
    {
        foreach (var voice in lyrics.Select(l => l.Voice).Distinct())
        {
            if (notes.Any(n => n.Voice == voice)) continue;

            var texts = lyrics.Where(l => l.Voice == voice && l.Text.Trim() != "+")
                              .OrderBy(l => l.AbsoluteTime).ToList();
            for (int i = 0; i < texts.Count; i++)
            {
                if (!LyricEntryViewModel.TryParseMs(texts[i].FormattedTime, out var ms)) continue;
                double dur = DefaultNewNoteMs;
                if (i + 1 < texts.Count && LyricEntryViewModel.TryParseMs(texts[i + 1].FormattedTime, out var next))
                    dur = Math.Clamp(next - ms, 20, DefaultNewNoteMs);
                notes.Add(new VocalNote
                {
                    StartMs = ms, EndMs = ms + dur, MidiPitch = 60,
                    Text = texts[i].Text, Voice = voice,
                });
            }
        }
    }

    /// <summary>Rebuilds the grid rows from <see cref="Notes"/> (1:1).</summary>
    private void RebuildEvents()
    {
        var selectedNote = SelectedEvent?.Note;
        Events.Clear();
        foreach (var n in Notes.OrderBy(n => n.StartMs))
            Events.Add(new LyricEntryViewModel(n));
        _voiceManager.RefreshVoiceData(Events);
        SelectedEvent = Events.FirstOrDefault(e => ReferenceEquals(e.Note, selectedNote))
                        ?? GetVisibleEvents().FirstOrDefault();
    }

    private void OpenFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Selecciona la carpeta de la canción" };
        if (dialog.ShowDialog() != true) return;
        LoadFolder(dialog.FolderName);
    }

    public void LoadFolder(string folder)
    {
        var midFiles = Directory.GetFiles(folder, "*.mid")
            .Concat(Directory.GetFiles(folder, "*.midi"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => Path.GetFileName(f).Equals("notes.mid", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToArray();

        if (midFiles.Length == 0)
        {
            // Clone Hero .chart songs: convert to notes.mid first (the .chart itself is left untouched)
            var chart = Directory.GetFiles(folder, "*.chart").FirstOrDefault();
            if (chart is null)
            {
                // only audio: start the song from scratch (notes.mid + song.ini next to it)
                var audio = SongProject.AudioFiles(folder);
                if (audio.Count > 0) OfferNewProject(folder, audio);
                else Notify("No hay ningún .mid, .chart ni audio en la carpeta seleccionada.", ToastKind.Error);
                return;
            }
            var converted = ConvertChart(chart);
            if (converted is null) return;
            midFiles = [converted];
        }

        var midFile = midFiles[0];
        if (!LoadMidiFile(midFile)) return;

        // .opus stems (YARG-only): offer to convert them to .ogg, then load the audio again
        var opus = OpusConverter.FindPending(folder);
        if (opus.Count > 0 && ConvertOpusRequested is not null)
            _ = ConvertOpusAndReloadAsync(folder, opus);

        LoadFolderAudio(folder);
    }

    /// <summary>Asked by <see cref="LoadFolder"/> when the song has .opus stems: show the dialog and convert; returns true when converted.</summary>
    public Func<string, IReadOnlyList<string>, Task<bool>>? ConvertOpusRequested { get; set; }

    private async Task ConvertOpusAndReloadAsync(string folder, List<string> opus)
    {
        try
        {
            if (await ConvertOpusRequested!(folder, opus))
            {
                LoadFolderAudio(folder);
                // a project started from a lone .opus had no readable length yet
                try
                {
                    var ini = SongIni.TryLoad(folder);
                    if (ini is not null && ini.GetInt("song_length", 0) <= 0 && SongExporter.SongLengthMs(folder) is { } len)
                    {
                        ini.Set("song_length", len.ToString());
                        ini.Save(Path.Combine(folder, "song.ini"));
                    }
                }
                catch (Exception ex) { AppLog.Error("song_length after opus", ex); }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("opus convert", ex);
            Notify("No se pudo convertir el audio .opus: " + ex.Message, ToastKind.Error);
        }
    }

    /// <summary>Loads the audio of a song folder (stems, else song.ogg / any audio file).</summary>
    public void LoadFolderAudio(string folder)
    {
        var loadStatus = StatusText;
        var stems = StemNames.DiscoverStems(folder);
        if (stems.Count > 1)
        {
            LoadAudioStems([.. stems]);
        }
        else if (stems.Count == 1)
        {
            LoadAudioFile(stems[0]);
        }
        else
        {
            var fallback = StemNames.FindSongFallback(folder)
                ?? new[] { "*.ogg", "*.mp3", "*.wav" }
                    .SelectMany(ext => Directory.GetFiles(folder, ext))
                    .FirstOrDefault();
            if (fallback is not null) LoadAudioFile(fallback);
            else Notify(loadStatus + " Sin audio en la carpeta.", ToastKind.Info);
        }
    }

    // ── Save ──────────────────────────────────────────────────────────

    private void Save()
    {
        try
        {
            SaveTo(null);
            Notify($"Guardado {LoadedFileName}  ·  copia de seguridad en {LoadedFileName}.bak", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Notify($"No se pudo guardar: {ex.Message}", ToastKind.Error);
        }
    }

    private void SaveAs()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "MIDI files (*.mid)|*.mid|All files (*.*)|*.*",
            Title = "Guardar MIDI como",
            FileName = Path.GetFileName(_service.GetLoadedFilePath() ?? "notes.mid")
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            SaveTo(dialog.FileName);
            Notify($"Guardado en {Path.GetFileName(dialog.FileName)}", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Notify($"No se pudo guardar: {ex.Message}", ToastKind.Error);
        }
    }

    /// <summary>Single save path for everything: vocals + instruments → same MidiFile → disk.</summary>
    public void SaveTo(string? outputPath)
    {
        CommitEditRequested?.Invoke();
        EnsurePhraseCoverage();
        _service.ApplyVocals(Notes, Phrases, _deletedVoices, _overdriveDirty ? Overdrive : null);
        InstrumentMidiParser.ApplyTracks(_service.File!, InstrumentTracks);
        _service.Write(outputPath);
        if ((outputPath ?? LoadedFilePath) is { } written) SongVersions.Snapshot(written);
        _deletedVoices.Clear();
        IsDirty = false;
        OnPropertyChanged(nameof(WindowTitle));
    }

    /// <summary>
    /// Writes the current chart (all edits applied) to another path for an export; the open
    /// file and the dirty flag are left as they are.
    /// </summary>
    public void ExportMidiTo(string outputPath)
    {
        CommitEditRequested?.Invoke();
        EnsurePhraseCoverage();
        _service.ApplyVocals(Notes, Phrases, _deletedVoices, _overdriveDirty ? Overdrive : null);
        InstrumentMidiParser.ApplyTracks(_service.File!, InstrumentTracks);
        _service.WriteCopy(outputPath);
    }

    // ── Star power / solos / drum fills for every part ─────────────────

    public ICommand AutoStarPowerCommand => _autoStarPowerCommand ??= new RelayCommand(
        () => AutoStarPower(), () => _service.IsLoaded);
    private RelayCommand? _autoStarPowerCommand;

    /// <summary>
    /// Plans star power on every part that has notes (vocals: whole lyric phrases; instruments:
    /// the busiest 4 bars every 20–30 s), solo sections on the guitar and activation fills on
    /// the drums. Replaces what those parts had. Undoable for the vocals; instrument phrases are
    /// replaced in place (Ctrl+Z in the instrument editor).
    /// Solos are never guessed: <paramref name="guitarSolos"/> = the spans typed by the user (null = keep
    /// the solos the track already has).
    /// </summary>
    public string AutoStarPower(bool vocals = true, bool instruments = true, IReadOnlyCollection<InstrumentType>? only = null,
                                IReadOnlyList<StarPowerPlanner.Span>? guitarSolos = null)
    {
        var grid = BuildTempoGrid();
        double end = grid.TotalMs;
        var parts = new List<string>();
        if (vocals && Notes.Any(n => n.Voice == VoiceId.Main))
        {
            PushUndo("Star Power de voces");
            var spans = StarPowerPlanner.PlanVocalOverdrive(Phrases.Where(p => p.Voice == VoiceId.Main).ToList(),
                                                            Notes.Where(n => n.Voice == VoiceId.Main).ToList(), end);
            Overdrive = spans.Select(s => new VocalPhrase { Voice = VoiceId.Main, Pitch = MidiLyricService.OverdrivePitch, StartMs = s.StartMs, EndMs = s.EndMs }).ToList();
            _overdriveDirty = true;
            OnPropertyChanged(nameof(Overdrive));
            parts.Add($"voces {spans.Count}");
        }
        if (instruments)
            foreach (var track in InstrumentTracks)
            {
                if (only is not null && !only.Contains(track.Instrument)) continue;
                var expert = track.NotesByDifficulty[Difficulty.Expert];
                if (expert.Count == 0) continue;
                var notes = expert.Select(n => (n.StartMs, n.EndMs)).ToList();
                var existing = track.PhrasesOf(PhraseKind.Solo).Select(p => new StarPowerPlanner.Span(p.StartMs, p.EndMs)).ToList();
                List<StarPowerPlanner.Span> solos =
                    track.Instrument == InstrumentType.Guitar && guitarSolos is not null ? StarPowerPlanner.FitToNotes(guitarSolos, notes)
                    : existing;
                var sp = StarPowerPlanner.PlanStarPower(notes, grid, end, solos);
                StarPowerPlanner.Apply(track, PhraseKind.Solo, solos);
                StarPowerPlanner.Apply(track, PhraseKind.StarPower, sp);
                if (track.Instrument == InstrumentType.Drums)
                    StarPowerPlanner.Apply(track, PhraseKind.DrumFill, StarPowerPlanner.PlanDrumFills(notes, grid, end, sp));
                parts.Add($"{track.Name} {sp.Count}" + (solos.Count > 0 ? $" (+{solos.Count} solos)" : "") +
                          (track.Instrument == InstrumentType.Drums ? $" ({track.PhrasesOf(PhraseKind.DrumFill).Count()} fills)" : ""));
            }
        MarkDirty();
        var msg = parts.Count == 0 ? "No hay ninguna pista con notas." : "Star Power: " + string.Join(" · ", parts) + ".";
        Notify(msg, parts.Count == 0 ? ToastKind.Info : ToastKind.Success);
        return msg;
    }

    /// <summary>Replaces the solo sections of an instrument with hand-typed spans (snapped to its notes).</summary>
    public int SetSolos(InstrumentType instrument, IReadOnlyList<StarPowerPlanner.Span> spans)
    {
        var track = InstrumentTracks.FirstOrDefault(t => t.Instrument == instrument);
        if (track is null) return 0;
        var notes = track.NotesByDifficulty[Difficulty.Expert].Select(n => (n.StartMs, n.EndMs)).ToList();
        var solos = StarPowerPlanner.FitToNotes(spans, notes);
        StarPowerPlanner.Apply(track, PhraseKind.Solo, solos);
        MarkDirty();
        return solos.Count;
    }

    /// <summary>Replaces the vocal star power phrases (undoable).</summary>
    public void SetOverdrive(IEnumerable<VocalPhrase> phrases)
    {
        PushUndo("Star Power de voces");
        Overdrive = phrases.Select(p => p.Clone()).ToList();
        _overdriveDirty = true;
        OnPropertyChanged(nameof(Overdrive));
        MarkDirty();
    }

    // ── Lipsync for YARG (yarg-lipsync with Spanish pronunciation) ───────

    public ICommand GenerateLipsyncCommand => _generateLipsyncCommand ??= new RelayCommand(
        () => _ = GenerateLipsyncAsync("auto"), CanGenerateLipsync);
    public ICommand GenerateLipsyncEsCommand => _generateLipsyncEsCommand ??= new RelayCommand(
        () => _ = GenerateLipsyncAsync("es"), CanGenerateLipsync);
    public ICommand GenerateLipsyncEnCommand => _generateLipsyncEnCommand ??= new RelayCommand(
        () => _ = GenerateLipsyncAsync("en"), CanGenerateLipsync);
    private RelayCommand? _generateLipsyncCommand, _generateLipsyncEsCommand, _generateLipsyncEnCommand;
    private bool CanGenerateLipsync() => _service.IsLoaded && !_lipsyncRunning;
    private void RaiseLipsyncCommands()
    {
        _generateLipsyncCommand?.RaiseCanExecuteChanged();
        _generateLipsyncEsCommand?.RaiseCanExecuteChanged();
        _generateLipsyncEnCommand?.RaiseCanExecuteChanged();
    }
    private bool _lipsyncRunning;

    /// <summary>
    /// Writes generated-lipsync.milo_xbox into the song's folder from the current chart (unsaved edits included),
    /// so the singer in YARG mouths the lyrics. A folder with lipsync of its own is left alone; an earlier
    /// generated file is replaced.
    /// </summary>
    public async Task GenerateLipsyncAsync(string language = "auto")
    {
        var folder = LoadedFilePath is { } p ? Path.GetDirectoryName(p) : null;
        if (folder is null || !Directory.Exists(folder)) { Notify("Guarda la canción en una carpeta primero.", ToastKind.Error); return; }
        if (!Notes.Any(n => n.Voice == VoiceId.Main) && !Notes.Any(n => n.Voice == VoiceId.Harmony1))
        {
            Notify("La canción no tiene notas de voz: no hay lipsync que generar.", ToastKind.Error);
            return;
        }
        if (Services.VocalAi.LipsyncRunner.OwnLipsyncFile(folder) is { } own)
        {
            Notify($"La canción ya tiene lipsync propio ({own}): no se toca.", ToastKind.Info);
            return;
        }
        if (!Services.VocalAi.LipsyncRunner.IsAvailable)
        {
            Notify("El lipsync usa el motor de IA: instálalo desde IA → Generar la voz con IA.", ToastKind.Error);
            return;
        }
        var temp = Path.Combine(Path.GetTempPath(), $"mle-lipsync-{Guid.NewGuid():N}.mid");
        _lipsyncRunning = true;
        RaiseLipsyncCommands();
        try
        {
            StatusText = "Generando el lipsync para YARG…";
            ExportMidiTo(temp);
            var r = await Services.VocalAi.LipsyncRunner.RunAsync(folder, temp, language);
            Notify(r.Describe(), r.Written ? ToastKind.Success : r.Status == "error" ? ToastKind.Error : ToastKind.Info);
        }
        catch (Exception ex)
        {
            AppLog.Error("lipsync", ex);
            Notify("No se pudo generar el lipsync: " + ex.Message, ToastKind.Error);
        }
        finally
        {
            try { File.Delete(temp); } catch { /* temp */ }
            _lipsyncRunning = false;
            RaiseLipsyncCommands();
        }
    }

    public event Action? ExportSongRequested;

    public ICommand ExportSongCommand => _exportSongCommand ??= new RelayCommand(
        () => ExportSongRequested?.Invoke(), () => _service.IsLoaded);
    private RelayCommand? _exportSongCommand;

    /// <summary>Called by the view before closing. Returns false to cancel the close.</summary>
    public bool ConfirmDiscardChanges()
    {
        if (!IsDirty) return true;
        var r = MessageBox.Show(
            "Hay cambios sin guardar en la canción abierta. ¿Quieres guardarlos antes de continuar?",
            "Cambios sin guardar", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        if (r == MessageBoxResult.Cancel) return false;
        if (r == MessageBoxResult.Yes)
        {
            try { SaveTo(null); }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Error al guardar", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }
        return true;
    }

    // ── Add / remove ──────────────────────────────────────────────────

    private VoiceId EditVoice => _voiceManager.IsHarmonyMode ? _voiceManager.ActiveVoice : VoiceId.Main;

    private void AddEvent()
    {
        PushUndo("Añadir nota");

        double start = 0, dur = DefaultNewNoteMs;
        int pitch = 60;
        if (SelectedEvent is { } sel)
        {
            start = sel.EndMs;
            pitch = sel.Pitch;
            var next = GetVisibleEvents().Where(e => e.StartMs > sel.StartMs).MinBy(e => e.StartMs);
            if (next is not null && next.StartMs - start > 20)
                dur = Math.Min(dur, next.StartMs - start);
        }
        else if (Notes.Count > 0)
        {
            start = Notes.Max(n => n.EndMs);
        }

        var note = new VocalNote { StartMs = start, EndMs = start + dur, MidiPitch = pitch, Voice = EditVoice };
        InsertNote(note);
        StatusText = $"Nota nueva en {MidiLyricService.FormatMs(start)} ({VoiceConfig.GetShortLabel(note.Voice)}). Escribe la sílaba.";
    }

    private void InsertNote(VocalNote note)
    {
        Notes.Add(note);
        var vm = new LyricEntryViewModel(note);
        Events.Add(vm);
        _voiceManager.RefreshVoiceData(Events);
        SelectedEvent = vm;
        ScrollIntoViewRequested?.Invoke(vm);
        NotifyNotesChanged();
        RefreshVoiceCommands();
    }

    private void RemoveEvent()
    {
        if (SelectedEvent is null) return;
        PushUndo("Eliminar nota");

        var visible = GetVisibleEvents();
        int idx = visible.IndexOf(SelectedEvent);

        Notes.Remove(SelectedEvent.Note);
        Events.Remove(SelectedEvent);
        _voiceManager.RefreshVoiceData(Events);

        visible = GetVisibleEvents();
        SelectedEvent = visible.Count > 0 ? visible[Math.Clamp(idx, 0, visible.Count - 1)] : null;
        NotifyNotesChanged();
        RefreshVoiceCommands();
        StatusText = "Nota eliminada.";
    }

    private void InsertAtAudioTime()
    {
        if (!_audio.IsLoaded) return;
        PushUndo("Insertar en tiempo de audio");

        double ms = _audio.CurrentTime.TotalMilliseconds;
        var prev = Notes.Where(n => n.Voice == EditVoice && n.StartMs <= ms).MaxBy(n => n.StartMs);
        var next = Notes.Where(n => n.Voice == EditVoice && n.StartMs > ms).MinBy(n => n.StartMs);
        double dur = next is not null ? Math.Clamp(next.StartMs - ms, 20, DefaultNewNoteMs) : DefaultNewNoteMs;

        var note = new VocalNote
        {
            StartMs = ms, EndMs = ms + dur,
            MidiPitch = prev?.MidiPitch ?? next?.MidiPitch ?? 60,
            Voice = EditVoice,
        };
        InsertNote(note);
        StatusText = $"Nota insertada en {MidiLyricService.FormatMs(ms)} ({VoiceConfig.GetShortLabel(note.Voice)}).";
    }

    // ── Audio ─────────────────────────────────────────────────────────

    private void LoadAudio()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Audio files (*.mp3;*.wav;*.ogg)|*.mp3;*.wav;*.ogg|All files (*.*)|*.*",
            Title = "Cargar audio"
        };
        if (dialog.ShowDialog() != true) return;
        LoadAudioFile(dialog.FileName);
    }

    public void LoadAudioFromPath(string filePath) => LoadAudioFile(filePath);

    private void LoadAudioFile(string filePath)
    {
        try
        {
            _loadedAudioPath = filePath;
            _loadedStemPaths = null;
            AudioMixer.Configure([Path.GetFileNameWithoutExtension(filePath)]);
            _audio.Load(filePath);
            StatusText = $"Audio: {Path.GetFileName(filePath)}. Generando forma de onda…";
            RefreshAudioCommands();
            UpdateAudioTimeDisplay();
            CurrentTimeMs = 0; PlaybackProgress = 0;
            GenerateWaveform(filePath, $"Audio: {Path.GetFileName(filePath)}");
        }
        catch (Exception ex)
        {
            Notify($"No se pudo cargar el audio: {ex.Message}", ToastKind.Error);
        }
    }

    private void LoadAudioStems(string[] stemPaths)
    {
        try
        {
            _loadedAudioPath = stemPaths[0];
            _loadedStemPaths = stemPaths;
            AudioMixer.Configure(stemPaths.Select(Path.GetFileNameWithoutExtension)!);
            _audio.LoadStems(stemPaths);

            var stemNames = string.Join(" + ", _audio.LoadedStemNames.Select(MixerChannel.StemLabel));
            StatusText = $"Audio: {_audio.StemCount} pistas ({stemNames}). Generando forma de onda…";
            RefreshAudioCommands();
            UpdateAudioTimeDisplay();
            CurrentTimeMs = 0; PlaybackProgress = 0;

            var waveformPath = stemPaths.FirstOrDefault(p =>
                Path.GetFileNameWithoutExtension(p).Equals("vocals", StringComparison.OrdinalIgnoreCase))
                ?? stemPaths[0];
            GenerateWaveform(waveformPath, $"Audio: {_audio.StemCount} pistas ({stemNames})");
        }
        catch (Exception ex)
        {
            Notify($"No se pudieron cargar las pistas de audio: {ex.Message}", ToastKind.Error);
        }
    }

    private void GenerateWaveform(string path, string doneStatus)
    {
        SetBusy(true, "Generando forma de onda…");
        var dispatcher = Dispatcher.CurrentDispatcher;
        Task.Run(() => WaveformService.GeneratePeaks(path))
            .ContinueWith(t => dispatcher.BeginInvoke(() =>
            {
                SetBusy(false);
                if (t.IsCompletedSuccessfully)
                {
                    WaveformData = t.Result;
                    RebuildLyricMarkers();
                    RefreshSongInfo();
                    StatusText = doneStatus;
                }
                else
                {
                    Notify($"No se pudo generar la forma de onda: {t.Exception?.InnerException?.Message ?? "error desconocido"}", ToastKind.Error);
                }
            }));
    }

    private void PlayPause()
    {
        if (!_audio.IsPlaying)
        {
            _stopAtMs = -1;   // a manual play is never range-limited
            if (_audio.IsAtEnd) SeekToMs(0);   // the song was played through: start over
        }
        _audio.TogglePlayPause();
        IsPlaying = _audio.IsPlaying;

        if (_audio.IsPlaying)
        {
            PlaybackManager.Instance.NotifyPlay("vocals");
            PlayPauseLabel = "Pausar";
            _playbackTimer.Start();
            StatusText = "▶ Reproduciendo";
        }
        else
        {
            PlayPauseLabel = "Reproducir";
            _playbackTimer.Stop();
            UpdateAudioTimeDisplay();
            StatusText = $"⏸ Pausado en {_audio.GetFormattedTime()}";
        }
    }

    private void StopAudio()
    {
        _audio.Stop();
        IsPlaying = false;
        PlayPauseLabel = "Reproducir";
        _playbackTimer.Stop();
        UpdateAudioTimeDisplay();
        CurrentTimeMs = 0;
        PlaybackProgress = 0;
        StatusText = "⏹ Detenido";
    }

    private void SetTimeFromAudio()
    {
        if (SelectedEvent is null || !_audio.IsLoaded) return;
        PushUndo("Fijar tiempo");

        double ms = _audio.CurrentTime.TotalMilliseconds;
        double snapped = Math.Round(ms / _snapIntervalMs) * _snapIntervalMs;
        string oldTime = SelectedEvent.FormattedTime;
        SelectedEvent.SetStartMs(snapped);
        NotifyNotesChanged();
        StatusText = $"Tiempo: {oldTime} → {SelectedEvent.FormattedTime}  (snap {_snapIntervalMs} ms, Δ{snapped - ms:+0;-0} ms)";
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        UpdateAudioTimeDisplay();

        double currentMs = _audio.CurrentTime.TotalMilliseconds;
        var total = _audio.TotalTime.TotalMilliseconds;
        PlaybackProgress = total > 0 ? currentMs / total : 0;
        CurrentTimeMs = currentMs;

        if (_loopEnabled && _loopEndMs > 0 && currentMs >= _loopEndMs)
        {
            _audio.Seek(TimeSpan.FromMilliseconds(_loopStartMs));
            CurrentTimeMs = _loopStartMs;
        }
        CheckRangeStop(currentMs);

        var visible = GetVisibleEvents();
        if (visible.Count > 0)
        {
            int nearestIdx = FindNearestIndex(currentMs, visible);

            if (AutoFollow && _audio.IsPlaying && !_isEditingCell)
            {
                if (nearestIdx >= 0 && visible[nearestIdx] != SelectedEvent)
                {
                    SelectedEvent = visible[nearestIdx];
                    ScrollIntoViewRequested?.Invoke(visible[nearestIdx]);
                }
            }

            UpdateHighlights(nearestIdx, visible);
            Karaoke.Update(visible, nearestIdx);
        }
    }

    private void UpdateAudioTimeDisplay()
    {
        var cur = _audio.CurrentTime;
        var tot = _audio.TotalTime;
        AudioTimeDisplay = $"{(int)cur.TotalMinutes}:{cur.Seconds:D2}.{cur.Milliseconds:D3}"
                         + $" / {(int)tot.TotalMinutes}:{tot.Seconds:D2}.{tot.Milliseconds:D3}";
    }

    /// <summary>Index of the last event whose start ≤ currentMs (binary search on the sorted view).</summary>
    private static int FindNearestIndex(double currentMs, IList<LyricEntryViewModel> list)
    {
        int lo = 0, hi = list.Count - 1, best = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (list[mid].StartMs <= currentMs) { best = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return best;
    }

    private void UpdateHighlights(int currentIdx, IList<LyricEntryViewModel> list)
    {
        if (currentIdx == _currentHighlightIndex) return;

        // Clear everything we might have marked (indices may have shifted after edits)
        foreach (var e in Events)
            if (e.Highlight != LyricHighlight.None) e.Highlight = LyricHighlight.None;

        SetHighlight(currentIdx - 1, LyricHighlight.Previous, list);
        SetHighlight(currentIdx, LyricHighlight.Current, list);
        SetHighlight(currentIdx + 1, LyricHighlight.Next, list);
        _currentHighlightIndex = currentIdx;
    }

    private static void SetHighlight(int idx, LyricHighlight state, IList<LyricEntryViewModel> list)
    {
        if (idx >= 0 && idx < list.Count) list[idx].Highlight = state;
    }

    private void RebuildLyricMarkers()
    {
        var totalMs = _audio.TotalTime.TotalMilliseconds;
        RebuildWaveSections();
        if (totalMs <= 0) { LyricMarkers = null; return; }
        LyricMarkers = GetVisibleEvents().Select(e => e.StartMs / totalMs).ToArray();
    }

    /// <summary>Parses "M:SS.mmm" to milliseconds. 0 on bad format.</summary>
    public static double ParseTimeToMs(string formatted) =>
        LyricEntryViewModel.TryParseMs(formatted, out var ms) ? ms : 0;

    // ── Undo / Redo ───────────────────────────────────────────────────

    private VocalSnapshot TakeSnapshot() =>
        new(Notes.Select(n => n.Clone()).ToList(), Phrases.Select(p => p.Clone()).ToList(), Overdrive.Select(p => p.Clone()).ToList());

    private void RestoreSnapshot(VocalSnapshot snapshot)
    {
        Notes = snapshot.Notes.Select(n => n.Clone()).ToList();
        Phrases = snapshot.Phrases.Select(p => p.Clone()).ToList();
        Overdrive = snapshot.Overdrive.Select(p => p.Clone()).ToList();
        _overdriveDirty = true;
        OnPropertyChanged(nameof(Phrases)); OnPropertyChanged(nameof(Overdrive));
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();
    }

    /// <summary>Saves the current vocal state before a mutation. Every edit path calls this.</summary>
    public void PushUndo(string action = "Edit")
    {
        _lastUndoAction = action;
        _undoStack.Push(TakeSnapshot());
        _redoStack.Clear();

        if (_undoStack.Count > MaxUndoHistory)
        {
            var newest = _undoStack.ToArray().AsSpan(0, MaxUndoHistory);
            _undoStack.Clear();
            for (int i = newest.Length - 1; i >= 0; i--)
                _undoStack.Push(newest[i]);
        }

        RefreshUndoRedoCommands();
    }

    /// <summary>
    /// Drops the most recent undo snapshot if it is identical to the current state
    /// (e.g. the user entered a cell and left without changing anything).
    /// </summary>
    public bool DiscardUndoIfUnchanged()
    {
        if (_undoStack.Count == 0) return false;
        var top = _undoStack.Peek();
        if (top.Notes.Count != Notes.Count || top.Phrases.Count != Phrases.Count) return false;
        for (int i = 0; i < top.Notes.Count; i++)
        {
            var a = top.Notes[i]; var b = Notes[i];
            if (a.StartMs != b.StartMs || a.EndMs != b.EndMs || a.MidiPitch != b.MidiPitch
                || a.Text != b.Text || a.Voice != b.Voice) return false;
        }
        for (int i = 0; i < top.Phrases.Count; i++)
        {
            var a = top.Phrases[i]; var b = Phrases[i];
            if (a.StartMs != b.StartMs || a.EndMs != b.EndMs || a.Voice != b.Voice) return false;
        }
        _undoStack.Pop();
        RefreshUndoRedoCommands();
        return true;
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        CommitEditRequested?.Invoke();
        _redoStack.Push(TakeSnapshot());
        RestoreSnapshot(_undoStack.Pop());
        RefreshUndoRedoCommands();
        StatusText = $"Deshacer: {_lastUndoAction}";
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        CommitEditRequested?.Invoke();
        _undoStack.Push(TakeSnapshot());
        RestoreSnapshot(_redoStack.Pop());
        RefreshUndoRedoCommands();
        StatusText = $"Rehacer: {_lastUndoAction}";
    }

    private void RefreshUndoRedoCommands()
    {
        (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RedoCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    // ── Seek ──────────────────────────────────────────────────────────

    private void SeekToSelected()
    {
        if (SelectedEvent is null || !_audio.IsLoaded) return;
        SeekToMs(SelectedEvent.StartMs);
        StatusText = $"Posición: {SelectedEvent.FormattedTime}.";
    }

    public void SeekToEvent(LyricEntryViewModel entry)
    {
        if (!_audio.IsLoaded) return;
        SeekToMs(entry.StartMs);
    }

    private void PlayFromSelected()
    {
        if (SelectedEvent is null || !_audio.IsLoaded) return;

        double seekMs = Math.Max(0, SelectedEvent.StartMs - PreRollMs);
        _audio.Seek(TimeSpan.FromMilliseconds(seekMs));

        if (!_audio.IsPlaying)
        {
            PlaybackManager.Instance.NotifyPlay("vocals");
            _audio.Play();
            IsPlaying = true;
            PlayPauseLabel = "Pausar";
            _playbackTimer.Start();
        }

        UpdateAudioTimeDisplay();
        CurrentTimeMs = seekMs;
        StatusText = $"Reproduciendo desde {SelectedEvent.FormattedTime} (pre-roll {PreRollMs / 1000:F1}s).";
    }

    // ── A/B Loop ──────────────────────────────────────────────────────

    private void LoopSetA()
    {
        _loopStartMs = _audio.CurrentTime.TotalMilliseconds;
        UpdateLoopDisplay();
        (ToggleLoopCommand as RelayCommand)?.RaiseCanExecuteChanged();
        StatusText = $"Loop A = {MidiLyricService.FormatMs(_loopStartMs)}.";
    }

    private void LoopSetB()
    {
        double ms = _audio.CurrentTime.TotalMilliseconds;
        if (_loopStartMs >= 0 && ms < _loopStartMs) { _loopEndMs = _loopStartMs; _loopStartMs = ms; }
        else _loopEndMs = ms;
        UpdateLoopDisplay();
        (ToggleLoopCommand as RelayCommand)?.RaiseCanExecuteChanged();
        StatusText = $"Loop B = {MidiLyricService.FormatMs(_loopEndMs)}.";
    }

    private void ToggleLoop()
    {
        LoopEnabled = !LoopEnabled;
        UpdateLoopDisplay();
        StatusText = LoopEnabled
            ? $"Loop ON: {MidiLyricService.FormatMs(_loopStartMs)} → {MidiLyricService.FormatMs(_loopEndMs)}"
            : "Loop OFF";
    }

    private void UpdateLoopDisplay()
    {
        if (_loopStartMs < 0 && _loopEndMs < 0) { LoopDisplay = ""; return; }
        string a = _loopStartMs >= 0 ? MidiLyricService.FormatMs(_loopStartMs) : "—";
        string b = _loopEndMs >= 0 ? MidiLyricService.FormatMs(_loopEndMs) : "—";
        LoopDisplay = $"{(_loopEnabled ? "🔁" : "○")} A:{a}  B:{b}";
    }

    // ── Voice system ──────────────────────────────────────────────────

    private void ToggleVoiceMode()
    {
        _voiceManager.Mode = _voiceManager.Mode switch
        {
            VoiceMode.Single      => VoiceMode.Harmony,
            VoiceMode.Harmony     => VoiceMode.HarmonyDual,
            _                     => VoiceMode.Single
        };
        _voiceManager.ActiveVoice = _voiceManager.Mode == VoiceMode.HarmonyDual ? VoiceId.Harmony1 : VoiceId.Main;
    }

    private void SetActiveVoice(VoiceId voice) => _voiceManager.ActiveVoice = voice;

    private void OnVoiceModeChanged()
    {
        OnPropertyChanged(nameof(VoiceManager));
        RefreshVoiceFilter();
        RefreshVoiceCommands();
        StatusText = _voiceManager.Mode switch
        {
            VoiceMode.Single      => "Modo voz única (V0).",
            VoiceMode.Harmony     => "Modo armonías — usa V0/V1/V2 para cambiar de voz.",
            VoiceMode.HarmonyDual => "V1 y V2 visibles a la vez. Haz clic en una fila para editar esa voz.",
            _                     => "Listo."
        };
    }

    private void OnActiveVoiceChanged()
    {
        // In dual mode the filter doesn't depend on ActiveVoice; refreshing here would
        // re-enter the collection view from the SelectedEvent setter and crash the DataGrid.
        if (!_voiceManager.IsDualMode)
            RefreshVoiceFilter();
        StatusText = $"Voz activa: {VoiceConfig.GetLabel(_voiceManager.ActiveVoice)}";
    }

    private void OnVoiceVisibilityChanged() => RefreshVoiceFilter();

    private void DuplicateMainToHarmony()
    {
        PushUndo("Duplicar voz");
        VoiceId target = VoiceIds.Harmonies.FirstOrDefault(v => !_voiceManager.Voices[(int)v].HasData, VoiceId.Harmony3);
        var copies = VoiceManager.DuplicateVoice(Notes, VoiceId.Main, target);
        Notes.AddRange(copies);
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();
        StatusText = $"Duplicadas {copies.Count} notas de V0 → {VoiceConfig.GetShortLabel(target)}.";
    }

    private void MergeAllVoicesToMain()
    {
        PushUndo("Fusionar voces");
        Notes = Notes
            .Select(n => { n.Voice = VoiceId.Main; return n; })
            .DistinctBy(n => (Math.Round(n.StartMs), n.MidiPitch, n.Text))
            .OrderBy(n => n.StartMs)
            .ToList();
        RebuildEvents();
        _voiceManager.Mode = VoiceMode.Single;
        NotifyNotesChanged();
        RefreshVoiceCommands();
        StatusText = $"Voces fusionadas → {Notes.Count} notas en V0.";
    }

    private void RefreshVoiceCommands()
    {
        (DuplicateVoiceCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (MergeVoicesCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ShiftVoiceCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    // ── Distribute / import lyrics ────────────────────────────────────

    private void DistributeLyrics()
    {
        var visible = GetVisibleEvents();
        if (visible.Count == 0) return;

        var text = PromptForText("Distribuir letra",
            "Escribe la frase; cada palabra irá a una nota (separadas por espacio):");
        if (text is null) return;
        ApplyWords(visible, text, "Distribuir letra");
    }

    private void ImportLyrics()
    {
        var visible = GetVisibleEvents();
        if (visible.Count == 0) return;

        var text = PromptForText("Importar letra",
            "Pega la letra completa. Las palabras se repartirán entre las notas existentes.\nEl texto actual se sobrescribe.");
        if (text is null) return;
        ApplyWords(visible, text, "Importar letra");
    }

    private void ApplyWords(List<LyricEntryViewModel> visible, string text, string action)
    {
        var words = text.Replace("\r\n", " ").Replace("\n", " ")
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return;

        PushUndo(action);
        for (int i = 0; i < visible.Count; i++)
            visible[i].Text = i < words.Length ? words[i] : "";
        NotifyNotesChanged();
        StatusText = $"{words.Length} palabras repartidas en {visible.Count} notas ({VoiceConfig.GetShortLabel(_voiceManager.ActiveVoice)}).";
    }

    private static string? PromptForText(string title, string prompt)
    {
        string? result = null;
        var win = new Window
        {
            Title = title, Width = 520, Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            ResizeMode = ResizeMode.NoResize
        };
        var sp = new System.Windows.Controls.StackPanel { Margin = new Thickness(12) };
        sp.Children.Add(new System.Windows.Controls.TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        var tb = new System.Windows.Controls.TextBox
        {
            AcceptsReturn = true, Height = 70, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto
        };
        sp.Children.Add(tb);
        var btn = new System.Windows.Controls.Button
        {
            Content = "Aceptar", Width = 90, Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true
        };
        btn.Click += (_, _) => { result = tb.Text; win.DialogResult = true; };
        sp.Children.Add(btn);
        win.Content = sp;
        win.Loaded += (_, _) => tb.Focus();
        win.ShowDialog();
        return result;
    }

    // ── Seek helpers (called from code-behind) ────────────────────────

    public void SeekToFraction(double fraction)
    {
        if (!_audio.IsLoaded) return;
        SeekToMs(fraction * _audio.TotalTime.TotalMilliseconds);
    }

    public void SeekToMs(double ms)
    {
        if (!_audio.IsLoaded) return;
        ms = Math.Clamp(ms, 0, _audio.TotalTime.TotalMilliseconds);
        _audio.Seek(TimeSpan.FromMilliseconds(ms));
        UpdateAudioTimeDisplay();
        var total = _audio.TotalTime.TotalMilliseconds;
        PlaybackProgress = total > 0 ? ms / total : 0;
        CurrentTimeMs = ms;
    }

    // ── Secondary editors ─────────────────────────────────────────────

    private void OpenMidiEditor()
    {
        PlaybackManager.Instance.PauseAll();
        CommitEditRequested?.Invoke();

        var pianoVm = new PianoRollViewModel
        {
            TotalDurationMs = AudioDurationMs,
            BeatsPerMinute  = InitialBpm,
            BeatsPerMeasure = InitialBeatsPerBar,
            Grid            = BuildTempoGrid(),
            Phrases         = Phrases.Select(p => p.Clone()).ToList(),
            WorkDir         = LoadedFilePath is { } songMidi ? Services.VocalAi.VocalAiRunner.WorkDirFor(songMidi) : null,
        };
        pianoVm.LoadPitchCaches();   // free: whatever the generator already heard of this song

        foreach (var note in Notes)
        {
            pianoVm.Notes.Add(new PianoRollNote
            {
                Voice      = note.Voice,
                StartMs    = note.StartMs,
                DurationMs = Math.Max(10, note.EndMs - note.StartMs),
                Pitch      = note.MidiPitch,
                Lyric      = note.Text,
            });
        }

        if (pianoVm.Notes.Count > 0)
        {
            // Show the voice the user is working on if it has notes, else the busiest one.
            var active = EditVoice;
            if (!pianoVm.Notes.Any(n => n.Voice == active))
                active = pianoVm.Notes.GroupBy(n => n.Voice).OrderByDescending(g => g.Count()).First().Key;
            pianoVm.ActiveVoice = active;

            var firstNoteMs = pianoVm.Notes.Where(n => n.Voice == active).Select(n => n.StartMs).DefaultIfEmpty(0).Min();
            pianoVm.ScrollOffsetMs = Math.Max(0, firstNoteMs - 2000);
            pianoVm.CenterOnPitch(pianoVm.Notes.Where(n => n.Voice == active).Select(n => n.Pitch).DefaultIfEmpty(60).Average());
        }
        else
        {
            pianoVm.ActiveVoice = EditVoice;
        }

        OpenMidiEditorRequested?.Invoke(pianoVm);
    }

    /// <summary>
    /// Replaces the phrases with the ones edited in the piano roll's strip (one undo step per edit).
    /// </summary>
    public void SyncPhrasesFromPianoRoll(IEnumerable<VocalPhrase> rollPhrases, string action = "Editar frases")
    {
        var incoming = rollPhrases.Select(p => p.Clone()).OrderBy(p => p.Voice).ThenBy(p => p.StartMs).ToList();
        if (incoming.Count == Phrases.Count &&
            incoming.Zip(Phrases).All(p => p.First.Voice == p.Second.Voice &&
                                           Math.Abs(p.First.StartMs - p.Second.StartMs) < 0.5 &&
                                           Math.Abs(p.First.EndMs - p.Second.EndMs) < 0.5))
            return;
        PushUndo(action);
        Phrases = incoming;
        RebuildEvents();
        NotifyNotesChanged();
    }

    /// <summary>
    /// Replaces the vocal model with the piano roll's notes. Called on bulk edits and
    /// when the piano roll window closes/saves, so nothing done there is ever lost.
    /// </summary>
    public void SyncFromPianoRoll(IEnumerable<PianoRollNote> rollNotes, string action = "Editar en piano roll")
    {
        var incoming = rollNotes
            .Where(n => n.DurationMs > 0)
            .Select(n => new VocalNote
            {
                StartMs   = n.StartMs,
                EndMs     = n.StartMs + n.DurationMs,
                MidiPitch = Math.Clamp(n.Pitch, 0, 127),
                Text      = n.Lyric ?? "",
                Voice     = n.Voice,
            })
            .OrderBy(n => n.StartMs)
            .ToList();

        // No-op when nothing actually changed (avoids a spurious undo entry / dirty flag)
        if (incoming.Count == Notes.Count &&
            incoming.Zip(Notes).All(p =>
                p.First.StartMs == p.Second.StartMs && p.First.EndMs == p.Second.EndMs &&
                p.First.MidiPitch == p.Second.MidiPitch && p.First.Text == p.Second.Text &&
                p.First.Voice == p.Second.Voice))
            return;

        PushUndo(action);
        Notes = incoming;
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();
    }

    /// <summary>Archivo → «Mostrar la carpeta en el Explorador»: the song folder, with the chart selected.</summary>
    public ICommand ShowFolderCommand => _showFolderCommand ??= new RelayCommand(ShowFolder, () => LoadedFilePath is not null);
    private RelayCommand? _showFolderCommand;

    private void ShowFolder()
    {
        if (LoadedFilePath is not { } file) return;
        var folder = Path.GetDirectoryName(file);
        try
        {
            if (File.Exists(file))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{file}\"");
            else if (folder is not null && Directory.Exists(folder))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
            else
                Notify("La carpeta de la canción ya no existe.", ToastKind.Error);
        }
        catch (Exception ex)
        {
            AppLog.Error("show folder", ex);
            Notify("No se pudo abrir el Explorador: " + ex.Message, ToastKind.Error);
        }
    }

    private void OpenInstrumentEditor() => OpenInstrumentEditor(withCheck: false);

    /// <summary>Editores → «Revisar los instrumentos…»: the editor opens with the check next to it
    /// (the fixes go through the editor's undo history).</summary>
    public ICommand InstrumentCheckCommand => _instrumentCheckCommand ??= new RelayCommand(
        () => OpenInstrumentEditor(withCheck: true),
        () => _service.IsLoaded);
    private RelayCommand? _instrumentCheckCommand;

    private void OpenInstrumentEditor(bool withCheck)
    {
        PlaybackManager.Instance.PauseAll();
        var vm = new InstrumentEditorViewModel(InstrumentTracks)
        {
            Grid = BuildTempoGrid(),
            TotalDurationMs = AudioDurationMs,
            Sections = Sections.ToList(),
            OpenCheckOnShow = withCheck,
        };
        vm.Modified += MarkDirty;
        SeedInstrumentView(vm.Tracks, d => vm.ActiveDifficulty = d, t => vm.ActiveTrack = t, ms => vm.ScrollOffsetMs = ms);
        OpenInstrumentEditorRequested?.Invoke(vm);
    }

    private static void SeedInstrumentView(IEnumerable<InstrumentTrack> tracks,
        Action<Difficulty> setDiff, Action<InstrumentTrack> setTrack, Action<double> setScroll)
    {
        var list = tracks.ToList();
        var bestDiff = Enum.GetValues<Difficulty>()
            .OrderByDescending(d => list.Sum(t => t.NotesByDifficulty[d].Count))
            .First();
        setDiff(bestDiff);

        var busiest = list
            .Where(t => t.NotesByDifficulty.Values.Any(c => c.Count > 0))
            .OrderByDescending(t => t.NotesByDifficulty.Values.Sum(c => c.Count))
            .FirstOrDefault();
        if (busiest is not null) setTrack(busiest);

        var notes = (busiest ?? list.First()).NotesByDifficulty[bestDiff];
        if (notes.Count > 0)
            setScroll(Math.Max(0, notes.Min(n => n.StartMs) - 1000));
    }

    // ── Devices / command refresh ─────────────────────────────────────

    private void RefreshAudioDevices()
    {
        var previousId = SelectedAudioDevice?.Id;
        AudioDevices.Clear();
        foreach (var device in AudioPlaybackService.GetOutputDevices())
            AudioDevices.Add(device);
        SelectedAudioDevice = AudioDevices.FirstOrDefault(d => d.Id == previousId)
                           ?? AudioDevices.FirstOrDefault(d => d.IsDefault);
    }

    private void RefreshAudioCommands()
    {
        (PlayPauseCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (StopAudioCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (SetTimeFromAudioCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (InsertAtAudioTimeCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (PlayFromSelectedCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (LoopSetACommand as RelayCommand)?.RaiseCanExecuteChanged();
        (LoopSetBCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (OpenMixerCommand as RelayCommand)?.RaiseCanExecuteChanged();
        // the AI ones only work with audio: the song is loaded before it, so they wait for this
        (GenerateVocalAiCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (GenerateChartAiCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (QuickGenerateCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void RefreshCommands()
    {
        (SaveCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (SaveAsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (AddCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (DistributeLyricsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ImportLyricsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (OpenMidiEditorCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (OpenInstrumentEditorCommand as RelayCommand)?.RaiseCanExecuteChanged();
        _instrumentCheckCommand?.RaiseCanExecuteChanged();
        _showFolderCommand?.RaiseCanExecuteChanged();
        (OpenPhraseEditorCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RegeneratePhrasesCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (FixHarmonyPhrasesCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ImportVocalMidiCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ShiftVoiceCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (GenerateVocalAiCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (GenerateChartAiCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (QuickGenerateCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ExportSongCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (AutoStarPowerCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ProjectSettingsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();   // the rest (sections, imports, audio tools…)
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ── IPlaybackController ───────────────────────────────────────────

    string IPlaybackController.EditorId => "vocals";

    void IPlaybackController.Play()
    {
        if (_audio.IsLoaded && !_audio.IsPlaying) PlayPause();
    }

    void IPlaybackController.Pause()
    {
        if (_audio.IsPlaying) PlayPause();
    }

    void IPlaybackController.Stop()
    {
        if (_audio.IsLoaded) StopAudio();
    }

    void IPlaybackController.SetPosition(double ms) => SeekToMs(ms);
}

public class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => _execute();

    // Raised by the view model when it knows, and also by WPF after input and focus changes: a command
    // whose condition no code announces (a song was opened) does not stay disabled.
    private EventHandler? _changed;
    public event EventHandler? CanExecuteChanged
    {
        add { _changed += value; System.Windows.Input.CommandManager.RequerySuggested += value; }
        remove { _changed -= value; System.Windows.Input.CommandManager.RequerySuggested -= value; }
    }
    public void RaiseCanExecuteChanged() => _changed?.Invoke(this, EventArgs.Empty);
}

/// <summary>Generic relay command that passes a typed parameter.</summary>
public class RelayCommand<T> : ICommand
{
    private readonly Action<T> _execute;
    private readonly Func<T, bool>? _canExecute;

    public RelayCommand(Action<T> execute, Func<T, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter)
    {
        if (parameter is T typed) return _canExecute?.Invoke(typed) ?? true;
        return _canExecute is null;
    }

    public void Execute(object? parameter)
    {
        if (parameter is T typed) _execute(typed);
    }

    public event EventHandler? CanExecuteChanged;
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
