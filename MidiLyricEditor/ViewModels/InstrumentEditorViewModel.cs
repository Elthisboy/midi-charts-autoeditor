using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>How the instrument editor lays out time.</summary>
public enum InstrumentView
{
    /// <summary>DAW-style: time on X, one row per lane. Can show every track at once.</summary>
    Timeline,
    /// <summary>Game-style highway: lanes as columns, notes fall toward a hit line.</summary>
    Highway,
}

/// <summary>
/// ViewModel for the Instrument Editor (guitar / bass / drums / keys).
/// One instance drives both the timeline and the highway view. Tracks are shared with
/// <see cref="MainViewModel"/>, so every edit lands in the song model and is saved
/// by the main window.
/// </summary>
public partial class InstrumentEditorViewModel : INotifyPropertyChanged
{
    // ── Backing fields ────────────────────────────────────────────────
    private InstrumentTrack? _activeTrack;
    private Difficulty       _activeDifficulty = Difficulty.Expert;
    private InstrumentView   _view            = InstrumentView.Timeline;
    private bool             _showAllTracks;
    private bool             _snapToGrid      = true;
    private int              _snapDivision    = 16;      // 1/16 by default
    private double           _pixelsPerSecond = 200.0;
    private double           _laneHeight      = 32.0;
    private double           _scrollOffsetMs;
    private double           _currentTimeMs;
    private bool             _isFollowModeEnabled = true;
    private double           _loopStartMs;
    private double           _loopEndMs;
    private bool             _isLoopEnabled;
    private bool             _scrubWasPlaying;
    private double           _totalDurationMs;
    private double           _viewportWidthPx;
    private double           _viewportHeightPx;
    private TempoGrid        _grid = TempoGrid.Fixed();
    private List<InstrumentNote> _clipboard = [];

    private record TrackSnapshot(InstrumentType Inst, Dictionary<Difficulty, List<InstrumentNote>> NotesByDiff, List<InstrumentPhrase> Phrases);
    private readonly Stack<List<TrackSnapshot>> _undoStack = new();
    private readonly Stack<List<TrackSnapshot>> _redoStack = new();

    private readonly DispatcherTimer _animTicker;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private string _status = "";

    // ── Events to the host ────────────────────────────────────────────

    /// <summary>Raised on every edit so the host can mark the song dirty.</summary>
    public event Action? Modified;

    /// <summary>Raised by Ctrl+S in the editor window — the host saves the song.</summary>
    public event Action? SaveRequested;
    public void RequestSave() => SaveRequested?.Invoke();

    // ── Construction ──────────────────────────────────────────────────

    public InstrumentEditorViewModel() : this(null) { }

    /// <summary>
    /// Pass the host's shared tracks so edits live in the song model. When null,
    /// private empty tracks are created (design time / tests).
    /// </summary>
    public InstrumentEditorViewModel(IEnumerable<InstrumentTrack>? sharedTracks)
    {
        if (sharedTracks is not null)
            foreach (var t in sharedTracks) Tracks.Add(t);
        else
            foreach (var inst in new[] { InstrumentType.Guitar, InstrumentType.Bass,
                                          InstrumentType.Drums,  InstrumentType.Keys })
                Tracks.Add(new InstrumentTrack(inst));

        ActiveTrack = Tracks[0];
        foreach (var t in Tracks) t.ActiveDifficulty = _activeDifficulty;
        AudioMixer.Changed += OnMixerChanged;

        UndoCommand              = new RelayCommand(Undo,              () => _undoStack.Count > 0);
        RedoCommand              = new RelayCommand(Redo,              () => _redoStack.Count > 0);
        DeleteSelectedCommand    = new RelayCommand(DeleteSelected,    AnySelected);
        DuplicateSelectedCommand = new RelayCommand(DuplicateSelected, AnySelected);
        CopyCommand              = new RelayCommand(CopySelected,      AnySelected);
        PasteCommand             = new RelayCommand(Paste,             () => _clipboard.Count > 0);
        SelectAllCommand         = new RelayCommand(SelectAll);
        ToggleHopoCommand        = new RelayCommand(() => { int n = ToggleFlag(x => x.IsHopo  = !x.IsHopo);  if (n > 0) SetStatus(L.F($"HOPO cambiado en {Count(n)}")); },  AnySelected);
        ToggleGhostCommand       = new RelayCommand(() => { int n = ToggleFlag(x => x.IsGhost = !x.IsGhost); if (n > 0) SetStatus(L.F($"Nota fantasma cambiada en {Count(n)}")); }, AnySelected);
        SetEasyCommand           = new RelayCommand(() => ActiveDifficulty = Difficulty.Easy);
        SetMediumCommand         = new RelayCommand(() => ActiveDifficulty = Difficulty.Medium);
        SetHardCommand           = new RelayCommand(() => ActiveDifficulty = Difficulty.Hard);
        SetExpertCommand         = new RelayCommand(() => ActiveDifficulty = Difficulty.Expert);
        SetTimelineViewCommand   = new RelayCommand(() => View = InstrumentView.Timeline);
        SetHighwayViewCommand    = new RelayCommand(() => View = InstrumentView.Highway);
        ToggleFollowModeCommand  = new RelayCommand(() => IsFollowModeEnabled = !_isFollowModeEnabled);
        ToggleLoopCommand        = new RelayCommand(() => IsLoopEnabled = !_isLoopEnabled);
        ZoomInCommand            = new RelayCommand(() => PixelsPerSecond *= 1.25);
        ZoomOutCommand           = new RelayCommand(() => PixelsPerSecond /= 1.25);
        SeekHomeCommand          = new RelayCommand(() => Seek(0));
        SeekEndCommand           = new RelayCommand(() => Seek(SongEndMs));
        StarPowerSelectionCommand = new RelayCommand(() => PhraseFromSelection(PhraseKind.StarPower), AnySelected);
        SoloSelectionCommand      = new RelayCommand(() => PhraseFromSelection(PhraseKind.Solo), AnySelected);
        FillHereCommand           = new RelayCommand(FillAtCursor, () => ActiveTrack?.Instrument == InstrumentType.Drums);
        RemovePhraseHereCommand   = new RelayCommand(RemovePhraseAtCursor, () => ActiveTrack?.Phrases.Any(p => p.Contains(_currentTimeMs)) == true);
        AutoStarPowerTrackCommand = new RelayCommand(AutoStarPowerTrack, () => ActiveTrack?.NotesByDifficulty[Difficulty.Expert].Count > 0);

        foreach (var track in Tracks)
            foreach (var coll in track.NotesByDifficulty.Values)
                coll.CollectionChanged += (_, _) => RaiseSelectionCommands();

        _animTicker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTicker.Tick += OnAnimTick;
        _statusTimer.Tick += (_, _) => SetStatus("");
    }

    // ── Playback ──────────────────────────────────────────────────────

    private EditorPlaybackViewModel? _playback;

    /// <summary>This editor's own audio instance (set by the host when audio exists).</summary>
    public EditorPlaybackViewModel? Playback
    {
        get => _playback;
        set
        {
            if (_playback != null) _playback.PropertyChanged -= OnPlaybackPropChanged;
            _playback = value;
            if (_playback != null) _playback.PropertyChanged += OnPlaybackPropChanged;
            OnPropertyChanged();
            UpdateScrollbarMetrics();
        }
    }

    private void OnPlaybackPropChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorPlaybackViewModel.TotalTimeMs)) UpdateScrollbarMetrics();
        else if (e.PropertyName == nameof(EditorPlaybackViewModel.IsPlaying) && _playback?.IsPlaying == true) Resume3D();
    }

    /// <summary>Song length from audio (ms). Falls back to the last note when unknown.</summary>
    public double TotalDurationMs
    {
        get => _totalDurationMs;
        set { _totalDurationMs = Math.Max(0, value); OnPropertyChanged(); UpdateScrollbarMetrics(); }
    }

    public double SongEndMs
    {
        get
        {
            if (Playback is { TotalTimeMs: > 0 } pb) return pb.TotalTimeMs;
            if (_totalDurationMs > 0) return _totalDurationMs;
            var last = Tracks.SelectMany(t => t.NotesByDifficulty.Values.SelectMany(c => c))
                             .Select(n => n.EndMs).DefaultIfEmpty(0).Max();
            return last + 5000;
        }
    }

    // ── Waveform strip ────────────────────────────────────────────────

    private string[] _audioPaths = [];
    private bool _showWaveform = true;
    private WaveformData? _waveform;
    private string _waveformLabel = "";
    private string? _waveformPath;

    /// <summary>Audio files of the song (stems or the single file); set by the host. Drives the waveform strip.</summary>
    public string[] AudioPaths
    {
        get => _audioPaths;
        set { _audioPaths = value ?? []; LoadWaveform(); }
    }

    /// <summary>Waveform strip above the editor, for picking where to listen from.</summary>
    public bool ShowWaveform
    {
        get => _showWaveform;
        set { _showWaveform = value; OnPropertyChanged(); OnPropertyChanged(nameof(WaveformVisibility)); }
    }
    public System.Windows.Visibility WaveformVisibility => _showWaveform ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public WaveformData? Waveform
    {
        get => _waveform;
        private set { _waveform = value; OnPropertyChanged(); }
    }

    /// <summary>"guitar.ogg" — which file the strip shows.</summary>
    public string WaveformLabel
    {
        get => _waveformLabel;
        private set { _waveformLabel = value; OnPropertyChanged(); }
    }

    /// <summary>Playhead as a fraction of the song, for the waveform strip.</summary>
    public double PlaybackProgress => SongEndMs > 0 ? Math.Clamp(_currentTimeMs / SongEndMs, 0, 1) : 0;

    private void LoadWaveform()
    {
        var path = ActiveTrack is { } t ? InstrumentAudio.WaveformPathFor(t.Instrument, _audioPaths) : _audioPaths.FirstOrDefault();
        if (path is null) { Waveform = null; WaveformLabel = L.T("sin audio"); _waveformPath = null; return; }
        if (path == _waveformPath && _waveform is not null) return;
        _waveformPath = path;
        WaveformLabel = System.IO.Path.GetFileName(path);
        Waveform = null;
        WaveformService.LoadCached(path, data => { if (_waveformPath == path) Waveform = data; });
    }

    // ── Star power / solos / fills ─────────────────────────────────────

    public ICommand StarPowerSelectionCommand { get; }
    public ICommand SoloSelectionCommand { get; }
    public ICommand FillHereCommand { get; }
    public ICommand RemovePhraseHereCommand { get; }
    public ICommand AutoStarPowerTrackCommand { get; }

    /// <summary>A star power / solo phrase over the selected notes (start of the first, end of the last), merged with overlapping ones of the same kind.</summary>
    private void PhraseFromSelection(PhraseKind kind)
    {
        if (ActiveTrack is not { } track) return;
        var sel = SelectedNotes().ToList();
        if (sel.Count == 0) return;
        PushUndo();
        double s = sel.Min(n => n.StartMs), e = sel.Max(n => n.EndMs) + 1;
        foreach (var old in track.Phrases.Where(p => p.Kind == kind && p.Overlaps(s, e)).ToList())
        {
            s = Math.Min(s, old.StartMs); e = Math.Max(e, old.EndMs);
            track.Phrases.Remove(old);
        }
        track.Phrases.Add(new InstrumentPhrase { Kind = kind, StartMs = s, EndMs = e });
        RaiseSelectionCommands();
        SetStatus(L.F($"{(kind == PhraseKind.StarPower ? "★ Star Power" : "Solo")} de {At(s)} a {At(e)} · {Count(sel.Count)}"));
        Modified?.Invoke();
    }

    /// <summary>A drum fill on the beat before the next downbeat at the playhead.</summary>
    private void FillAtCursor()
    {
        if (ActiveTrack is not { Instrument: InstrumentType.Drums } track) return;
        double down = _grid.Snap(_currentTimeMs, 1);
        var bars = _grid.Lines(Math.Max(0, _currentTimeMs - 1), _currentTimeMs + 8000, 4).Where(l => l.IsBar).Select(l => l.Ms).ToList();
        if (bars.Count > 0) down = bars[0] >= _currentTimeMs - 1 ? bars[0] : bars[Math.Min(1, bars.Count - 1)];
        double beat = _grid.MsPerQuarterAt(down);
        PushUndo();
        foreach (var old in track.Phrases.Where(p => p.Kind == PhraseKind.DrumFill && p.Overlaps(down - beat, down)).ToList()) track.Phrases.Remove(old);
        track.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.DrumFill, StartMs = down - beat, EndMs = down });
        RaiseSelectionCommands();
        SetStatus(L.F($"Relleno de batería justo antes de {At(down)}"));
        Modified?.Invoke();
    }

    private void RemovePhraseAtCursor()
    {
        if (ActiveTrack is not { } track) return;
        var hit = track.Phrases.Where(p => p.Contains(_currentTimeMs)).ToList();
        if (hit.Count == 0) return;
        PushUndo();
        foreach (var p in hit) track.Phrases.Remove(p);
        RaiseSelectionCommands();
        SetStatus(hit.Count == 1 ? L.F($"Marca quitada en {At(_currentTimeMs)}") : L.F($"{hit.Count} marcas quitadas en {At(_currentTimeMs)}"));
        Modified?.Invoke();
    }

    /// <summary>Plans star power (and solos / fills) for the active track only.</summary>
    private void AutoStarPowerTrack()
    {
        if (ActiveTrack is not { } track) return;
        var expert = track.NotesByDifficulty[Difficulty.Expert];
        if (expert.Count == 0) return;
        PushUndo();
        double end = _grid.TotalMs;
        var notes = expert.Select(n => (n.StartMs, n.EndMs)).ToList();
        // solos are only the ones marked by hand (O): star power is planned around them
        var solos = track.PhrasesOf(PhraseKind.Solo).Select(p => new StarPowerPlanner.Span(p.StartMs, p.EndMs)).ToList();
        var sp = StarPowerPlanner.PlanStarPower(notes, _grid, end, solos);
        StarPowerPlanner.Apply(track, PhraseKind.Solo, solos);
        StarPowerPlanner.Apply(track, PhraseKind.StarPower, sp);
        int fills = 0;
        if (track.Instrument == InstrumentType.Drums)
        {
            var planned = StarPowerPlanner.PlanDrumFills(notes, _grid, end, sp);
            StarPowerPlanner.Apply(track, PhraseKind.DrumFill, planned);
            fills = planned.Count;
        }
        RaiseSelectionCommands();
        SetStatus(L.X("★ Auto en {0}: {1} frases de Star Power{2}{3}", track.Name, sp.Count, fills > 0 ? L.F($" y {fills} rellenos") : "", solos.Count > 0 ? L.F($" (respetando {solos.Count} solos marcados)") : ""));
        Modified?.Invoke();
    }

    // ── Tempo grid ────────────────────────────────────────────────────

    /// <summary>Musical grid (tempo + time signature aware). Set by the host from the MIDI.</summary>
    /// <summary>The parts of the song, drawn over the notes so it is clear which verse or chorus this
    /// is while charting (read-only here: they are edited in «Secciones de la canción…»).</summary>
    public IReadOnlyList<SongSection> Sections
    {
        get => _sections;
        set { _sections = value ?? []; OnPropertyChanged(); }
    }
    private IReadOnlyList<SongSection> _sections = [];

    public TempoGrid Grid
    {
        get => _grid;
        set { _grid = value; OnPropertyChanged(); OnPropertyChanged(nameof(BpmLabel)); }
    }

    public string BpmLabel => $"{_grid.BpmAt(_currentTimeMs):F1} BPM";

    // ── Status line: what the last action did, then back to the hints ──

    private static string Hints => L.T("Clic: añadir · arrastrar: mover/alargar · Ctrl+clic: selección múltiple · Shift+arrastrar: caja · clic derecho: borrar · F1: atajos");

    /// <summary>What the status bar shows: the last action, or the hints when there is nothing to say.</summary>
    public string StatusText => _status.Length > 0 ? _status : Hints;

    /// <summary>True while the message of the last action is showing (the status bar highlights it).</summary>
    public bool HasStatus => _status.Length > 0;

    /// <summary>Says what just happened; it goes back to the hints after a few seconds.</summary>
    private void SetStatus(string message)
    {
        _statusTimer.Stop();
        _status = message;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        if (message.Length > 0) _statusTimer.Start();
    }

    private static string At(double ms) => StarPowerPlanner.FormatTime(ms);
    private static string Count(int n) => n == 1 ? L.T("1 nota") : L.F($"{n} notas");

    // ── Audio levels (shared mixer: the same state as the mixer window) ──

    /// <summary>Every stem the player has open, for the «Volúmenes» panel.</summary>
    public System.Collections.ObjectModel.ObservableCollection<MixerChannel> MixerChannels => AudioMixer.Channels;

    /// <summary>Master fader (0–1), shared with the main window and the other editors.</summary>
    public float MasterVolume
    {
        get => AudioMixer.MasterVolume;
        set { AudioMixer.MasterVolume = value; OnPropertyChanged(); OnPropertyChanged(nameof(MasterVolumeLabel)); }
    }
    public string MasterVolumeLabel => $"{Math.Round(AudioMixer.MasterVolume * 100)} %";

    private void OnMixerChanged()
    {
        OnPropertyChanged(nameof(MasterVolume));
        OnPropertyChanged(nameof(MasterVolumeLabel));
    }

    /// <summary>Stops listening to the shared mixer (the window that owns this view model is closing).</summary>
    public void DetachMixer()
    {
        AudioMixer.Changed -= OnMixerChanged;
        _statusTimer.Stop();
        _animTicker.Stop();
    }

    // ── Tracks ────────────────────────────────────────────────────────

    public ObservableCollection<InstrumentTrack> Tracks { get; } = [];

    public InstrumentTrack? ActiveTrack
    {
        get => _activeTrack;
        set
        {
            if (_activeTrack == value) return;
            if (_activeTrack != null) _activeTrack.IsActive = false;
            _activeTrack = value;
            if (_activeTrack != null) _activeTrack.IsActive = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveLaneCount));
            RaiseSelectionCommands();
            EnsureNotesVisible();
            LoadWaveform();
        }
    }

    /// <summary>
    /// If the active track has notes but none is in view, jump to its first note
    /// (each instrument may start at a very different time).
    /// </summary>
    public void EnsureNotesVisible()
    {
        if (_activeTrack is null || _activeTrack.Notes.Count == 0) return;
        double pxMs = _pixelsPerSecond / 1000.0;
        double span = (IsHighwayView ? _viewportHeightPx : _viewportWidthPx);
        double viewMs = span > 0 && pxMs > 0 ? span / pxMs : 4000;
        double from = _scrollOffsetMs, to = _scrollOffsetMs + viewMs;
        if (_activeTrack.Notes.Any(n => n.EndMs >= from && n.StartMs <= to)) return;
        double first = _activeTrack.Notes.Min(n => n.StartMs);
        ScrollOffsetMs = Math.Max(0, IsHighwayView ? first - viewMs * 0.1 : first - viewMs * 0.15);
    }

    public int ActiveLaneCount => _activeTrack?.LaneCount ?? 5;

    /// <summary>Tracks that should be rendered in the timeline.</summary>
    public IEnumerable<InstrumentTrack> VisibleTracks() =>
        _showAllTracks
            ? Tracks.Where(t => t.IsVisible)
            : (_activeTrack is { } a ? [a] : []);

    // ── Difficulty ────────────────────────────────────────────────────

    public Difficulty ActiveDifficulty
    {
        get => _activeDifficulty;
        set
        {
            if (_activeDifficulty == value) return;
            _activeDifficulty = value;
            foreach (var t in Tracks) t.ActiveDifficulty = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsEasyActive));
            OnPropertyChanged(nameof(IsMediumActive));
            OnPropertyChanged(nameof(IsHardActive));
            OnPropertyChanged(nameof(IsExpertActive));
            RaiseSelectionCommands();
            EnsureNotesVisible();
        }
    }

    // Radio-style toggles: setting true selects, setting false is ignored (TwoWay-bindable).
    public bool IsEasyActive   { get => _activeDifficulty == Difficulty.Easy;   set { if (value) ActiveDifficulty = Difficulty.Easy; else OnPropertyChanged(); } }
    public bool IsMediumActive { get => _activeDifficulty == Difficulty.Medium; set { if (value) ActiveDifficulty = Difficulty.Medium; else OnPropertyChanged(); } }
    public bool IsHardActive   { get => _activeDifficulty == Difficulty.Hard;   set { if (value) ActiveDifficulty = Difficulty.Hard; else OnPropertyChanged(); } }
    public bool IsExpertActive { get => _activeDifficulty == Difficulty.Expert; set { if (value) ActiveDifficulty = Difficulty.Expert; else OnPropertyChanged(); } }

    // ── View ──────────────────────────────────────────────────────────

    public InstrumentView View
    {
        get => _view;
        set
        {
            if (_view == value) return;
            _view = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTimelineView));
            OnPropertyChanged(nameof(IsHighwayView));
            OnPropertyChanged(nameof(TimelineVisibility));
            OnPropertyChanged(nameof(HighwayVisibility));
            UpdateScrollbarMetrics();
            // Keep the same part of the song in view: the timeline's left edge becomes the
            // highway's hit line and vice-versa; then make sure some notes are on screen.
            if (_view == InstrumentView.Timeline) ScrollOffsetMs = Math.Max(0, _scrollOffsetMs - 500);
            EnsureNotesVisible();
        }
    }

    public bool IsTimelineView { get => _view == InstrumentView.Timeline; set { if (value) View = InstrumentView.Timeline; else OnPropertyChanged(); } }
    public bool IsHighwayView  { get => _view == InstrumentView.Highway;  set { if (value) View = InstrumentView.Highway; else OnPropertyChanged(); } }
    public System.Windows.Visibility TimelineVisibility => IsTimelineView ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public System.Windows.Visibility HighwayVisibility  => IsHighwayView  ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    private bool _highwayPerspective = true;
    /// <summary>Highway drawn in perspective like the game (off = flat lanes, easier for precise edits).</summary>
    public bool HighwayPerspective
    {
        get => _highwayPerspective;
        set { _highwayPerspective = value; OnPropertyChanged(); }
    }

    private bool _highway3D = Services.AppSettings.Highway3D;
    private bool _editingIn2D;

    /// <summary>
    /// Highway in real 3D (Highway3DControl), the default since v1.20.0. 3D is for looking at and playing back
    /// the chart; editing with the mouse happens on the 2D highway, so a click in the 3D view switches to 2D for
    /// as long as the user edits (<see cref="EditIn2D"/>) and playback brings 3D back. Setting this is the user's
    /// own choice and is remembered across sessions (AppSettings.Highway3D); the automatic switch is not.
    /// </summary>
    public bool Highway3D
    {
        get => _highway3D && !_editingIn2D;
        set
        {
            _highway3D = value;
            _editingIn2D = false;
            Services.AppSettings.Highway3D = value;
            RaiseHighway3D();
        }
    }

    /// <summary>3D is the user's choice but the 2D highway is showing for editing.</summary>
    public bool IsEditingIn2D => _editingIn2D;

    /// <summary>A click / drag in the 3D view: show the 2D highway to edit (3D stays the saved choice).</summary>
    public void EditIn2D()
    {
        if (!_highway3D || _editingIn2D) return;
        _editingIn2D = true;
        RaiseHighway3D();
        SetStatus(L.T("Editando en la autopista 2D · ▶ (Espacio), F7 o la casilla «3D» vuelven a la vista 3D"));
    }

    /// <summary>Back to 3D after editing in 2D (playback starts, or F7 / the checkbox).</summary>
    public void Resume3D()
    {
        if (!_editingIn2D) return;
        _editingIn2D = false;
        RaiseHighway3D();
    }

    private void RaiseHighway3D()
    {
        OnPropertyChanged(nameof(Highway3D));
        OnPropertyChanged(nameof(IsEditingIn2D));
        OnPropertyChanged(nameof(Highway2DVisibility));
        OnPropertyChanged(nameof(Highway3DVisibility));
    }

    public System.Windows.Visibility Highway2DVisibility => Highway3D ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    public System.Windows.Visibility Highway3DVisibility => Highway3D ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    /// <summary>Timeline only: render every visible track (inactive ones dimmed).</summary>
    public bool ShowAllTracks
    {
        get => _showAllTracks;
        set { _showAllTracks = value; OnPropertyChanged(); }
    }

    // ── Snap ──────────────────────────────────────────────────────────

    public bool SnapToGrid
    {
        get => _snapToGrid;
        set { _snapToGrid = value; OnPropertyChanged(); }
    }

    /// <summary>Grid division: 4 = 1/4, 8 = 1/8, 16 = 1/16, 12 = 1/8T, 24 = 1/16T, 32 = 1/32.</summary>
    public int SnapDivision
    {
        get => _snapDivision;
        set { _snapDivision = Math.Clamp(value, 1, 64); OnPropertyChanged(); OnPropertyChanged(nameof(SnapLabel)); }
    }

    public static readonly int[] SnapDivisions = [1, 2, 4, 8, 12, 16, 24, 32];

    public static string DivisionLabel(int d) => d switch
    {
        1  => "1/1", 2 => "1/2", 4 => "1/4", 8 => "1/8", 12 => "1/8T",
        16 => "1/16", 24 => "1/16T", 32 => "1/32", 48 => "1/32T", 64 => "1/64",
        _  => $"1/{d}",
    };

    public string SnapLabel => DivisionLabel(_snapDivision);

    public double SnapTime(double ms) => _snapToGrid ? _grid.Snap(ms, _snapDivision) : ms;

    /// <summary>Default length for a freshly clicked note: one grid step (or 1/16 when snap is off).</summary>
    public double DefaultNoteLengthMs(double atMs)
    {
        int div = _snapToGrid ? _snapDivision : 16;
        return Math.Max(20, _grid.Step(atMs, div, +1) - _grid.SnapFloor(atMs, div));
    }

    // ── Zoom & scroll ─────────────────────────────────────────────────

    /// <summary>Pixels per second of time — X in the timeline, Y in the highway.</summary>
    public double PixelsPerSecond
    {
        get => _pixelsPerSecond;
        set { _pixelsPerSecond = Math.Clamp(value, 20, 3000); OnPropertyChanged(); UpdateScrollbarMetrics(); }
    }

    public double LaneHeight
    {
        get => _laneHeight;
        set { _laneHeight = Math.Clamp(value, 14, 80); OnPropertyChanged(); }
    }

    /// <summary>
    /// Timeline: time at the left edge. Highway: time at the hit line
    /// (equals the playhead while following).
    /// </summary>
    public double ScrollOffsetMs
    {
        get => _scrollOffsetMs;
        set { _scrollOffsetMs = Math.Max(0, value); OnPropertyChanged(); }
    }

    public double ScrollbarMaximum      { get; private set; } = 300_000;
    public double ScrollbarViewportSize { get; private set; } = 2_000;

    private void UpdateScrollbarMetrics()
    {
        double pxMs = _pixelsPerSecond / 1000.0;
        double span = IsHighwayView ? _viewportHeightPx : _viewportWidthPx;
        ScrollbarMaximum      = SongEndMs;
        ScrollbarViewportSize = pxMs > 0 ? Math.Max(100, span / pxMs) : 2_000;
        OnPropertyChanged(nameof(ScrollbarMaximum));
        OnPropertyChanged(nameof(ScrollbarViewportSize));
    }

    /// <summary>Content width (timeline) in px — set by the control on resize.</summary>
    public double ViewportWidthPx
    {
        get => _viewportWidthPx;
        set { if (Math.Abs(_viewportWidthPx - value) < 0.5) return; _viewportWidthPx = value; UpdateScrollbarMetrics(); }
    }

    /// <summary>Content height (highway) in px — set by the control on resize.</summary>
    public double ViewportHeightPx
    {
        get => _viewportHeightPx;
        set { if (Math.Abs(_viewportHeightPx - value) < 0.5) return; _viewportHeightPx = value; UpdateScrollbarMetrics(); }
    }

    /// <summary>Timeline: scroll so <paramref name="ms"/> is centred.</summary>
    public void CenterOn(double ms)
    {
        double pxMs = _pixelsPerSecond / 1000.0;
        if (_viewportWidthPx <= 0 || pxMs <= 0) { ScrollOffsetMs = ms; return; }
        ScrollOffsetMs = Math.Max(0, ms - _viewportWidthPx / pxMs / 2.0);
    }

    // ── Playhead ──────────────────────────────────────────────────────

    public double CurrentTimeMs
    {
        get => _currentTimeMs;
        set
        {
            double t = value;
            if (_isLoopEnabled && _loopEndMs > _loopStartMs && t >= _loopEndMs)
            {
                t = _loopStartMs;
                ((IPlaybackController?)Playback)?.SetPosition(t);
            }
            _currentTimeMs = t;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BpmLabel));
            OnPropertyChanged(nameof(PlaybackProgress));
            AutoScrollToPlayhead();
            CheckHitNotes();
        }
    }

    private void AutoScrollToPlayhead()
    {
        if (Playback is not { IsPlaying: true }) return;
        if (!_isFollowModeEnabled) return;

        if (IsHighwayView)
        {
            _scrollOffsetMs = Math.Max(0, _currentTimeMs);
        }
        else
        {
            double pxMs = _pixelsPerSecond / 1000.0;
            if (_viewportWidthPx <= 0) return;
            double viewMs = _viewportWidthPx / pxMs;
            // Page-style follow: keep the playhead in the left 60 % of the view.
            if (_currentTimeMs < _scrollOffsetMs || _currentTimeMs > _scrollOffsetMs + viewMs * 0.6)
                _scrollOffsetMs = Math.Max(0, _currentTimeMs - viewMs * 0.15);
        }
        OnPropertyChanged(nameof(ScrollOffsetMs));
    }

    public bool IsFollowModeEnabled
    {
        get => _isFollowModeEnabled;
        set { _isFollowModeEnabled = value; OnPropertyChanged(); }
    }

    // ── Loop ──────────────────────────────────────────────────────────

    public double LoopStartMs { get => _loopStartMs; set { _loopStartMs = Math.Max(0, value); OnPropertyChanged(); } }
    public double LoopEndMs   { get => _loopEndMs;   set { _loopEndMs   = Math.Max(0, value); OnPropertyChanged(); } }
    public bool   IsLoopEnabled { get => _isLoopEnabled; set { _isLoopEnabled = value; OnPropertyChanged(); } }

    // ── Seek / scrub ──────────────────────────────────────────────────

    public void Seek(double ms)
    {
        double t = Math.Clamp(ms, 0, SongEndMs);
        _currentTimeMs = t;
        OnPropertyChanged(nameof(CurrentTimeMs));
        OnPropertyChanged(nameof(BpmLabel));
        OnPropertyChanged(nameof(PlaybackProgress));
        if (IsHighwayView) ScrollOffsetMs = t;
        else
        {
            // timeline: bring the playhead into view when the seek lands off-screen
            double pxMs = _pixelsPerSecond / 1000.0;
            double viewMs = _viewportWidthPx > 0 && pxMs > 0 ? _viewportWidthPx / pxMs : 0;
            if (viewMs > 0 && (t < _scrollOffsetMs || t > _scrollOffsetMs + viewMs * 0.9))
                ScrollOffsetMs = Math.Max(0, t - viewMs * 0.15);
        }
        ((IPlaybackController?)Playback)?.SetPosition(t);
        CheckHitNotes();
    }

    public void SeekRelative(double deltaMs) => Seek(_currentTimeMs + deltaMs);

    /// <summary>Seek by one grid step in either direction.</summary>
    public void SeekStep(int direction)
    {
        // While playing, the reported time lags the last seek target by the output latency,
        // so stepping from it would land on the same grid line again: step from the target.
        double from = (Playback?.IsPlaying ?? false) && _lastSeekTargetMs >= 0 && Math.Abs(_currentTimeMs - _lastSeekTargetMs) < 250
            ? _lastSeekTargetMs : _currentTimeMs;
        double target = _grid.Step(from, _snapToGrid ? _snapDivision : 4, direction);
        _lastSeekTargetMs = target;
        Seek(target);
    }
    private double _lastSeekTargetMs = -1;

    public void BeginScrub()
    {
        _scrubWasPlaying = Playback?.IsPlaying ?? false;
        if (_scrubWasPlaying) ((IPlaybackController)Playback!).Pause();
    }

    public void EndScrub()
    {
        if (_scrubWasPlaying) ((IPlaybackController)Playback!).Play();
        _scrubWasPlaying = false;
    }

    // ── Commands ──────────────────────────────────────────────────────

    public ICommand UndoCommand              { get; }
    public ICommand RedoCommand              { get; }
    public ICommand DeleteSelectedCommand    { get; }
    public ICommand DuplicateSelectedCommand { get; }
    public ICommand CopyCommand              { get; }
    public ICommand PasteCommand             { get; }
    public ICommand SelectAllCommand         { get; }
    public ICommand ToggleHopoCommand        { get; }
    public ICommand ToggleGhostCommand       { get; }
    public ICommand SetEasyCommand           { get; }
    public ICommand SetMediumCommand         { get; }
    public ICommand SetHardCommand           { get; }
    public ICommand SetExpertCommand         { get; }
    public ICommand SetTimelineViewCommand   { get; }
    public ICommand SetHighwayViewCommand    { get; }
    public ICommand ToggleFollowModeCommand  { get; }
    public ICommand ToggleLoopCommand        { get; }
    public ICommand ZoomInCommand            { get; }
    public ICommand ZoomOutCommand           { get; }
    public ICommand SeekHomeCommand          { get; }
    public ICommand SeekEndCommand           { get; }

    // ── Undo / redo ───────────────────────────────────────────────────

    public void PushUndo()
    {
        _undoStack.Push(TakeSnapshot());
        _redoStack.Clear();
        if (_undoStack.Count > 100) TrimUndo();
        RaiseUndoRedo();
        Modified?.Invoke();
    }

    private void TrimUndo()
    {
        var newest = _undoStack.Take(100).ToList();
        _undoStack.Clear();
        for (int i = newest.Count - 1; i >= 0; i--) _undoStack.Push(newest[i]);
    }

    /// <summary>
    /// Drops the most recent undo entry when nothing changed since it was pushed
    /// (e.g. a click on a note that didn't move). Returns true when dropped.
    /// </summary>
    public bool DiscardUndoIfUnchanged()
    {
        if (_undoStack.Count == 0) return false;
        var top = _undoStack.Peek();
        foreach (var snap in top)
        {
            var track = Tracks.FirstOrDefault(t => t.Instrument == snap.Inst);
            if (track is null) return false;
            foreach (var (diff, notes) in snap.NotesByDiff)
            {
                var cur = track.NotesByDifficulty[diff];
                if (cur.Count != notes.Count) return false;
                for (int i = 0; i < cur.Count; i++)
                {
                    var a = cur[i]; var b = notes[i];
                    if (a.StartMs != b.StartMs || a.DurationMs != b.DurationMs || a.Lane != b.Lane
                        || a.IsHopo != b.IsHopo || a.IsGhost != b.IsGhost) return false;
                }
            }
            if (track.Phrases.Count != snap.Phrases.Count) return false;
            for (int i = 0; i < track.Phrases.Count; i++)
                if (track.Phrases[i].Kind != snap.Phrases[i].Kind || track.Phrases[i].StartMs != snap.Phrases[i].StartMs || track.Phrases[i].EndMs != snap.Phrases[i].EndMs) return false;
        }
        _undoStack.Pop();
        RaiseUndoRedo();
        return true;
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        _redoStack.Push(TakeSnapshot());
        RestoreSnapshot(_undoStack.Pop());
        RaiseUndoRedo();
        SetStatus(L.T("Deshecho"));
        Modified?.Invoke();
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        _undoStack.Push(TakeSnapshot());
        RestoreSnapshot(_redoStack.Pop());
        RaiseUndoRedo();
        SetStatus(L.T("Rehecho"));
        Modified?.Invoke();
    }

    private List<TrackSnapshot> TakeSnapshot() =>
        Tracks.Select(t => new TrackSnapshot(
            t.Instrument,
            t.NotesByDifficulty.ToDictionary(kv => kv.Key, kv => kv.Value.Select(n => n.Clone()).ToList()),
            t.Phrases.Select(p => p.Clone()).ToList()
        )).ToList();

    private void RestoreSnapshot(List<TrackSnapshot> snapshot)
    {
        foreach (var snap in snapshot)
        {
            var track = Tracks.FirstOrDefault(t => t.Instrument == snap.Inst);
            if (track is null) continue;
            foreach (var (diff, notes) in snap.NotesByDiff)
            {
                track.NotesByDifficulty[diff].Clear();
                foreach (var n in notes) track.NotesByDifficulty[diff].Add(n);
            }
            track.Phrases.Clear();
            foreach (var p in snap.Phrases) track.Phrases.Add(p);
        }
    }

    private void RaiseUndoRedo()
    {
        (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RedoCommand as RelayCommand)?.RaiseCanExecuteChanged();
        RaiseSelectionCommands();
    }

    public void RaiseSelectionCommands()
    {
        (DeleteSelectedCommand    as RelayCommand)?.RaiseCanExecuteChanged();
        (DuplicateSelectedCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (CopyCommand              as RelayCommand)?.RaiseCanExecuteChanged();
        (ToggleHopoCommand        as RelayCommand)?.RaiseCanExecuteChanged();
        (ToggleGhostCommand       as RelayCommand)?.RaiseCanExecuteChanged();
        (StarPowerSelectionCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (SoloSelectionCommand      as RelayCommand)?.RaiseCanExecuteChanged();
        (FillHereCommand           as RelayCommand)?.RaiseCanExecuteChanged();
        (RemovePhraseHereCommand   as RelayCommand)?.RaiseCanExecuteChanged();
        (AutoStarPowerTrackCommand as RelayCommand)?.RaiseCanExecuteChanged();
        RaiseCheckCommands();
    }

    // ── Selection & editing ───────────────────────────────────────────

    private IEnumerable<InstrumentNote> SelectedNotes() =>
        Tracks.SelectMany(t => t.Notes).Where(n => n.IsSelected);

    private bool AnySelected() => SelectedNotes().Any();

    public void ClearSelection()
    {
        foreach (var t in Tracks)
            foreach (var n in t.Notes) n.IsSelected = false;
        RaiseSelectionCommands();
    }

    public void SelectAll()
    {
        if (ActiveTrack is null) return;
        foreach (var n in ActiveTrack.Notes) n.IsSelected = true;
        RaiseSelectionCommands();
        SetStatus(L.F($"{Count(ActiveTrack.Notes.Count)} seleccionadas en {ActiveTrack.Name}"));
    }

    public void DeleteSelected()
    {
        if (!AnySelected()) return;
        PushUndo();
        int gone = 0;
        foreach (var track in Tracks)
            foreach (var n in track.Notes.Where(n => n.IsSelected).ToList())
            {
                track.Notes.Remove(n);
                gone++;
            }
        SetStatus(L.F($"{Count(gone)} borradas · Ctrl+Z deshace"));
    }

    /// <summary>Flips a flag on the selected notes; returns how many changed.</summary>
    private int ToggleFlag(Action<InstrumentNote> flip)
    {
        var sel = SelectedNotes().ToList();
        if (sel.Count == 0) return 0;
        PushUndo();
        foreach (var n in sel) flip(n);
        return sel.Count;
    }

    /// <summary>Creates a note (selected) in the active track. Caller pushes undo.</summary>
    public InstrumentNote? CreateNote(double startMs, int lane, double durationMs)
    {
        if (ActiveTrack is null) return null;
        var n = new InstrumentNote
        {
            StartMs = Math.Max(0, startMs),
            DurationMs = Math.Max(1, durationMs),
            Lane = Math.Clamp(lane, 0, ActiveTrack.LaneCount - 1),
            IsSelected = true,
        };
        ActiveTrack.Notes.Add(n);
        return n;
    }

    /// <summary>Shifts every selected note in time; keeps a single undo entry across key repeats.</summary>
    public void MoveSelected(double deltaMs, bool pushUndo = true)
    {
        var sel = SelectedNotes().ToList();
        if (sel.Count == 0) return;
        double minStart = sel.Min(n => n.StartMs);
        double actual = deltaMs < 0 ? Math.Max(deltaMs, -minStart) : deltaMs;
        if (actual == 0) return;
        if (pushUndo) PushUndo();
        foreach (var n in sel) n.StartMs += actual;
    }

    /// <summary>Moves selected notes to the previous/next grid line.</summary>
    public void NudgeSelected(int direction, bool pushUndo = true)
    {
        var sel = SelectedNotes().ToList();
        if (sel.Count == 0) return;
        double anchor = sel.Min(n => n.StartMs);
        double target = _grid.Step(anchor, _snapToGrid ? _snapDivision : 16, direction);
        MoveSelected(target - anchor, pushUndo);
    }

    /// <summary>Moves selected notes across lanes (clamped to the track's lane count).</summary>
    public void ShiftLane(int delta)
    {
        var sel = SelectedNotes().ToList();
        if (sel.Count == 0 || ActiveTrack is null) return;
        int max = ActiveTrack.LaneCount - 1;
        if (sel.Any(n => n.Lane + delta < 0 || n.Lane + delta > max)) return;
        PushUndo();
        foreach (var n in sel) n.Lane += delta;
    }

    public void DuplicateSelected()
    {
        if (ActiveTrack is null) return;
        var selected = ActiveTrack.Notes.Where(n => n.IsSelected).ToList();
        if (selected.Count == 0) return;
        PushUndo();

        double first = selected.Min(n => n.StartMs);
        double last  = selected.Max(n => n.EndMs);
        double offset = Math.Max(_grid.Step(last, _snapToGrid ? _snapDivision : 16, +1) - first,
                                 last - first);
        foreach (var n in selected) n.IsSelected = false;
        foreach (var src in selected)
        {
            var c = src.Clone();
            c.StartMs += offset;
            c.IsSelected = true;
            ActiveTrack.Notes.Add(c);
        }
        SetStatus(L.F($"{Count(selected.Count)} duplicadas a partir de {At(first + offset)}"));
    }

    public void CopySelected()
    {
        if (ActiveTrack is null) return;
        _clipboard = ActiveTrack.Notes.Where(n => n.IsSelected).Select(n => n.Clone()).ToList();
        (PasteCommand as RelayCommand)?.RaiseCanExecuteChanged();
        if (_clipboard.Count > 0) SetStatus(L.F($"{Count(_clipboard.Count)} copiadas · Ctrl+V las pega en el cursor"));
    }

    /// <summary>Pastes at the playhead (snapped), selecting the pasted notes.</summary>
    public void Paste()
    {
        if (ActiveTrack is null || _clipboard.Count == 0) return;
        PushUndo();
        double originMs = _clipboard.Min(n => n.StartMs);
        double shift = SnapTime(_currentTimeMs) - originMs;
        int maxLane = ActiveTrack.LaneCount - 1;
        foreach (var n in ActiveTrack.Notes) n.IsSelected = false;
        foreach (var src in _clipboard)
        {
            var c = src.Clone();
            c.StartMs = Math.Max(0, c.StartMs + shift);
            c.Lane = Math.Clamp(c.Lane, 0, maxLane);
            c.IsSelected = true;
            ActiveTrack.Notes.Add(c);
        }
        SetStatus(L.F($"{Count(_clipboard.Count)} pegadas en {At(SnapTime(_currentTimeMs))}"));
    }

    // ── Hit animation (highway) ───────────────────────────────────────

    /// <summary>Bumped by the animation ticker while paused so the highway repaints.</summary>
    public int AnimationFrame { get; private set; }

    private void CheckHitNotes()
    {
        if (!IsHighwayView || ActiveTrack is null) return;
        const double HitWindowMs = 55.0;
        double lo = _currentTimeMs - HitWindowMs, hi = _currentTimeMs + HitWindowMs;
        bool any = false;
        foreach (var note in ActiveTrack.Notes)
        {
            if (note.StartMs < lo || note.StartMs > hi) continue;
            if (!note.IsHit) { note.IsHit = true; note.HitAnimProgress = 0; any = true; }
        }
        if (any && !_animTicker.IsEnabled) _animTicker.Start();
    }

    private void OnAnimTick(object? s, EventArgs e)
    {
        bool anyAnimating = false;
        if (ActiveTrack is not null)
        {
            const double dt = 16.0 / 240.0;   // hit flash lasts ~240 ms
            foreach (var note in ActiveTrack.Notes)
            {
                if (!note.IsHit) continue;
                note.HitAnimProgress = Math.Min(1.0, note.HitAnimProgress + dt);
                if (note.HitAnimProgress >= 1.0) note.IsHit = false; else anyAnimating = true;
            }
        }
        if (!(Playback?.IsPlaying ?? false) && anyAnimating)
        {
            AnimationFrame = unchecked(AnimationFrame + 1);
            OnPropertyChanged(nameof(AnimationFrame));
        }
        if (!anyAnimating) _animTicker.Stop();
    }

    // ── INPC ──────────────────────────────────────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
