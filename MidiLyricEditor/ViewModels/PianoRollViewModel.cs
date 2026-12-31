using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// ViewModel for the Vocal MIDI Editor piano roll.
/// Owns the notes collection, voice/mode selection, musical snap, zoom, scroll,
/// clipboard and undo/redo. The host syncs <see cref="Notes"/> back into the song
/// model on bulk edits, on Ctrl+S and when the window closes.
/// </summary>
public partial class PianoRollViewModel : INotifyPropertyChanged
{
    // ── Backing fields ────────────────────────────────────────────────
    private VoiceId _activeVoice   = VoiceId.Main;
    private bool    _isDualVoice;
    private bool    _snapToGrid    = true;
    private int     _snapDivision  = 16;
    private double  _horizontalZoom = 200.0;   // px / second
    private double  _verticalZoom   = 14.0;    // px / semitone
    private double  _scrollOffsetMs;
    private double  _scrollOffsetPitch = 24.0; // semitones from C8 at the top
    private double  _currentTimeMs;
    private bool    _isFollowModeEnabled = true;
    private double  _loopStartMs;
    private double  _loopEndMs;
    private bool    _isLoopEnabled;
    private bool    _scrubWasPlaying;
    private double  _totalDurationMs;
    private double  _beatsPerMinute  = 120.0;
    private int     _beatsPerMeasure = 4;
    private bool    _isDirty;
    private double  _viewportWidthPx;
    private TempoGrid _grid = TempoGrid.Fixed();
    private List<PianoRollNote> _clipboard = [];

    private readonly Stack<List<PianoRollNote>> _undoStack = new();
    private readonly Stack<List<PianoRollNote>> _redoStack = new();
    private RollTool _tool = RollTool.Select;
    private bool _magnet = true;
    private readonly bool[] _listen = new bool[4];
    private float _synthVolume = 0.6f;
    private NotePreviewPlayer? _preview;
    private readonly System.Windows.Threading.DispatcherTimer _synthTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    // ── Construction ──────────────────────────────────────────────────

    public PianoRollViewModel()
    {
        ToggleFollowModeCommand = new RelayCommand(() => IsFollowModeEnabled = !_isFollowModeEnabled);
        ToggleLoopCommand       = new RelayCommand(() => IsLoopEnabled       = !_isLoopEnabled);
        SetLoopACommand         = new RelayCommand(() => SetLoopPoint(true));
        SetLoopBCommand         = new RelayCommand(() => SetLoopPoint(false));
        ClearLoopCommand        = new RelayCommand(() => { LoopStartMs = 0; LoopEndMs = 0; IsLoopEnabled = false; });
        Notes.CollectionChanged += OnNotesCollectionChanged;
        _synthTimer.Tick += (_, _) => { _synthTimer.Stop(); PushSynthNotes(); };
        _actionTimer.Tick += (_, _) => SetAction("");
        AudioMixer.Changed += OnMixerChanged;
        SetV0Command   = new RelayCommand(() => { IsDualVoice = false; ActiveVoice = VoiceId.Main;     });
        SetV1Command   = new RelayCommand(() => { IsDualVoice = false; ActiveVoice = VoiceId.Harmony1; });
        SetV2Command   = new RelayCommand(() => { IsDualVoice = false; ActiveVoice = VoiceId.Harmony2; });
        SetV3Command   = new RelayCommand(() => { IsDualVoice = false; ActiveVoice = VoiceId.Harmony3; });
        SetDualCommand = new RelayCommand(() => { IsDualVoice = true;                                  });

        UndoCommand              = new RelayCommand(Undo,            () => _undoStack.Count > 0);
        RedoCommand              = new RelayCommand(Redo,            () => _redoStack.Count > 0);
        DeleteSelectedCommand    = new RelayCommand(DeleteSelected,  AnySelected);
        SelectAllCommand         = new RelayCommand(SelectAll);
        DuplicateSelectedCommand = new RelayCommand(DuplicateSelected, () => Notes.Any(n => n.IsSelected && IsNoteVisible(n)));
        CopyCommand              = new RelayCommand(CopySelected,    AnySelected);
        PasteCommand             = new RelayCommand(Paste,           () => _clipboard.Count > 0);
        ZoomInCommand            = new RelayCommand(() => HorizontalZoom *= 1.25);
        ZoomOutCommand           = new RelayCommand(() => HorizontalZoom /= 1.25);
        ResetZoomCommand         = new RelayCommand(() => { HorizontalZoom = 200.0; VerticalZoom = 14.0; });

        bool hasV0() => Notes.Any(n => n.Voice == VoiceId.Main);
        DupV0ToV1Command          = new RelayCommand(() => DuplicateV0To(VoiceId.Harmony1),      hasV0);
        DupV0ToV2Command          = new RelayCommand(() => DuplicateV0To(VoiceId.Harmony2),      hasV0);
        DupV0ToV3Command          = new RelayCommand(() => DuplicateV0To(VoiceId.Harmony3),      hasV0);
        DupV0ToBothCommand        = new RelayCommand(() => DuplicateV0ToBoth(),                  hasV0);
        DupV0ToV1ReplaceCommand   = new RelayCommand(() => ConfirmThenReplace(VoiceId.Harmony1), hasV0);
        DupV0ToV2ReplaceCommand   = new RelayCommand(() => ConfirmThenReplace(VoiceId.Harmony2), hasV0);
        DupV0ToV3ReplaceCommand   = new RelayCommand(() => ConfirmThenReplace(VoiceId.Harmony3), hasV0);
        DupV0ToBothReplaceCommand = new RelayCommand(() => ConfirmThenReplace(null),             hasV0);

        bool hasV0AndV1()   => hasV0() && Notes.Any(n => n.Voice == VoiceId.Harmony1);
        bool hasV0AndV2()   => hasV0() && Notes.Any(n => n.Voice == VoiceId.Harmony2);
        bool hasV0AndV3()   => hasV0() && Notes.Any(n => n.Voice == VoiceId.Harmony3);
        bool hasV0AndHarm() => hasV0() && Notes.Any(n => n.Voice.IsHarmony());
        SmartSyncV0ToV1Command   = new RelayCommand(() => SmartSyncFromV0(VoiceId.Harmony1), hasV0AndV1);
        SmartSyncV0ToV2Command   = new RelayCommand(() => SmartSyncFromV0(VoiceId.Harmony2), hasV0AndV2);
        SmartSyncV0ToV3Command   = new RelayCommand(() => SmartSyncFromV0(VoiceId.Harmony3), hasV0AndV3);
        SmartSyncV0ToBothCommand = new RelayCommand(() => SmartSyncFromV0Both(),             hasV0AndHarm);

        Notes.CollectionChanged += (_, _) => RaiseNoteCommands();

        SelectNextCommand   = new RelayCommand(() => SelectNext(+1));
        SelectPrevCommand   = new RelayCommand(() => SelectNext(-1));
        NudgeLeftCommand    = new RelayCommand(() => NudgeSelected(-1),     AnySelected);
        NudgeRightCommand   = new RelayCommand(() => NudgeSelected(+1),     AnySelected);
        TransposeUpCommand  = new RelayCommand(() => TransposeSelected(+1), AnySelected);
        TransposeDownCommand = new RelayCommand(() => TransposeSelected(-1), AnySelected);
        LengthenCommand     = new RelayCommand(() => ResizeSelected(+1),    AnySelected);
        ShortenCommand      = new RelayCommand(() => ResizeSelected(-1),    AnySelected);
        SplitAtCursorCommand = new RelayCommand(SplitAtCursor, () => Notes.Any(n => IsNoteVisible(n) && n.StartMs < _currentTimeMs - 20 && n.EndMs > _currentTimeMs + 20));
        JoinSelectedCommand = new RelayCommand(JoinSelected, () => Notes.Count(n => n.IsSelected) >= 2);
        MakeSlideCommand    = new RelayCommand(MakeSlide, AnySelected);
        RemoveSlideCommand  = new RelayCommand(RemoveSlide, AnySelected);
        EaseSlidesCommand   = new RelayCommand(EaseAllSlides);
        QuantizeCommand     = new RelayCommand(QuantizeSelected, AnySelected);
        EditLyricCommand    = new RelayCommand(() => { var n = SelectedNotes().Where(IsNoteVisible).MinBy(x => x.StartMs); if (n != null) RequestLyricEdit(n); }, AnySelected);
        PlaySelectionCommand = new RelayCommand(PlaySelection, () => AnySelected() && Playback is { IsLoaded: true });
        LoopSelectionCommand = new RelayCommand(LoopSelection, AnySelected);
        MoveToV0Command = new RelayCommand(() => MoveSelectedToVoice(VoiceId.Main),     AnySelected);
        MoveToV1Command = new RelayCommand(() => MoveSelectedToVoice(VoiceId.Harmony1), AnySelected);
        MoveToV2Command = new RelayCommand(() => MoveSelectedToVoice(VoiceId.Harmony2), AnySelected);
        MoveToV3Command = new RelayCommand(() => MoveSelectedToVoice(VoiceId.Harmony3), AnySelected);
        ToggleHelpCommand = new RelayCommand(() => ShowHelp = !ShowHelp);
        DetectPitchCommand = new RelayCommand(() => _ = DetectPitchAsync(), () => !IsDetectingPitch);
        HarmonyFromBackingCommand = new RelayCommand(HarmonyFromBacking);
        HarmonyThirdUpCommand    = new RelayCommand(() => HarmonyFromLead(+4));
        HarmonyThirdDownCommand  = new RelayCommand(() => HarmonyFromLead(-3));
        HarmonyFifthUpCommand    = new RelayCommand(() => HarmonyFromLead(+7));
        HarmonySixthDownCommand  = new RelayCommand(() => HarmonyFromLead(-9));
        HarmonyOctaveUpCommand   = new RelayCommand(() => HarmonyFromLead(+12));
        HarmonyOctaveDownCommand = new RelayCommand(() => HarmonyFromLead(-12));
        CheckCommand        = new RelayCommand(() => CheckRequested?.Invoke());
        LoadGhostCommand    = new RelayCommand(() => GhostRequested?.Invoke());
        ClearGhostCommand   = new RelayCommand(ClearGhost, () => HasGhost);
        TalkyCommand        = new RelayCommand(() => ToggleTalky('#'), AnySelected);
        TalkySoftCommand    = new RelayCommand(() => ToggleTalky('^'), AnySelected);
        StretchUpCommand    = new RelayCommand(() => StretchSelection(1.25), AnySelected);
        StretchDownCommand  = new RelayCommand(() => StretchSelection(0.8),  AnySelected);
        DistributeCommand   = new RelayCommand(DistributeEvenly, AnySelected);
        RemoveTinyCommand   = new RelayCommand(() => RemoveTinyNotes());
        MergeCloseCommand   = new RelayCommand(() => MergeCloseNotes());
        ExtendToNextCommand = new RelayCommand(() => ExtendToNext());
        NewPhraseCommand    = new RelayCommand(NewPhrase);
        SplitPhraseCommand  = new RelayCommand(SplitPhraseAtCursor);
        DeletePhraseCommand = new RelayCommand(DeletePhraseAtCursor);
        RegenPhrasesCommand = new RelayCommand(RegeneratePhrases);
        PrevPhraseCommand   = new RelayCommand(() => GoToPhrase(-1));
        NextPhraseCommand   = new RelayCommand(() => GoToPhrase(+1));
        LoopPhraseCommand   = new RelayCommand(LoopCurrentPhrase);
        SnapPitchCommand   = new RelayCommand(SnapPitchToVoice, () => HasPitch && AnySelected());
        SnapEdgesCommand   = new RelayCommand(SnapEdgesToVoice, () => HasPitch && AnySelected());
    }

    // ── note editing commands (toolbar / keys / context menu) ─────────

    public ICommand SelectNextCommand { get; }
    public ICommand SelectPrevCommand { get; }
    public ICommand NudgeLeftCommand { get; }
    public ICommand NudgeRightCommand { get; }
    public ICommand TransposeUpCommand { get; }
    public ICommand TransposeDownCommand { get; }
    public ICommand LengthenCommand { get; }
    public ICommand ShortenCommand { get; }
    public ICommand SplitAtCursorCommand { get; }
    public ICommand JoinSelectedCommand { get; }
    public ICommand MakeSlideCommand { get; }
    public ICommand RemoveSlideCommand { get; }
    public ICommand EaseSlidesCommand { get; }
    public ICommand QuantizeCommand { get; }
    public ICommand EditLyricCommand { get; }
    public ICommand PlaySelectionCommand { get; }
    public ICommand LoopSelectionCommand { get; }
    public ICommand MoveToV0Command { get; }
    public ICommand MoveToV1Command { get; }
    public ICommand MoveToV2Command { get; }
    public ICommand MoveToV3Command { get; }
    public ICommand ToggleHelpCommand { get; }

    private bool _showHelp;
    /// <summary>The shortcut panel on the right (F1 / «? Ayuda»).</summary>
    public bool ShowHelp { get => _showHelp; set { _showHelp = value; OnPropertyChanged(); } }

    /// <summary>Asks the view to scroll a note into view (Tab / context menu).</summary>
    public event Action<PianoRollNote>? EnsureVisibleRequested;

    private string _hoverInfo = "";
    /// <summary>What the mouse is over, for the status bar.</summary>
    public string HoverInfo { get => _hoverInfo; set { if (_hoverInfo != value) { _hoverInfo = value; OnPropertyChanged(); } } }

    // ── What the last action did (status bar, clears itself) ──────────

    private string _actionInfo = "";
    private readonly System.Windows.Threading.DispatcherTimer _actionTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    /// <summary>Message about the last edit; empty most of the time.</summary>
    public string ActionInfo => _actionInfo;
    public bool HasActionInfo => _actionInfo.Length > 0;

    /// <summary>Says what just happened in the status bar; it clears itself after a few seconds.</summary>
    public void SetAction(string message)
    {
        _actionTimer.Stop();
        _actionInfo = message;
        OnPropertyChanged(nameof(ActionInfo));
        OnPropertyChanged(nameof(HasActionInfo));
        if (message.Length > 0) _actionTimer.Start();
    }

    private static string Count(int n) => n == 1 ? L.T("1 nota") : L.F($"{n} notas");

    public int SelectedCount => Notes.Count(n => n.IsSelected);
    public string SelectionInfo
    {
        get
        {
            var sel = Notes.Where(n => n.IsSelected).ToList();
            if (sel.Count == 0) return L.T("Nada seleccionado");
            if (sel.Count == 1)
            {
                var n = sel[0];
                return L.F($"«{(n.Lyric.Length > 0 ? n.Lyric : L.T("sin letra"))}» · {PitchName(n.Pitch)} · {MidiLyricService.FormatMs(n.StartMs)} · {n.DurationMs:0} ms · {VoiceConfig.GetShortLabel(n.Voice)}");
            }
            return L.F($"{sel.Count} notas seleccionadas ({MidiLyricService.FormatMs(sel.Min(n => n.StartMs))} – {MidiLyricService.FormatMs(sel.Max(n => n.EndMs))})");
        }
    }

    private static readonly string[] NoteNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    public static string PitchName(int midi) => $"{NoteNames[((midi % 12) + 12) % 12]}{midi / 12 - 1}";

    /// <summary>Selects the next / previous visible note in time relative to the selection (or the cursor).</summary>
    public void SelectNext(int direction)
    {
        var visible = Notes.Where(IsNoteVisible).OrderBy(n => n.StartMs).ThenBy(n => n.Pitch).ToList();
        if (visible.Count == 0) return;
        var sel = visible.Where(n => n.IsSelected).ToList();
        PianoRollNote? target;
        if (sel.Count == 0)
            target = direction > 0 ? visible.FirstOrDefault(n => n.StartMs >= _currentTimeMs) ?? visible[^1]
                                   : visible.LastOrDefault(n => n.StartMs <= _currentTimeMs) ?? visible[0];
        else
        {
            var anchor = direction > 0 ? sel.MaxBy(n => n.StartMs)! : sel.MinBy(n => n.StartMs)!;
            int i = visible.IndexOf(anchor) + direction;
            target = i >= 0 && i < visible.Count ? visible[i] : anchor;
        }
        if (target is null) return;
        foreach (var n in Notes) n.IsSelected = false;
        target.IsSelected = true;
        RaiseSelectionCommands();
        EnsureVisibleRequested?.Invoke(target);
    }

    /// <summary>Lengthens (+n) or shortens (−n) the end of the selected notes by n grid steps.</summary>
    public void ResizeSelected(int steps, bool pushUndo = true)
    {
        var selected = Notes.Where(n => n.IsSelected).ToList();
        if (selected.Count == 0 || steps == 0) return;
        if (pushUndo) PushUndo();
        int direction = Math.Sign(steps);
        foreach (var n in selected)
        {
            double end = n.EndMs;
            for (int k = 0; k < Math.Abs(steps); k++)
                end = _grid.Step(end, _snapToGrid ? _snapDivision : 16, direction);
            if (end <= n.StartMs + 20) end = n.StartMs + 20;
            n.DurationMs = Math.Max(20, end - n.StartMs);
        }
        OnPropertyChanged(nameof(SelectionInfo));
    }

    /// <summary>
    /// Splits the note under the playhead (the selected one if several) at the cursor: the first
    /// half keeps the lyric, the second becomes a «+» (the game slides into it) until it gets its own.
    /// </summary>
    public void SplitAtCursor()
    {
        double t = _currentTimeMs;
        var candidates = Notes.Where(n => IsNoteVisible(n) && n.StartMs < t - 20 && n.EndMs > t + 20).ToList();
        if (candidates.Count == 0) return;
        var note = candidates.FirstOrDefault(n => n.IsSelected) ?? candidates.FirstOrDefault(n => n.Voice == EditVoice) ?? candidates[0];
        PushUndo();
        double cut = SnapTime(t);
        if (cut <= note.StartMs + 20 || cut >= note.EndMs - 20) cut = t;
        var second = note.Clone();
        second.StartMs = cut;
        second.DurationMs = note.EndMs - cut;
        second.Lyric = "+";
        note.DurationMs = cut - note.StartMs;
        foreach (var n in Notes) n.IsSelected = false;
        second.IsSelected = true;
        Notes.Add(second);
        SetAction(L.F($"Nota dividida en {MidiLyricService.FormatMs(cut)} · la segunda mitad es «+» (sigue la sílaba)"));
        BulkNotesChanged?.Invoke();
        OnPropertyChanged(nameof(SelectionInfo));
    }

    /// <summary>Merges the selected notes of each voice into one (first lyric, first pitch, last end).</summary>
    public void JoinSelected()
    {
        var groups = Notes.Where(n => n.IsSelected).GroupBy(n => n.Voice).Where(g => g.Count() >= 2).ToList();
        if (groups.Count == 0) return;
        PushUndo();
        foreach (var g in groups)
        {
            var ordered = g.OrderBy(n => n.StartMs).ToList();
            var first = ordered[0];
            first.DurationMs = ordered.Max(n => n.EndMs) - first.StartMs;
            if (first.Lyric.Length == 0) first.Lyric = ordered.Select(n => n.Lyric).FirstOrDefault(l => l.Length > 0 && l != "+") ?? "";
            foreach (var n in ordered.Skip(1)) Notes.Remove(n);
            first.IsSelected = true;
        }
        SetAction(L.F($"{groups.Sum(g => g.Count())} notas unidas en {Count(groups.Count)}"));
        BulkNotesChanged?.Invoke();
        OnPropertyChanged(nameof(SelectionInfo));
    }

    /// <summary>Moves the start (and end) of every selected note onto the grid.</summary>
    public void QuantizeSelected()
    {
        var selected = Notes.Where(n => n.IsSelected).ToList();
        if (selected.Count == 0) return;
        PushUndo();
        int div = _snapDivision;
        foreach (var n in selected.OrderBy(n => n.StartMs))
        {
            double start = _grid.Snap(n.StartMs, div);
            double end = _grid.Snap(n.EndMs, div);
            if (end <= start) end = _grid.Step(start, div, +1);
            n.StartMs = start;
            n.DurationMs = end - start;
        }
        OnPropertyChanged(nameof(SelectionInfo));
    }

    /// <summary>Changes the voice of the selected notes (they stay selected in their new voice).</summary>
    public void MoveSelectedToVoice(VoiceId voice)
    {
        var selected = Notes.Where(n => n.IsSelected && n.Voice != voice).ToList();
        if (selected.Count == 0) return;
        PushUndo();
        foreach (var n in selected) n.Voice = voice;
        SetAction(L.F($"{Count(selected.Count)} movidas a {VoiceConfig.GetShortLabel(voice)}"));
        if (!_isDualVoice && voice != _activeVoice) { if (voice == VoiceId.Main) ActiveVoice = VoiceId.Main; else IsDualVoice = true; }
        BulkNotesChanged?.Invoke();
        OnPropertyChanged(nameof(SelectionInfo));
    }

    /// <summary>Plays from just before the first selected note.</summary>
    public void PlaySelection()
    {
        var sel = Notes.Where(n => n.IsSelected).ToList();
        if (sel.Count == 0 || Playback is null) return;
        Seek(Math.Max(0, sel.Min(n => n.StartMs) - 300));
        if (!Playback.IsPlaying) Playback.PlayPauseCommand.Execute(null);
    }

    /// <summary>Loops the time span of the selection (and starts playing it).</summary>
    public void LoopSelection()
    {
        var sel = Notes.Where(n => n.IsSelected).ToList();
        if (sel.Count == 0) return;
        LoopStartMs = Math.Max(0, sel.Min(n => n.StartMs) - 200);
        LoopEndMs = sel.Max(n => n.EndMs) + 200;
        IsLoopEnabled = true;
        if (Playback is { IsLoaded: true }) PlaySelection();
    }

    private void RaiseNoteCommands()
    {
        foreach (var c in new[] { DupV0ToV1Command, DupV0ToV2Command, DupV0ToV3Command, DupV0ToBothCommand,
                                  DupV0ToV1ReplaceCommand, DupV0ToV2ReplaceCommand, DupV0ToV3ReplaceCommand, DupV0ToBothReplaceCommand,
                                  SmartSyncV0ToV1Command, SmartSyncV0ToV2Command, SmartSyncV0ToV3Command, SmartSyncV0ToBothCommand })
            (c as RelayCommand)?.RaiseCanExecuteChanged();
        RaiseSelectionCommands();
    }

    public void RaiseSelectionCommands()
    {
        (DeleteSelectedCommand    as RelayCommand)?.RaiseCanExecuteChanged();
        (DuplicateSelectedCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (CopyCommand              as RelayCommand)?.RaiseCanExecuteChanged();
        foreach (var c in new ICommand?[] { NudgeLeftCommand, NudgeRightCommand, TransposeUpCommand, TransposeDownCommand, LengthenCommand, ShortenCommand,
                                            SplitAtCursorCommand, JoinSelectedCommand, MakeSlideCommand, RemoveSlideCommand, QuantizeCommand, EditLyricCommand, PlaySelectionCommand, LoopSelectionCommand,
                                            MoveToV0Command, MoveToV1Command, MoveToV2Command, MoveToV3Command, _degreeUp, _degreeDown })
            (c as RelayCommand)?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(SelectionInfo));
        OnPropertyChanged(nameof(SelectedCount));
    }

    // ── Mouse tool ────────────────────────────────────────────────────

    /// <summary>What a click on empty space does: select (rubber band), draw a note, or pan the view.</summary>
    public RollTool Tool
    {
        get => _tool;
        set { _tool = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsSelectTool)); OnPropertyChanged(nameof(IsDrawTool)); OnPropertyChanged(nameof(IsPanTool)); }
    }
    public bool IsSelectTool { get => _tool == RollTool.Select; set { if (value) Tool = RollTool.Select; else OnPropertyChanged(); } }
    public bool IsDrawTool   { get => _tool == RollTool.Draw;   set { if (value) Tool = RollTool.Draw;   else OnPropertyChanged(); } }
    public bool IsPanTool    { get => _tool == RollTool.Pan;    set { if (value) Tool = RollTool.Pan;    else OnPropertyChanged(); } }

    /// <summary>While moving or resizing, snap to the start / end / pitch of the nearest note of another voice.</summary>
    public bool MagnetToOtherVoices { get => _magnet; set { _magnet = value; OnPropertyChanged(); } }

    /// <summary>
    /// The notes of another voice a dragged note may snap to (visible voices excluded from the drag
    /// itself): starts and ends in ms, pitches — the control picks the closest within tolerance.
    /// </summary>
    public IEnumerable<PianoRollNote> MagnetCandidates(PianoRollNote dragged, double fromMs, double toMs) =>
        _magnet ? Notes.Where(n => n.Voice != dragged.Voice && !n.IsSelected && n.EndMs >= fromMs && n.StartMs <= toMs) : [];

    // ── Listening: the synth plays a voice's notes along with the song ──

    public bool ListenV0 { get => _listen[0]; set { _listen[0] = value; OnPropertyChanged(); PushSynthNotes(); } }
    public bool ListenV1 { get => _listen[1]; set { _listen[1] = value; OnPropertyChanged(); PushSynthNotes(); } }
    public bool ListenV2 { get => _listen[2]; set { _listen[2] = value; OnPropertyChanged(); PushSynthNotes(); } }
    public bool ListenV3 { get => _listen[3]; set { _listen[3] = value; OnPropertyChanged(); PushSynthNotes(); } }
    public bool AnyListen => _listen.Any(x => x);

    // ── Reference chart: another notes.mid drawn behind ───────────────

    /// <summary>A note of the chart used as a reference (drawn dim, never edited).</summary>
    public readonly record struct GhostNote(double StartMs, double DurationMs, int Pitch, VoiceId Voice);

    private List<GhostNote> _ghost = [];
    private bool _showGhost = true;
    private string _ghostLabel = "";

    public IReadOnlyList<GhostNote> GhostNotes => _ghost;
    public bool HasGhost => _ghost.Count > 0;
    public bool ShowGhost { get => _showGhost; set { _showGhost = value; OnPropertyChanged(); } }
    public string GhostLabel { get => _ghostLabel; private set { _ghostLabel = value; OnPropertyChanged(); } }

    /// <summary>Asks the host to pick the other chart (it owns the file dialog).</summary>
    public event Action? GhostRequested;
    public ICommand LoadGhostCommand { get; private set; } = null!;
    public ICommand ClearGhostCommand { get; private set; } = null!;

    public void SetGhost(IEnumerable<GhostNote> notes, string label)
    {
        _ghost = notes.OrderBy(n => n.StartMs).ToList();
        GhostLabel = label;
        ShowGhost = true;
        OnPropertyChanged(nameof(GhostNotes));
        OnPropertyChanged(nameof(HasGhost));
        SetAction(_ghost.Count > 0
            ? L.F($"Referencia: {label} ({_ghost.Count} notas detrás, no se tocan)")
            : L.F($"{label} no tiene notas de voz"));
    }

    public void ClearGhost()
    {
        _ghost = [];
        GhostLabel = "";
        OnPropertyChanged(nameof(GhostNotes));
        OnPropertyChanged(nameof(HasGhost));
        SetAction(L.T("Referencia quitada"));
    }

    // ── Teleprompter: the line being sung, syllable by syllable ───────

    private bool _showKaraoke = true;
    private VocalPhrase? _karaokePhrase;
    private List<PianoRollNote> _karaokeNotes = [];
    private string _karBefore = "", _karCurrent = "", _karAfter = "", _karLabel = "";

    /// <summary>Show the line that is being sung above the roll.</summary>
    public bool ShowKaraoke
    {
        get => _showKaraoke;
        set { _showKaraoke = value; OnPropertyChanged(); OnPropertyChanged(nameof(KaraokeVisibility)); }
    }
    public System.Windows.Visibility KaraokeVisibility =>
        _showKaraoke ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    /// <summary>The line split in three: what was already sung, the syllable now, and the rest.</summary>
    public string KaraokeBefore { get => _karBefore; private set { _karBefore = value; OnPropertyChanged(); } }
    public string KaraokeCurrent { get => _karCurrent; private set { _karCurrent = value; OnPropertyChanged(); } }
    public string KaraokeAfter { get => _karAfter; private set { _karAfter = value; OnPropertyChanged(); } }
    public string KaraokeLabel { get => _karLabel; private set { _karLabel = value; OnPropertyChanged(); } }

    /// <summary>A syllable as the game shows it: the charting marks are not part of the word.</summary>
    public static string PlainSyllable(string lyric)
    {
        if (string.IsNullOrEmpty(lyric)) return "";
        var s = lyric.Trim();
        if (s == "+") return "";
        s = s.TrimEnd('#', '^', '*', '%', '$');
        s = s.Replace("§", " ");
        if (s.EndsWith('=')) return s[..^1] + "-";
        if (s.EndsWith('-')) return s[..^1];
        return s;
    }

    private static bool JoinsNext(string lyric)
    {
        var s = (lyric ?? "").Trim().TrimEnd('#', '^', '*', '%', '$');
        return s.EndsWith('-') || s.EndsWith('=');
    }

    private void UpdateKaraoke()
    {
        if (!_showKaraoke) return;
        var phrase = PhraseAt(_currentTimeMs);
        if (!ReferenceEquals(phrase, _karaokePhrase))
        {
            _karaokePhrase = phrase;
            _karaokeNotes = phrase is null
                ? []
                : Notes.Where(n => n.Voice == PhraseVoice && n.StartMs >= phrase.StartMs - 1 && n.StartMs <= phrase.EndMs + 1)
                       .OrderBy(n => n.StartMs).ToList();
        }
        if (_karaokeNotes.Count == 0)
        {
            KaraokeBefore = ""; KaraokeCurrent = ""; KaraokeAfter = "";
            KaraokeLabel = phrase is null ? L.T("— fuera de frase —") : L.T("— frase sin letra —");
            return;
        }

        int current = -1;
        for (int i = 0; i < _karaokeNotes.Count; i++)
        {
            var n = _karaokeNotes[i];
            if (_currentTimeMs >= n.StartMs - 60 && _currentTimeMs < n.EndMs + 60) { current = i; break; }
            if (n.StartMs > _currentTimeMs) break;
            current = i;                                    // the last one that already started
        }

        var before = new System.Text.StringBuilder();
        var after = new System.Text.StringBuilder();
        string now = "";
        for (int i = 0; i < _karaokeNotes.Count; i++)
        {
            string text = PlainSyllable(_karaokeNotes[i].Lyric);
            if (text.Length == 0) continue;
            string piece = text + (JoinsNext(_karaokeNotes[i].Lyric) ? "" : " ");
            if (i < current) before.Append(piece);
            else if (i == current) now = piece;
            else after.Append(piece);
        }
        KaraokeBefore = before.ToString();
        KaraokeCurrent = now;
        KaraokeAfter = after.ToString();
        KaraokeLabel = VoiceConfig.GetShortLabel(PhraseVoice);
    }

    // ── Playing speed (same pitch) ────────────────────────────────────

    private float _speed = 1f;

    /// <summary>1 = normal, 0.75 and 0.5 for fast lines. The pitch does not change.</summary>
    public float PlaybackSpeed
    {
        get => _speed;
        set
        {
            _speed = Math.Clamp(value, 0.25f, 2f);
            if (Playback is not null) Playback.PlaybackSpeed = _speed;
            OnPropertyChanged(); OnPropertyChanged(nameof(SpeedLabel));
            OnPropertyChanged(nameof(IsSpeed100)); OnPropertyChanged(nameof(IsSpeed75)); OnPropertyChanged(nameof(IsSpeed50));
            SetAction(_speed >= 0.999f ? L.T("Velocidad normal") : L.F($"Velocidad {Math.Round(_speed * 100)} % (el tono no cambia)"));
        }
    }
    public string SpeedLabel => $"{Math.Round(_speed * 100)} %";
    public bool IsSpeed100 { get => Math.Abs(_speed - 1f) < 0.01f; set { if (value) PlaybackSpeed = 1f; } }
    public bool IsSpeed75  { get => Math.Abs(_speed - 0.75f) < 0.01f; set { if (value) PlaybackSpeed = 0.75f; } }
    public bool IsSpeed50  { get => Math.Abs(_speed - 0.5f) < 0.01f; set { if (value) PlaybackSpeed = 0.5f; } }

    // ── Metronome ─────────────────────────────────────────────────────

    private bool _metronome;
    private float _clickVolume = 0.5f;

    /// <summary>A click on every beat while the song plays (the grid of the chart, not the audio).</summary>
    public bool Metronome
    {
        get => _metronome;
        set
        {
            _metronome = value;
            OnPropertyChanged();
            PushBeats();
            if (Playback is not null) Playback.ClickVolume = value ? _clickVolume : 0f;
            SetAction(value ? L.T("Metrónomo encendido (sigue la rejilla del chart)") : L.T("Metrónomo apagado"));
        }
    }

    public float ClickVolume
    {
        get => _clickVolume;
        set
        {
            _clickVolume = Math.Clamp(value, 0f, 1f);
            OnPropertyChanged(); OnPropertyChanged(nameof(ClickVolumeLabel));
            if (_metronome && Playback is not null) Playback.ClickVolume = _clickVolume;
        }
    }
    public string ClickVolumeLabel => $"{Math.Round(_clickVolume * 100)} %";

    /// <summary>Hands the player every beat of the song so the click lands on the grid.</summary>
    private void PushBeats()
    {
        if (Playback is null) return;
        if (!_metronome) { Playback.SetBeats([]); return; }
        var beats = _grid.Lines(0, SongEndMs, 4)
                         .Where(l => l.IsBeat || l.IsBar)
                         .Select(l => (l.Ms, l.IsBar))
                         .ToList();
        Playback.SetBeats(beats);
    }

    /// <summary>Synth fader (the notes played as tones), linear 0–1.</summary>
    public float SynthVolume
    {
        get => _synthVolume;
        set
        {
            _synthVolume = Math.Clamp(value, 0f, 1f); OnPropertyChanged(); OnPropertyChanged(nameof(SynthVolumeLabel));
            if (_playback is not null) _playback.SynthVolume = _synthVolume;
            if (_preview is not null) _preview.Volume = _synthVolume;
        }
    }
    public string SynthVolumeLabel => $"{Math.Round(_synthVolume * 100)} %";

    /// <summary>The app-wide master fader (shared with the main window).</summary>
    public float MasterVolume
    {
        get => AudioMixer.MasterVolume;
        set { AudioMixer.MasterVolume = value; OnPropertyChanged(); OnPropertyChanged(nameof(MasterVolumeLabel)); }
    }
    public string MasterVolumeLabel => $"{Math.Round(AudioMixer.MasterVolume * 100)} %";

    private static int VoiceIndex(VoiceId v) => v switch { VoiceId.Main => 0, VoiceId.Harmony1 => 1, VoiceId.Harmony2 => 2, _ => 3 };

    /// <summary>Hands the synth the notes of the voices being listened to (debounced after edits).</summary>
    public void PushSynthNotes()
    {
        if (_playback is null) return;
        OnPropertyChanged(nameof(AnyListen));
        _playback.SetSynthNotes(AnyListen
            ? Notes.Where(n => _listen[VoiceIndex(n.Voice)]).GroupBy(n => n.Voice)
                   .SelectMany(g => SynthNote.Voice(g.Select(n => (n.StartMs, n.EndMs, n.Pitch, n.Lyric))))
            : []);
    }

    private void QueueSynthRefresh()
    {
        if (!AnyListen) return;
        _synthTimer.Stop(); _synthTimer.Start();
    }

    private void OnNotesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null) foreach (PianoRollNote n in e.OldItems) n.PropertyChanged -= OnNotePropertyChanged;
        if (e.NewItems is not null) foreach (PianoRollNote n in e.NewItems) n.PropertyChanged += OnNotePropertyChanged;
        if (e.Action == NotifyCollectionChangedAction.Reset) foreach (var n in Notes) { n.PropertyChanged -= OnNotePropertyChanged; n.PropertyChanged += OnNotePropertyChanged; }
        QueueSynthRefresh();
    }

    private void OnNotePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PianoRollNote.StartMs) or nameof(PianoRollNote.DurationMs) or nameof(PianoRollNote.Pitch) or nameof(PianoRollNote.Voice))
            QueueSynthRefresh();
    }

    /// <summary>Sounds a pitch on its own (a click on the piano keys, a selected note) even while paused.</summary>
    public void PreviewPitch(int midi, double ms = 350)
    {
        try
        {
            _preview ??= new NotePreviewPlayer { Volume = _synthVolume };
            _preview.Play(midi, ms);
        }
        catch { _preview = null; }
    }

    private void OnMixerChanged()
    {
        OnPropertyChanged(nameof(MasterVolume));
        OnPropertyChanged(nameof(MasterVolumeLabel));
    }

    /// <summary>The editor is closing: free the preview player and stop listening to the shared mixer.</summary>
    public void DisposePreview()
    {
        _preview?.Dispose();
        _preview = null;
        _synthTimer.Stop();
        _actionTimer.Stop();
        AudioMixer.Changed -= OnMixerChanged;
    }

    // ── Loop points ───────────────────────────────────────────────────

    public ICommand SetLoopACommand { get; }
    public ICommand SetLoopBCommand { get; }
    public ICommand ClearLoopCommand { get; }

    /// <summary>A = loop start at the playhead, B = loop end; setting both turns the loop on.</summary>
    public void SetLoopPoint(bool isA)
    {
        double t = _currentTimeMs;
        if (isA) { LoopStartMs = t; if (LoopEndMs <= t) LoopEndMs = 0; }
        else     { LoopEndMs = t; if (LoopStartMs >= t) LoopStartMs = 0; }
        if (LoopEndMs > LoopStartMs) IsLoopEnabled = true;
        OnPropertyChanged(nameof(LoopLabel));
    }
    public string LoopLabel => LoopEndMs > LoopStartMs
        ? $"{MidiLyricService.FormatMs(LoopStartMs)} – {MidiLyricService.FormatMs(LoopEndMs)}" : L.T("sin tramo");

    // ── Playback ──────────────────────────────────────────────────────

    private EditorPlaybackViewModel? _playback;

    /// <summary>This editor's own audio instance (set by the host when audio exists).</summary>
    public EditorPlaybackViewModel? Playback
    {
        get => _playback;
        set { _playback = value; OnPropertyChanged(); UpdateScrollbarMetrics(); if (value is not null) { value.SynthVolume = _synthVolume; PushSynthNotes(); } }
    }

    // ── Notes ─────────────────────────────────────────────────────────

    /// <summary>All notes across all voices — the piano roll filters by voice for display.</summary>
    public ObservableCollection<PianoRollNote> Notes { get; } = [];

    private List<VocalPhrase> _phrases = [];

    /// <summary>
    /// Phrase markers, drawn as a strip under the ruler and editable there. The game only shows and
    /// scores what is inside a phrase, so they matter as much as the notes.
    /// </summary>
    public IReadOnlyList<VocalPhrase> Phrases
    {
        get => _phrases;
        set { _phrases = value?.ToList() ?? []; OnPropertyChanged(); }
    }

    /// <summary>Raised when the phrases changed, so the host writes them into the song (with undo).</summary>
    public event Action? PhrasesChanged;

    /// <summary>Whose phrases the strip edits: the active voice (V1 while «Todas» is on).</summary>
    public VoiceId PhraseVoice => _isDualVoice ? VoiceId.Harmony1 : _activeVoice;

    /// <summary>The phrase of the edited voice at that moment, if any.</summary>
    public VocalPhrase? PhraseAt(double ms) => _phrases.FirstOrDefault(p => p.Voice == PhraseVoice && p.Contains(ms));

    private IEnumerable<VocalPhrase> VoicePhrases => _phrases.Where(p => p.Voice == PhraseVoice).OrderBy(p => p.StartMs);

    /// <summary>Adds a phrase object the strip is dragging into existence (no save yet).</summary>
    public void AddPhraseObject(VocalPhrase phrase) { _phrases.Add(phrase); OnPropertyChanged(nameof(Phrases)); }

    /// <summary>Removes a phrase (no save yet).</summary>
    public void RemovePhraseObject(VocalPhrase phrase) { _phrases.Remove(phrase); OnPropertyChanged(nameof(Phrases)); }

    /// <summary>Tells the host to save the phrases and says what happened.</summary>
    public void CommitPhrases(string message)
    {
        _phrases = _phrases.OrderBy(p => p.Voice).ThenBy(p => p.StartMs).ToList();
        OnPropertyChanged(nameof(Phrases));
        PhrasesChanged?.Invoke();
        if (message.Length > 0) SetAction(message);
    }

    /// <summary>A phrase over the selected notes (or around the cursor when nothing is selected).</summary>
    public void NewPhrase()
    {
        var sel = SelectedNotes().Where(IsNoteVisible).ToList();
        double start, end;
        if (sel.Count > 0)
        {
            start = sel.Min(n => n.StartMs) - VocalPhrase.PadMs;
            end = sel.Max(n => n.EndMs) + VocalPhrase.PadMs;
        }
        else
        {
            // around the playhead: the notes of this voice within 2 s, else a 2 s phrase
            var near = Notes.Where(n => n.Voice == PhraseVoice && n.EndMs > _currentTimeMs - 2000 && n.StartMs < _currentTimeMs + 2000).ToList();
            start = near.Count > 0 ? near.Min(n => n.StartMs) - VocalPhrase.PadMs : _currentTimeMs;
            end = near.Count > 0 ? near.Max(n => n.EndMs) + VocalPhrase.PadMs : _currentTimeMs + 2000;
        }
        start = Math.Max(0, start);
        foreach (var overlap in _phrases.Where(p => p.Voice == PhraseVoice && p.StartMs < end && p.EndMs > start).ToList())
        {
            start = Math.Min(start, overlap.StartMs);
            end = Math.Max(end, overlap.EndMs);
            _phrases.Remove(overlap);
        }
        _phrases.Add(new VocalPhrase { Voice = PhraseVoice, StartMs = start, EndMs = end });
        CommitPhrases(L.F($"Frase de {MidiLyricService.FormatMs(start)} a {MidiLyricService.FormatMs(end)} ({VoiceConfig.GetShortLabel(PhraseVoice)})"));
    }

    /// <summary>Cuts the phrase under the playhead in two (the singer breathes there).</summary>
    public void SplitPhraseAtCursor()
    {
        if (PhraseAt(_currentTimeMs) is not { } p) { SetAction(L.T("No hay ninguna frase bajo el cursor.")); return; }
        double cut = _currentTimeMs;
        if (cut - p.StartMs < 120 || p.EndMs - cut < 120) { SetAction(L.T("Demasiado cerca del borde de la frase.")); return; }
        var second = p.Clone();
        second.StartMs = cut;
        second.SourceStartTick = -1; second.SourceEndTick = -1;
        p.EndMs = cut;
        p.SourceEndTick = -1;
        _phrases.Add(second);
        CommitPhrases(L.F($"Frase dividida en {MidiLyricService.FormatMs(cut)}"));
    }

    /// <summary>Removes the phrase under the playhead (its notes stay, but the game stops showing them).</summary>
    public void DeletePhraseAtCursor()
    {
        if (PhraseAt(_currentTimeMs) is not { } p) { SetAction(L.T("No hay ninguna frase bajo el cursor.")); return; }
        _phrases.Remove(p);
        CommitPhrases(L.F($"Frase borrada en {MidiLyricService.FormatMs(p.StartMs)}"));
    }

    /// <summary>Rebuilds the phrases of the edited voice from its notes (by silences).</summary>
    public void RegeneratePhrases()
    {
        var notes = Notes.Where(n => n.Voice == PhraseVoice)
                         .Select(n => new VocalNote { StartMs = n.StartMs, EndMs = n.EndMs, MidiPitch = n.Pitch, Text = n.Lyric, Voice = n.Voice })
                         .ToList();
        _phrases.RemoveAll(p => p.Voice == PhraseVoice);
        _phrases.AddRange(VocalPhrase.Generate(notes, PhraseVoice));
        CommitPhrases(L.F($"{VoicePhrases.Count()} frases nuevas en {VoiceConfig.GetShortLabel(PhraseVoice)} (por los silencios)"));
    }

    /// <summary>Moves the playhead to the previous / next phrase of the edited voice.</summary>
    public void GoToPhrase(int direction)
    {
        var list = VoicePhrases.ToList();
        if (list.Count == 0) { SetAction(L.T("Esta voz no tiene frases.")); return; }
        var target = direction > 0
            ? list.FirstOrDefault(p => p.StartMs > _currentTimeMs + 5)
            : list.LastOrDefault(p => p.StartMs < _currentTimeMs - 5);
        target ??= direction > 0 ? list[0] : list[^1];
        Seek(target.StartMs);
        SetAction(L.F($"Frase {list.IndexOf(target) + 1} de {list.Count} · {MidiLyricService.FormatMs(target.StartMs)}–{MidiLyricService.FormatMs(target.EndMs)}"));
    }

    /// <summary>Loops the phrase under the playhead (to fix it while listening to it over and over).</summary>
    public void LoopCurrentPhrase()
    {
        var p = PhraseAt(_currentTimeMs) ?? VoicePhrases.FirstOrDefault(x => x.StartMs >= _currentTimeMs);
        if (p is null) { SetAction(L.T("No hay ninguna frase aquí.")); return; }
        LoopStartMs = Math.Max(0, p.StartMs - 150);
        LoopEndMs = p.EndMs + 150;
        IsLoopEnabled = true;
        Seek(LoopStartMs);
        if (Playback is { IsLoaded: true, IsPlaying: false }) Playback.PlayPauseCommand.Execute(null);
        SetAction(L.F($"Repitiendo la frase {MidiLyricService.FormatMs(p.StartMs)}–{MidiLyricService.FormatMs(p.EndMs)}"));
    }

    // ── Voice selection ───────────────────────────────────────────────

    public VoiceId ActiveVoice
    {
        get => _activeVoice;
        set { _activeVoice = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveVoiceLabel)); FireVoiceActiveProps(); }
    }

    public string ActiveVoiceLabel => VoiceConfig.GetShortLabel(_activeVoice);

    /// <summary>When true V1+V2 are shown simultaneously; when false only ActiveVoice is shown.</summary>
    public bool IsDualVoice
    {
        get => _isDualVoice;
        set { _isDualVoice = value; OnPropertyChanged(); FireVoiceActiveProps(); }
    }

    // Radio-style toggles: setting true selects, setting false is ignored (TwoWay-bindable).
    public bool IsV0Active   { get => !_isDualVoice && _activeVoice == VoiceId.Main;     set { if (value) { IsDualVoice = false; ActiveVoice = VoiceId.Main; } else OnPropertyChanged(); } }
    public bool IsV1Active   { get => !_isDualVoice && _activeVoice == VoiceId.Harmony1; set { if (value) { IsDualVoice = false; ActiveVoice = VoiceId.Harmony1; } else OnPropertyChanged(); } }
    public bool IsV2Active   { get => !_isDualVoice && _activeVoice == VoiceId.Harmony2; set { if (value) { IsDualVoice = false; ActiveVoice = VoiceId.Harmony2; } else OnPropertyChanged(); } }
    public bool IsV3Active   { get => !_isDualVoice && _activeVoice == VoiceId.Harmony3; set { if (value) { IsDualVoice = false; ActiveVoice = VoiceId.Harmony3; } else OnPropertyChanged(); } }
    public bool IsDualActive { get => _isDualVoice; set { if (value) IsDualVoice = true; else OnPropertyChanged(); } }

    private void FireVoiceActiveProps()
    {
        OnPropertyChanged(nameof(IsV0Active));
        OnPropertyChanged(nameof(IsV1Active));
        OnPropertyChanged(nameof(IsV2Active));
        OnPropertyChanged(nameof(IsV3Active));
        OnPropertyChanged(nameof(IsDualActive));
        RaiseSelectionCommands();
    }

    /// <summary>Voice that receives new notes.</summary>
    public VoiceId EditVoice => _isDualVoice ? VoiceId.Harmony1 : _activeVoice;

    public bool IsNoteVisible(PianoRollNote note) =>
        _isDualVoice ? note.Voice.IsHarmony() : note.Voice == _activeVoice;

    // ── Tempo grid & snap ─────────────────────────────────────────────

    /// <summary>Musical grid from the MIDI tempo map (fixed BPM when unknown).</summary>
    public TempoGrid Grid
    {
        get => _grid;
        set { _grid = value; OnPropertyChanged(); OnPropertyChanged(nameof(BpmLabel)); }
    }

    public string BpmLabel => $"{_grid.BpmAt(_currentTimeMs):F1} BPM";

    public bool SnapToGrid
    {
        get => _snapToGrid;
        set { _snapToGrid = value; OnPropertyChanged(); }
    }

    /// <summary>Grid division: 4 = 1/4, 8 = 1/8, 16 = 1/16, 12 = 1/8T, 24 = 1/16T, 32 = 1/32.</summary>
    public int SnapDivision
    {
        get => _snapDivision;
        set { _snapDivision = Math.Clamp(value, 1, 64); OnPropertyChanged(); }
    }

    public double SnapTime(double ms) => _snapToGrid ? _grid.Snap(ms, _snapDivision) : ms;

    /// <summary>Default length for a clicked note: one grid step.</summary>
    public double DefaultNoteLengthMs(double atMs)
    {
        int div = _snapToGrid ? _snapDivision : 16;
        return Math.Max(30, _grid.Step(atMs, div, +1) - _grid.SnapFloor(atMs, div));
    }

    /// <summary>Tempo used for the beat grid when no tempo map is available.</summary>
    public double BeatsPerMinute
    {
        get => _beatsPerMinute;
        set { _beatsPerMinute = value > 0 ? value : 120.0; OnPropertyChanged(); }
    }

    public int BeatsPerMeasure
    {
        get => _beatsPerMeasure;
        set { _beatsPerMeasure = Math.Max(1, value); OnPropertyChanged(); }
    }

    // ── Zoom & scroll ─────────────────────────────────────────────────

    /// <summary>Pixels per second of audio.</summary>
    public double HorizontalZoom
    {
        get => _horizontalZoom;
        set { _horizontalZoom = Math.Clamp(value, 30, 2000); OnPropertyChanged(); UpdateScrollbarMetrics(); }
    }

    /// <summary>Pixels per semitone.</summary>
    public double VerticalZoom
    {
        get => _verticalZoom;
        set { _verticalZoom = Math.Clamp(value, 6, 40); OnPropertyChanged(); }
    }

    /// <summary>Time in ms at the left edge of the viewport.</summary>
    public double ScrollOffsetMs
    {
        get => _scrollOffsetMs;
        set { _scrollOffsetMs = Math.Max(0, value); OnPropertyChanged(); }
    }

    /// <summary>Semitones scrolled down from pitch 108 (C8). 0 = C8 at top, 88 = A0 at top.</summary>
    public double ScrollOffsetPitch
    {
        get => _scrollOffsetPitch;
        set { _scrollOffsetPitch = Math.Clamp(value, 0, 88); OnPropertyChanged(); }
    }

    public double ScrollbarMaximum      { get; private set; } = 300_000;
    public double ScrollbarViewportSize { get; private set; } = 5_000;

    private void UpdateScrollbarMetrics()
    {
        double pxMs = _horizontalZoom / 1000.0;
        ScrollbarMaximum      = SongEndMs;
        ScrollbarViewportSize = pxMs > 0 ? Math.Max(100, _viewportWidthPx / pxMs) : 5_000;
        OnPropertyChanged(nameof(ScrollbarMaximum));
        OnPropertyChanged(nameof(ScrollbarViewportSize));
    }

    /// <summary>Content width in px — set by the control on every size change.</summary>
    public double ViewportWidthPx
    {
        get => _viewportWidthPx;
        set { if (Math.Abs(_viewportWidthPx - value) < 0.5) return; _viewportWidthPx = value; UpdateScrollbarMetrics(); }
    }

    /// <summary>Total audio duration in ms (0 when unknown).</summary>
    public double TotalDurationMs
    {
        get => _totalDurationMs;
        set { _totalDurationMs = Math.Max(0, value); OnPropertyChanged(); UpdateScrollbarMetrics(); }
    }

    public double SongEndMs =>
        Playback is { TotalTimeMs: > 0 } pb ? pb.TotalTimeMs
        : _totalDurationMs > 0 ? _totalDurationMs
        : Notes.Select(n => n.EndMs).DefaultIfEmpty(0).Max() + 5000;

    /// <summary>Scrolls vertically so <paramref name="pitch"/> is roughly centred.</summary>
    public void CenterOnPitch(double pitch)
    {
        const int top = 108;
        double visible = 30;
        ScrollOffsetPitch = Math.Clamp(top - pitch - visible / 2.0, 0, 88);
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
            UpdateKaraoke();
            OnPropertyChanged();
            OnPropertyChanged(nameof(BpmLabel));
            OnPropertyChanged(nameof(PlaybackProgress));
            AutoScrollToPlayhead();
        }
    }

    // ── Waveform strip ────────────────────────────────────────────────

    private string[] _audioPaths = [];
    private bool _showWaveform = true;
    private WaveformData? _waveform;
    private string _waveformLabel = "";
    private string? _waveformPath;

    // ── The pitch that is really sung (curve behind the notes) ────────

    private PitchTrack? _pitchLead;
    private PitchTrack? _pitchBacking;
    private bool _showPitch = true;
    private bool _pitchBusy;
    private string _pitchInfo = "";

    /// <summary>The song's work folder (<c>.mle</c>), where the engine caches what it hears.</summary>
    public string? WorkDir { get; set; }

    /// <summary>Curve of the lead voice (<c>f0_lead</c> / <c>f0_vocals</c>).</summary>
    public PitchTrack? PitchLead => _pitchLead;
    /// <summary>Curve of the backing voices (<c>f0_backing</c>): the one to chart V2 / V3 against.</summary>
    public PitchTrack? PitchBacking => _pitchBacking;
    public bool HasPitch => _pitchLead is not null || _pitchBacking is not null;

    /// <summary>Draw the curve behind the notes.</summary>
    public bool ShowPitch
    {
        get => _showPitch;
        set { _showPitch = value; OnPropertyChanged(); }
    }

    public bool IsDetectingPitch
    {
        get => _pitchBusy;
        private set { _pitchBusy = value; OnPropertyChanged(); (DetectPitchCommand as RelayCommand)?.RaiseCanExecuteChanged(); }
    }

    /// <summary>What the detector is doing right now (status bar).</summary>
    public string PitchInfo
    {
        get => _pitchInfo;
        private set { _pitchInfo = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasPitchInfo)); }
    }
    public bool HasPitchInfo => _pitchInfo.Length > 0;

    public ICommand DetectPitchCommand { get; }
    public ICommand HarmonyFromBackingCommand { get; }
    public ICommand HarmonyThirdUpCommand { get; }
    public ICommand HarmonyThirdDownCommand { get; }
    public ICommand HarmonyFifthUpCommand { get; }
    public ICommand HarmonySixthDownCommand { get; }
    public ICommand HarmonyOctaveUpCommand { get; }
    public ICommand HarmonyOctaveDownCommand { get; }
    /// <summary>Asks the host for «Revisar las voces» (it owns the song and the window).</summary>
    public event Action? CheckRequested;
    public ICommand CheckCommand { get; }
    public ICommand TalkyCommand { get; }
    public ICommand TalkySoftCommand { get; }
    public ICommand StretchUpCommand { get; }
    public ICommand StretchDownCommand { get; }
    public ICommand DistributeCommand { get; }
    public ICommand RemoveTinyCommand { get; }
    public ICommand MergeCloseCommand { get; }
    public ICommand ExtendToNextCommand { get; }
    public ICommand NewPhraseCommand { get; }
    public ICommand SplitPhraseCommand { get; }
    public ICommand DeletePhraseCommand { get; }
    public ICommand RegenPhrasesCommand { get; }
    public ICommand PrevPhraseCommand { get; }
    public ICommand NextPhraseCommand { get; }
    public ICommand LoopPhraseCommand { get; }
    public ICommand SnapPitchCommand { get; }
    public ICommand SnapEdgesCommand { get; }

    /// <summary>Loads the caches the engine already wrote for this song (free, no GPU).</summary>
    public void LoadPitchCaches()
    {
        if (WorkDir is null || !Directory.Exists(WorkDir)) return;
        _pitchLead = PitchTrack.Load(Path.Combine(WorkDir, "f0_lead.json"), L.T("Voz principal"))
                  ?? PitchTrack.Load(Path.Combine(WorkDir, "f0_vocals.json"), L.T("Voz"));
        _pitchBacking = PitchTrack.Load(Path.Combine(WorkDir, "f0_backing.json"), L.T("Coros / 2.ª voz"));
        OnPropertyChanged(nameof(PitchLead));
        OnPropertyChanged(nameof(PitchBacking));
        OnPropertyChanged(nameof(HasPitch));
        RaisePitchCommands();
    }

    private void RaisePitchCommands()
    {
        (SnapPitchCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (SnapEdgesCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    /// <summary>Which curve belongs to a voice: V2 / V3 follow the backing when there is one.</summary>
    public PitchTrack? CurveFor(VoiceId voice) =>
        voice is VoiceId.Harmony2 or VoiceId.Harmony3 ? _pitchBacking ?? _pitchLead : _pitchLead ?? _pitchBacking;

    /// <summary>Runs the engine to hear this song's pitch (separating the voice first if needed).</summary>
    private async Task DetectPitchAsync()
    {
        if (WorkDir is null) { SetAction(L.T("Esta canción no tiene carpeta de trabajo.")); return; }
        if (!VocalAiEnvironment.IsInstalled)
        {
            SetAction(L.T("Falta el motor de IA: instálalo desde IA → Instalar la IA y vuelve a intentarlo."));
            return;
        }
        IsDetectingPitch = true;
        try
        {
            Directory.CreateDirectory(WorkDir);
            var report = new Progress<VocalAiProgress>(p => PitchInfo = p.Message);

            string? voice = new[] { "lead.wav", "vocals.wav" }
                .Select(f => Path.Combine(WorkDir, f)).FirstOrDefault(File.Exists);
            voice ??= _audioPaths.FirstOrDefault(p =>
                Path.GetFileNameWithoutExtension(p).StartsWith("vocals", StringComparison.OrdinalIgnoreCase) &&
                !VocalAiRunner.IsSilent(p));
            if (voice is null)
            {
                var mix = _audioPaths.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).Equals("song", StringComparison.OrdinalIgnoreCase))
                          ?? _audioPaths.FirstOrDefault();
                if (mix is null) { SetAction(L.T("Esta canción no tiene audio que escuchar.")); return; }
                voice = Path.Combine(WorkDir, "vocals.wav");
                PitchInfo = L.T("Separando la voz de la mezcla…");
                await VocalAiRunner.SeparateVocalsAsync(mix, voice, report, CancellationToken.None);
            }

            bool isLead = Path.GetFileNameWithoutExtension(voice).Equals("lead", StringComparison.OrdinalIgnoreCase);
            PitchInfo = L.T("Escuchando el tono de la voz…");
            await VocalAiRunner.PitchAsync(voice, Path.Combine(WorkDir, isLead ? "f0_lead.json" : "f0_vocals.json"), report, CancellationToken.None);

            var backing = Path.Combine(WorkDir, "backing.wav");
            if (File.Exists(backing))
            {
                PitchInfo = L.T("Escuchando los coros…");
                await VocalAiRunner.PitchAsync(backing, Path.Combine(WorkDir, "f0_backing.json"), report, CancellationToken.None);
            }

            LoadPitchCaches();
            ShowPitch = true;
            SetAction(HasPitch
                ? L.T("Tono detectado: la línea del canto ya se ve detrás de las notas.")
                : L.T("El detector no encontró voz en el audio."));
        }
        catch (Exception ex)
        {
            SetAction(L.X("No se pudo detectar el tono: {0}", ex.Message));
            AppLog.Error("roll pitch", ex);
        }
        finally { IsDetectingPitch = false; PitchInfo = ""; }
    }

    // ── Fine editing: spoken syllables, stretching, cleaning up ───────

    /// <summary>
    /// Marks the selected syllables as spoken (talky): «#» is the hard one (the game scores the
    /// rhythm, not the pitch) and «^» the permissive one. Pressing it again takes the mark away.
    /// </summary>
    public void ToggleTalky(char mark)
    {
        var sel = SelectedNotes().Where(IsNoteVisible).ToList();
        if (sel.Count == 0) return;
        PushUndo();
        int on = 0, off = 0;
        foreach (var n in sel)
        {
            string text = (n.Lyric ?? "").TrimEnd();
            if (text.Length == 0) continue;
            if (text.EndsWith(mark)) { n.Lyric = text[..^1]; off++; }
            else { n.Lyric = text.TrimEnd('#', '^') + mark; on++; }
        }
        BulkNotesChanged?.Invoke();
        SetAction(on > 0
            ? L.F($"{Count(on)} marcadas como habladas («{mark}»): el juego puntúa el ritmo, no el tono")
            : L.F($"{Count(off)} ya no son habladas"));
    }

    /// <summary>Stretches or squeezes the selection in time, keeping where it starts.</summary>
    public void StretchSelection(double factor)
    {
        var sel = SelectedNotes().Where(IsNoteVisible).OrderBy(n => n.StartMs).ToList();
        if (sel.Count == 0) return;
        double origin = sel[0].StartMs;
        PushUndo();
        foreach (var n in sel)
        {
            n.StartMs = origin + (n.StartMs - origin) * factor;
            n.DurationMs = Math.Max(30, n.DurationMs * factor);
        }
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"Selección {(factor > 1 ? L.T("estirada") : L.T("encogida"))} al {Math.Round(factor * 100)} % ({Count(sel.Count)})"));
    }

    /// <summary>Spreads the selected notes evenly between the first start and the last end.</summary>
    public void DistributeEvenly()
    {
        var sel = SelectedNotes().Where(IsNoteVisible).OrderBy(n => n.StartMs).ToList();
        if (sel.Count < 3) { SetAction(L.T("Selecciona al menos tres notas para repartirlas.")); return; }
        double start = sel[0].StartMs, end = sel[^1].EndMs;
        double step = (end - start) / sel.Count;
        PushUndo();
        for (int i = 0; i < sel.Count; i++)
        {
            sel[i].StartMs = start + i * step;
            sel[i].DurationMs = Math.Max(40, step * 0.9);
        }
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"{Count(sel.Count)} repartidas por igual entre {MidiLyricService.FormatMs(start)} y {MidiLyricService.FormatMs(end)}"));
    }

    /// <summary>Deletes the notes that are too short to be sung (on the selection, or the whole voice).</summary>
    public void RemoveTinyNotes(double minMs = 60)
    {
        var scope = SelectedNotes().Where(IsNoteVisible).ToList();
        if (scope.Count == 0) scope = Notes.Where(IsNoteVisible).ToList();
        var tiny = scope.Where(n => n.DurationMs < minMs).ToList();
        if (tiny.Count == 0) { SetAction(L.F($"No hay notas de menos de {minMs:0} ms.")); return; }
        PushUndo();
        foreach (var n in tiny) Notes.Remove(n);
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"{Count(tiny.Count)} de menos de {minMs:0} ms borradas · Ctrl+Z deshace"));
    }

    /// <summary>Joins notes of the same voice separated by less than a few ms (chopped melismas).</summary>
    public void MergeCloseNotes(double gapMs = 40)
    {
        var scope = SelectedNotes().Where(IsNoteVisible).ToList();
        if (scope.Count == 0) scope = Notes.Where(IsNoteVisible).ToList();
        int merged = 0;
        PushUndo();
        foreach (var group in scope.GroupBy(n => n.Voice))
        {
            var list = group.OrderBy(n => n.StartMs).ToList();
            for (int i = list.Count - 1; i > 0; i--)
            {
                var prev = list[i - 1];
                var cur = list[i];
                bool continuation = (cur.Lyric ?? "").Trim() is "" or "+";
                if (cur.StartMs - prev.EndMs > gapMs || !continuation || cur.Pitch != prev.Pitch) continue;
                prev.DurationMs = cur.EndMs - prev.StartMs;
                Notes.Remove(cur);
                list.RemoveAt(i);
                merged++;
            }
        }
        if (merged == 0) { DiscardUndoIfUnchanged(); SetAction(L.F($"No había trozos pegados a menos de {gapMs:0} ms con el mismo tono.")); return; }
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"{merged} trozo{(merged == 1 ? "" : "s")} unido{(merged == 1 ? "" : "s")} a su nota"));
    }

    /// <summary>Stretches every note until the next one starts (no silence between syllables).</summary>
    public void ExtendToNext(double maxGapMs = 400)
    {
        var scope = SelectedNotes().Where(IsNoteVisible).ToList();
        if (scope.Count == 0) scope = Notes.Where(IsNoteVisible).ToList();
        int changed = 0;
        PushUndo();
        foreach (var group in scope.GroupBy(n => n.Voice))
        {
            var list = group.OrderBy(n => n.StartMs).ToList();
            for (int i = 0; i < list.Count - 1; i++)
            {
                double gap = list[i + 1].StartMs - list[i].EndMs;
                if (gap <= 1 || gap > maxGapMs) continue;
                if (VocalSlides.IsSlide(list[i + 1].Lyric) && list[i + 1].Pitch != list[i].Pitch) continue;    // the slope of a slide
                list[i].DurationMs = list[i + 1].StartMs - list[i].StartMs;
                changed++;
            }
        }
        if (changed == 0) { DiscardUndoIfUnchanged(); SetAction(L.T("No había huecos cortos que rellenar.")); return; }
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"{Count(changed)} alargadas hasta la siguiente"));
    }

    // ── Building a harmony (the hard part of a 2 / 3 voice chart) ─────

    /// <summary>
    /// Fills the voice being edited with V0's rhythm and words, but the pitch the backing voices
    /// actually sing there (the orange curve). Syllables where nobody harmonises are left out.
    /// </summary>
    public void HarmonyFromBacking()
    {
        var target = EditVoice;
        if (target == VoiceId.Main) { SetAction(L.T("Elige primero la armonía que quieres rellenar (V1, V2 o V3).")); return; }
        var curve = PitchBacking ?? PitchLead;
        if (curve is null) { SetAction(L.T("Primero pulsa «Detectar»: hace falta oír el tono de los coros.")); return; }
        var lead = Notes.Where(n => n.Voice == VoiceId.Main).OrderBy(n => n.StartMs).ToList();
        if (lead.Count == 0) { SetAction(L.T("V0 no tiene notas de las que copiar el ritmo y la letra.")); return; }

        PushUndo();
        foreach (var old in Notes.Where(n => n.Voice == target).ToList()) Notes.Remove(old);
        int made = 0, quiet = 0;
        foreach (var n in lead)
        {
            double midi = curve.MedianOf(n.StartMs, n.EndMs);
            if (double.IsNaN(midi) || curve.VoicedShare(n.StartMs, n.EndMs) < 0.4) { quiet++; continue; }
            Notes.Add(new PianoRollNote
            {
                Voice = target,
                StartMs = n.StartMs,
                DurationMs = n.DurationMs,
                Pitch = Math.Clamp((int)Math.Round(midi), 36, 84),
                Lyric = n.Lyric,
            });
            made++;
        }
        BulkNotesChanged?.Invoke();
        SetAction(L.X("{0}: {1} con el tono de los coros{2}. Revisa con la curva naranja.", VoiceConfig.GetShortLabel(target), Count(made), quiet > 0 ? L.F($" · {quiet} sílabas sin coro (no se copiaron)") : ""));
    }

    /// <summary>Fills the voice being edited with V0 transposed: a starting point for a harmony.</summary>
    public void HarmonyFromLead(int semitones)
    {
        var target = EditVoice;
        if (target == VoiceId.Main) { SetAction(L.T("Elige primero la armonía que quieres rellenar (V1, V2 o V3).")); return; }
        var lead = Notes.Where(n => n.Voice == VoiceId.Main).OrderBy(n => n.StartMs).ToList();
        if (lead.Count == 0) { SetAction(L.T("V0 no tiene notas.")); return; }

        PushUndo();
        foreach (var old in Notes.Where(n => n.Voice == target).ToList()) Notes.Remove(old);
        foreach (var n in lead)
            Notes.Add(new PianoRollNote
            {
                Voice = target,
                StartMs = n.StartMs,
                DurationMs = n.DurationMs,
                Pitch = Math.Clamp(n.Pitch + semitones, 36, 84),
                Lyric = n.Lyric,
            });
        BulkNotesChanged?.Invoke();
        SetAction(L.X("{0} = V0 {1}{2} semitonos ({3}). Con «Voz real» puedes afinarla sobre lo que se canta (botón «Afinar»).", VoiceConfig.GetShortLabel(target), semitones > 0 ? "+" : "", semitones, Count(lead.Count)));
    }

    /// <summary>Puts the selected notes on the pitch that is actually sung inside them.</summary>
    public void SnapPitchToVoice()
    {
        var sel = SelectedNotes().Where(IsNoteVisible).ToList();
        if (sel.Count == 0 || !HasPitch) return;
        PushUndo();
        int moved = 0, unheard = 0;
        foreach (var n in sel)
        {
            double m = CurveFor(n.Voice)?.MedianOf(n.StartMs, n.EndMs) ?? double.NaN;
            if (double.IsNaN(m)) { unheard++; continue; }
            int pitch = Math.Clamp((int)Math.Round(m), 36, 84);
            if (pitch != n.Pitch) { n.Pitch = pitch; moved++; }
        }
        BulkNotesChanged?.Invoke();
        SetAction(L.X("{0} afinadas con la voz{1}", Count(moved), unheard > 0 ? L.F($" · {unheard} sin voz clara, sin tocar") : ""));
    }

    /// <summary>Moves the start and the end of the selected notes onto the run that is sung there.</summary>
    public void SnapEdgesToVoice()
    {
        var sel = SelectedNotes().Where(IsNoteVisible).ToList();
        if (sel.Count == 0 || !HasPitch) return;
        PushUndo();
        int moved = 0, unheard = 0;
        foreach (var n in sel)
        {
            var run = CurveFor(n.Voice)?.RunAround(n.StartMs + Math.Min(60, n.DurationMs / 2));
            if (run is not { } r) { unheard++; continue; }
            double start = Math.Max(0, r.StartMs), end = Math.Max(start + 40, r.EndMs);
            if (Math.Abs(start - n.StartMs) > 5 || Math.Abs(end - n.EndMs) > 5) moved++;
            n.StartMs = start;
            n.DurationMs = end - start;
        }
        BulkNotesChanged?.Invoke();
        SetAction(L.X("{0} ajustadas al canto{1}", Count(moved), unheard > 0 ? L.F($" · {unheard} sin voz clara, sin tocar") : ""));
    }

    /// <summary>Audio files of the song; set by the host. The strip shows the vocal stem.</summary>
    public string[] AudioPaths
    {
        get => _audioPaths;
        set { _audioPaths = value ?? []; LoadWaveform(); }
    }

    public bool ShowWaveform
    {
        get => _showWaveform;
        set { _showWaveform = value; OnPropertyChanged(); OnPropertyChanged(nameof(WaveformVisibility)); }
    }
    public System.Windows.Visibility WaveformVisibility => _showWaveform ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public WaveformData? Waveform { get => _waveform; private set { _waveform = value; OnPropertyChanged(); } }
    public string WaveformLabel { get => _waveformLabel; private set { _waveformLabel = value; OnPropertyChanged(); } }

    /// <summary>Playhead as a fraction of the song, for the strip.</summary>
    public double PlaybackProgress => SongEndMs > 0 ? Math.Clamp(_currentTimeMs / SongEndMs, 0, 1) : 0;

    private void LoadWaveform()
    {
        var path = InstrumentAudio.VocalWaveformPath(_audioPaths);
        if (path is null) { Waveform = null; WaveformLabel = L.T("sin audio"); _waveformPath = null; return; }
        if (path == _waveformPath && _waveform is not null) return;
        _waveformPath = path;
        WaveformLabel = System.IO.Path.GetFileName(path);
        Waveform = null;
        WaveformService.LoadCached(path, data => { if (_waveformPath == path) Waveform = data; });
    }

    private void AutoScrollToPlayhead()
    {
        if (Playback is not { IsPlaying: true }) return;
        if (!_isFollowModeEnabled) return;
        if (_viewportWidthPx <= 0) return;

        double viewMs = _viewportWidthPx / (_horizontalZoom / 1000.0);
        if (_currentTimeMs < _scrollOffsetMs || _currentTimeMs > _scrollOffsetMs + viewMs * 0.6)
        {
            _scrollOffsetMs = Math.Max(0, _currentTimeMs - viewMs * 0.15);
            OnPropertyChanged(nameof(ScrollOffsetMs));
        }
    }

    public bool IsFollowModeEnabled
    {
        get => _isFollowModeEnabled;
        set { _isFollowModeEnabled = value; OnPropertyChanged(); }
    }

    // ── Loop ──────────────────────────────────────────────────────────

    public double LoopStartMs { get => _loopStartMs; set { _loopStartMs = Math.Max(0, value); OnPropertyChanged(); OnPropertyChanged(nameof(LoopLabel)); } }
    public double LoopEndMs   { get => _loopEndMs;   set { _loopEndMs   = Math.Max(0, value); OnPropertyChanged(); OnPropertyChanged(nameof(LoopLabel)); } }
    public bool   IsLoopEnabled { get => _isLoopEnabled; set { _isLoopEnabled = value; OnPropertyChanged(); } }

    // ── Seek / scrub ──────────────────────────────────────────────────

    public void Seek(double ms)
    {
        double t = Math.Clamp(ms, 0, SongEndMs);
        _currentTimeMs = t;
        OnPropertyChanged(nameof(CurrentTimeMs));
        OnPropertyChanged(nameof(BpmLabel));
        OnPropertyChanged(nameof(PlaybackProgress));
        // bring the playhead into view when the seek lands off-screen (waveform strip, Home/End…)
        double viewMs = _viewportWidthPx > 0 && _horizontalZoom > 0 ? _viewportWidthPx / (_horizontalZoom / 1000.0) : 0;
        if (viewMs > 0 && (t < _scrollOffsetMs || t > _scrollOffsetMs + viewMs * 0.9))
            ScrollOffsetMs = Math.Max(0, t - viewMs * 0.15);
        ((IPlaybackController?)Playback)?.SetPosition(t);
    }

    public void SeekRelative(double deltaMs) => Seek(_currentTimeMs + deltaMs);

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

    // ── Dirty / save / lyric editing hooks ───────────────────────────

    public bool IsDirty
    {
        get => _isDirty;
        set { _isDirty = value; OnPropertyChanged(); }
    }

    /// <summary>Raised by Ctrl+S — the host syncs and saves.</summary>
    public event Action? SaveRequested;
    public void RequestSave() => SaveRequested?.Invoke();

    /// <summary>Raised when the user wants to type the lyric of a note (double-click / F2 / Enter).</summary>
    public event Action<PianoRollNote>? LyricEditRequested;
    public void RequestLyricEdit(PianoRollNote note) => LyricEditRequested?.Invoke(note);

    /// <summary>Wired by the View to show a confirmation dialog.</summary>
    public Func<string, bool>? ConfirmRequested { get; set; }

    /// <summary>Raised after any bulk note mutation so the host can sync the song model.</summary>
    public event Action? BulkNotesChanged;

    // ── Commands ──────────────────────────────────────────────────────

    public ICommand ToggleFollowModeCommand  { get; }
    public ICommand ToggleLoopCommand        { get; }
    public ICommand SetV0Command             { get; }
    public ICommand SetV1Command             { get; }
    public ICommand SetV2Command             { get; }
    public ICommand SetV3Command             { get; }
    public ICommand SetDualCommand           { get; }
    public ICommand UndoCommand              { get; }
    public ICommand RedoCommand              { get; }
    public ICommand DeleteSelectedCommand    { get; }
    public ICommand SelectAllCommand         { get; }
    public ICommand DuplicateSelectedCommand { get; }
    public ICommand CopyCommand              { get; }
    public ICommand PasteCommand             { get; }
    public ICommand ZoomInCommand            { get; }
    public ICommand ZoomOutCommand           { get; }
    public ICommand ResetZoomCommand         { get; }
    public ICommand DupV0ToV1Command          { get; }
    public ICommand DupV0ToV2Command          { get; }
    public ICommand DupV0ToV3Command          { get; }
    public ICommand DupV0ToBothCommand        { get; }
    public ICommand DupV0ToV1ReplaceCommand   { get; }
    public ICommand DupV0ToV2ReplaceCommand   { get; }
    public ICommand DupV0ToV3ReplaceCommand   { get; }
    public ICommand DupV0ToBothReplaceCommand { get; }
    public ICommand SmartSyncV0ToV1Command    { get; }
    public ICommand SmartSyncV0ToV2Command    { get; }
    public ICommand SmartSyncV0ToV3Command    { get; }
    public ICommand SmartSyncV0ToBothCommand  { get; }

    // ── Undo / redo ───────────────────────────────────────────────────

    public void PushUndo()
    {
        _undoStack.Push(Notes.Select(n => n.Clone()).ToList());
        _redoStack.Clear();
        IsDirty = true;
        RaiseUndoRedoCanExecute();
    }

    /// <summary>Drops the last undo entry when nothing changed since it was pushed.</summary>
    public bool DiscardUndoIfUnchanged()
    {
        if (_undoStack.Count == 0) return false;
        var top = _undoStack.Peek();
        if (top.Count != Notes.Count) return false;
        for (int i = 0; i < top.Count; i++)
        {
            var a = top[i]; var b = Notes[i];
            if (a.StartMs != b.StartMs || a.DurationMs != b.DurationMs || a.Pitch != b.Pitch
                || a.Lyric != b.Lyric || a.Voice != b.Voice) return false;
        }
        _undoStack.Pop();
        RaiseUndoRedoCanExecute();
        return true;
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        _redoStack.Push(Notes.Select(n => n.Clone()).ToList());
        RestoreSnapshot(_undoStack.Pop());
        IsDirty = true;
        RaiseUndoRedoCanExecute();
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        _undoStack.Push(Notes.Select(n => n.Clone()).ToList());
        RestoreSnapshot(_redoStack.Pop());
        IsDirty = true;
        RaiseUndoRedoCanExecute();
    }

    private void RestoreSnapshot(List<PianoRollNote> snap)
    {
        Notes.Clear();
        foreach (var n in snap) Notes.Add(n);
    }

    private void RaiseUndoRedoCanExecute()
    {
        (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RedoCommand as RelayCommand)?.RaiseCanExecuteChanged();
        RaiseSelectionCommands();
    }

    // ── Selection & editing ───────────────────────────────────────────

    private bool AnySelected() => Notes.Any(n => n.IsSelected);

    public IEnumerable<PianoRollNote> SelectedNotes() => Notes.Where(n => n.IsSelected);

    public void ClearSelection()
    {
        foreach (var n in Notes) n.IsSelected = false;
        RaiseSelectionCommands();
    }

    public void SelectAll()
    {
        foreach (var n in Notes) n.IsSelected = IsNoteVisible(n);
        RaiseSelectionCommands();
    }

    /// <summary>Creates a selected note in the edit voice. Caller pushes undo.</summary>
    public PianoRollNote CreateNote(double startMs, int pitch, double durationMs)
    {
        var n = new PianoRollNote
        {
            Voice = EditVoice, StartMs = Math.Max(0, startMs), DurationMs = durationMs,
            Pitch = pitch, IsSelected = true,
        };
        Notes.Add(n);
        return n;
    }

    public void DeleteSelected()
    {
        var toRemove = Notes.Where(n => n.IsSelected).ToList();
        if (toRemove.Count == 0) return;
        PushUndo();
        foreach (var n in toRemove) Notes.Remove(n);
        SetAction(L.F($"{Count(toRemove.Count)} borradas · Ctrl+Z deshace"));
    }

    /// <summary>Duplicates the visible selection right after it (one grid step after the last note).</summary>
    public void DuplicateSelected()
    {
        var selected = Notes.Where(n => n.IsSelected && IsNoteVisible(n)).ToList();
        if (selected.Count == 0) return;
        PushUndo();
        double first = selected.Min(n => n.StartMs);
        double last  = selected.Max(n => n.EndMs);
        double offset = Math.Max(_grid.Step(last, _snapToGrid ? _snapDivision : 16, +1) - first, last - first);
        foreach (var n in Notes) n.IsSelected = false;
        foreach (var src in selected)
        {
            var copy = src.Clone();
            copy.StartMs   += offset;
            copy.IsSelected = true;
            Notes.Add(copy);
        }
        SetAction(L.F($"{Count(selected.Count)} duplicadas a partir de {MidiLyricService.FormatMs(first + offset)}"));
        BulkNotesChanged?.Invoke();
    }

    public void CopySelected()
    {
        _clipboard = Notes.Where(n => n.IsSelected).Select(n => n.Clone()).ToList();
        (PasteCommand as RelayCommand)?.RaiseCanExecuteChanged();
        if (_clipboard.Count > 0) SetAction(L.F($"{Count(_clipboard.Count)} copiadas · Ctrl+V las pega en el cursor"));
    }

    /// <summary>Pastes at the playhead (snapped) into the edit voice.</summary>
    public void Paste()
    {
        if (_clipboard.Count == 0) return;
        PushUndo();
        double origin = _clipboard.Min(n => n.StartMs);
        double shift  = SnapTime(_currentTimeMs) - origin;
        foreach (var n in Notes) n.IsSelected = false;
        foreach (var src in _clipboard)
        {
            var c = src.Clone();
            c.StartMs += shift;
            c.Voice = EditVoice;
            c.IsSelected = true;
            Notes.Add(c);
        }
        SetAction(L.F($"{Count(_clipboard.Count)} pegadas en {MidiLyricService.FormatMs(SnapTime(_currentTimeMs))} ({VoiceConfig.GetShortLabel(EditVoice)})"));
        BulkNotesChanged?.Invoke();
    }

    /// <summary>Shifts all selected notes in time (single undo across key repeats).</summary>
    public void MoveSelected(double deltaMs, bool pushUndo = true)
    {
        var selected = Notes.Where(n => n.IsSelected).ToList();
        if (selected.Count == 0) return;
        double minStart = selected.Min(n => n.StartMs);
        double actual   = deltaMs < 0 ? Math.Max(deltaMs, -minStart) : deltaMs;
        if (actual == 0) return;
        if (pushUndo) PushUndo();
        foreach (var n in selected) n.StartMs += actual;
    }

    /// <summary>Moves the selection to the previous/next grid line.</summary>
    public void NudgeSelected(int direction, bool pushUndo = true)
    {
        var selected = Notes.Where(n => n.IsSelected).ToList();
        if (selected.Count == 0) return;
        double anchor = selected.Min(n => n.StartMs);
        double target = _grid.Step(anchor, _snapToGrid ? _snapDivision : 16, direction);
        MoveSelected(target - anchor, pushUndo);
    }

    /// <summary>Transposes the selection by <paramref name="semitones"/>.</summary>
    public void TransposeSelected(int semitones, bool pushUndo = true)
    {
        var selected = Notes.Where(n => n.IsSelected).ToList();
        if (selected.Count == 0) return;
        if (selected.Any(n => n.Pitch + semitones < 36 || n.Pitch + semitones > 84))
        {
            SetAction(L.T("No se puede: la voz solo llega de C2 a C6"));
            return;
        }
        if (pushUndo) PushUndo();
        foreach (var n in selected) n.Pitch += semitones;
        EaseSlides(selected);
    }

    // ── Slides («+»: the syllable carries on at another pitch) ────────

    /// <summary>
    /// Gives a slope to the slides that have none among these notes and the ones next to them: the game
    /// draws it in the gap between the two notes. Where the voice moves, if its pitch was detected.
    /// </summary>
    public int EaseSlides(IReadOnlyCollection<PianoRollNote> around)
    {
        int n = 0;
        var touched = around.ToHashSet();
        foreach (var voice in around.Select(x => x.Voice).Distinct().ToList())
        {
            var sung = voice == VoiceId.Main ? PitchLead : null;
            foreach (var (p, x) in VocalSlides.Pairs(Notes.Where(z => z.Voice == voice).ToList(), z => z.StartMs, z => z.Lyric).ToList())
            {
                if (!touched.Contains(p) && !touched.Contains(x)) continue;
                if (VocalSlides.Slope(p.StartMs, p.EndMs, p.Pitch, x.StartMs, x.EndMs, x.Pitch, sung) is not { } s) continue;
                double end = x.EndMs;
                p.DurationMs = s.From - p.StartMs;
                x.StartMs = s.To;
                x.DurationMs = end - s.To;
                n++;
            }
        }
        return n;
    }

    /// <summary>
    /// The selected notes of each voice become one syllable that slides from pitch to pitch (one note alone
    /// is joined to the one before it). The words of the notes joined go to the first one.
    /// </summary>
    public void MakeSlide()
    {
        const double MaxGapMs = 500;
        var selected = SelectedNotes().Where(IsNoteVisible).ToList();
        if (selected.Count == 0) { SetAction(L.T("Elige las notas que se cantan de un tirón.")); return; }
        PushUndo();
        int made = 0;
        var changed = new List<PianoRollNote>();
        foreach (var group in selected.GroupBy(n => n.Voice))
        {
            var chosen = group.OrderBy(n => n.StartMs).ToList();
            if (chosen.Count == 1 && NextNote(chosen[0], -1) is { } before) chosen.Insert(0, before);
            var head = chosen[0];
            for (int i = 1; i < chosen.Count; i++)
            {
                var (prev, cur) = (chosen[i - 1], chosen[i]);
                if (cur.StartMs - prev.EndMs > MaxGapMs) { head = cur; continue; }
                if (!VocalSlides.IsSlide(cur.Lyric))
                {
                    var owner = head;
                    while (VocalSlides.IsSlide(owner.Lyric) && NextNote(owner, -1) is { } o) owner = o;
                    owner.Lyric = VocalSlides.JoinLyrics(owner.Lyric, cur.Lyric);
                    cur.Lyric = "+";
                    made++;
                }
                changed.Add(prev);
                changed.Add(cur);
            }
        }
        int eased = EaseSlides(changed);
        if (made + eased == 0) { DiscardUndoIfUnchanged(); SetAction(L.T("No hay nada que convertir: esas notas ya se deslizan o están demasiado lejos.")); return; }
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"{Count(Math.Max(made, eased))} en slide: la voz se desliza sin cortar la sílaba"));
        OnPropertyChanged(nameof(SelectionInfo));
    }

    /// <summary>The selected slides go back to one flat note at the pitch of the syllable they carry on.</summary>
    public void RemoveSlide()
    {
        var selected = SelectedNotes().Where(n => IsNoteVisible(n)).ToHashSet();
        PushUndo();
        int gone = 0;
        foreach (var group in Notes.Where(n => selected.Any(s => s.Voice == n.Voice)).GroupBy(n => n.Voice).ToList())
        {
            PianoRollNote? prev = null;
            foreach (var n in group.OrderBy(n => n.StartMs).ToList())
            {
                if (prev is not null && VocalSlides.IsSlide(n.Lyric) && (selected.Contains(n) || selected.Contains(prev)))
                {
                    prev.DurationMs = Math.Max(prev.EndMs, n.EndMs) - prev.StartMs;
                    prev.IsSelected = true;
                    selected.Add(prev);
                    Notes.Remove(n);
                    gone++;
                    continue;
                }
                prev = n;
            }
        }
        if (gone == 0) { DiscardUndoIfUnchanged(); SetAction(L.T("No hay slides en la selección.")); return; }
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"{gone} slide{(gone == 1 ? "" : "s")} quitado{(gone == 1 ? "" : "s")}: la sílaba queda en un solo tono"));
        OnPropertyChanged(nameof(SelectionInfo));
    }

    /// <summary>Slope for the slides of the selection, or of the voices on screen when nothing is selected.</summary>
    public void EaseAllSlides()
    {
        var scope = SelectedNotes().Where(IsNoteVisible).ToList();
        if (scope.Count == 0) scope = Notes.Where(IsNoteVisible).ToList();
        PushUndo();
        int n = EaseSlides(scope);
        if (n == 0) { DiscardUndoIfUnchanged(); SetAction(L.T("Todos los slides tienen ya su pendiente.")); return; }
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"{n} slide{(n == 1 ? "" : "s")} con pendiente · Ctrl+Z deshace"));
    }

    public void ScrollPitch(double delta) => ScrollOffsetPitch += delta;

    /// <summary>Next visible note after <paramref name="note"/> in time (for Tab while typing lyrics).</summary>
    public PianoRollNote? NextNote(PianoRollNote note, int direction) =>
        direction > 0
            ? Notes.Where(n => IsNoteVisible(n) && n.Voice == note.Voice && n.StartMs > note.StartMs).MinBy(n => n.StartMs)
            : Notes.Where(n => IsNoteVisible(n) && n.Voice == note.Voice && n.StartMs < note.StartMs).MaxBy(n => n.StartMs);

    /// <summary>Applies a lyric typed in the inline editor (one undo entry, only if it changed).</summary>
    public void SetLyric(PianoRollNote note, string lyric)
    {
        lyric ??= "";
        if (note.Lyric == lyric) return;
        PushUndo();
        note.Lyric = lyric;
    }

    // ── Duplicate V0 ─────────────────────────────────────────────────

    public void DuplicateV0To(VoiceId target, bool replace = false)
    {
        var sources = Notes.Where(n => n.Voice == VoiceId.Main).ToList();
        if (sources.Count == 0) return;

        PushUndo();
        foreach (var n in Notes) n.IsSelected = false;
        if (replace)
            foreach (var n in Notes.Where(n => n.Voice == target).ToList()) Notes.Remove(n);

        AddMissingCopies(sources, target);
        IsDualVoice = false;
        ActiveVoice = target;

        var firstMs = Notes.Where(n => n.Voice == target).Select(n => n.StartMs).DefaultIfEmpty(ScrollOffsetMs).Min();
        ScrollOffsetMs = Math.Max(0, firstMs - 2000);
        BulkNotesChanged?.Invoke();
    }

    public void DuplicateV0ToBoth(bool replace = false)
    {
        var sources = Notes.Where(n => n.Voice == VoiceId.Main).ToList();
        if (sources.Count == 0) return;

        PushUndo();
        foreach (var n in Notes) n.IsSelected = false;
        if (replace)
            foreach (var n in Notes.Where(n => n.Voice.IsHarmony()).ToList()) Notes.Remove(n);

        AddMissingCopies(sources, VoiceId.Harmony1);
        AddMissingCopies(sources, VoiceId.Harmony2);
        AddMissingCopies(sources, VoiceId.Harmony3);
        IsDualVoice = true;

        var firstMs = Notes.Where(n => n.Voice.IsHarmony())
                           .Select(n => n.StartMs).DefaultIfEmpty(ScrollOffsetMs).Min();
        ScrollOffsetMs = Math.Max(0, firstMs - 2000);
        BulkNotesChanged?.Invoke();
    }

    private void AddMissingCopies(IList<PianoRollNote> sources, VoiceId target)
    {
        var existing = Notes.Where(n => n.Voice == target)
                            .Select(n => (n.StartMs, n.EndMs, n.Pitch, n.Lyric)).ToHashSet();
        foreach (var src in sources)
        {
            if (!existing.Add((src.StartMs, src.EndMs, src.Pitch, src.Lyric))) continue;
            var copy = src.Clone();
            copy.Voice = target;
            copy.IsSelected = true;
            Notes.Add(copy);
        }
    }

    private void ConfirmThenReplace(VoiceId? target)
    {
        string label = target switch { VoiceId.Harmony1 => "V1", VoiceId.Harmony2 => "V2", VoiceId.Harmony3 => "V3", _ => "V1, V2 y V3" };
        string msg = L.F($"Se borrarán todas las notas de {label} y se reemplazarán con copias de V0.\n\n¿Continuar?");
        if (ConfirmRequested?.Invoke(msg) ?? true)
        {
            if (target is null) DuplicateV0ToBoth(replace: true);
            else                DuplicateV0To(target.Value, replace: true);
        }
    }

    // ── Smart Sync V0 → existing harmony notes ───────────────────────

    public void SmartSyncFromV0(VoiceId target)
    {
        var v0     = Notes.Where(n => n.Voice == VoiceId.Main).ToList();
        var tNotes = Notes.Where(n => n.Voice == target).ToList();
        if (v0.Count == 0 || tNotes.Count == 0) return;

        PushUndo();
        foreach (var n in Notes) n.IsSelected = false;
        ApplySmartSync(tNotes, v0);
        IsDualVoice = false;
        ActiveVoice = target;
        SetAction(L.F($"{VoiceConfig.GetShortLabel(target)} sincronizada con V0 ({Count(tNotes.Count)})"));
        BulkNotesChanged?.Invoke();
    }

    public void SmartSyncFromV0Both()
    {
        var v0 = Notes.Where(n => n.Voice == VoiceId.Main).ToList();
        var v1 = Notes.Where(n => n.Voice == VoiceId.Harmony1).ToList();
        var v2 = Notes.Where(n => n.Voice == VoiceId.Harmony2).ToList();
        var v3 = Notes.Where(n => n.Voice == VoiceId.Harmony3).ToList();
        if (v0.Count == 0 || (v1.Count == 0 && v2.Count == 0 && v3.Count == 0)) return;

        PushUndo();
        foreach (var n in Notes) n.IsSelected = false;
        ApplySmartSync(v1, v0);
        ApplySmartSync(v2, v0);
        ApplySmartSync(v3, v0);
        IsDualVoice = true;
        BulkNotesChanged?.Invoke();
    }

    private static void ApplySmartSync(IList<PianoRollNote> targets, IList<PianoRollNote> sources)
    {
        foreach (var t in targets)
        {
            var match = FindBestV0Match(t, sources);
            if (match is null) continue;
            t.Lyric      = match.Lyric;
            t.IsSelected = true;
        }
    }

    private static PianoRollNote? FindBestV0Match(PianoRollNote target, IList<PianoRollNote> v0)
    {
        var best = v0
            .Where(v => v.StartMs < target.EndMs && v.EndMs > target.StartMs)
            .MaxBy(v => Math.Min(v.EndMs, target.EndMs) - Math.Max(v.StartMs, target.StartMs));
        return best ?? v0.MinBy(v => Math.Abs(v.StartMs - target.StartMs));
    }

    // ── INotifyPropertyChanged ────────────────────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>What the left mouse button does on empty space of the piano roll.</summary>
public enum RollTool { Select, Draw, Pan }
