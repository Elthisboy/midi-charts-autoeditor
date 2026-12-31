using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MidiLyricEditor.Controls;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>One light of a channel (F M D X): lit when that difficulty has notes; pressing it shows it in the game view.</summary>
public sealed record DifficultyLight(string Letter, bool IsOn, string Tip, ICommand Show);

/// <summary>One line of the phrase list: where it starts, what is sung and its syllables, or what is wrong with it.</summary>
public sealed record PhraseLine(VoiceId Voice, double StartMs, double EndMs, string Time, string Text, string Info, bool HasWarning, string? Tip)
{
    public override string ToString() => $"{Time} {Text}";        // what a screen reader says
}

/// <summary>A line of «Antes de exportar».</summary>
public sealed record ExportWarning(string Time, string Part, string Text, double AtMs, bool IsVoice, bool CanFix);

/// <summary>The last strip: the volume of everything and what belongs to the whole song.</summary>
public sealed record GeneralChannel(MainViewModel Main);

/// <summary>A choice of «Así se juega» (an instrument with notes, or the voice).</summary>
public sealed record PreviewTab(string Name, InstrumentType? Instrument, bool IsSelected, ICommand Select);

/// <summary>A strip of the main window: a voice or an instrument, with its notes, its volume and its buttons.</summary>
public sealed class ChannelViewModel : INotifyPropertyChanged
{
    private int _count;
    private bool _isSelected;
    private IReadOnlyList<DifficultyLight> _lights = [];

    public required string Title { get; init; }
    public VoiceId? Voice { get; init; }
    public InstrumentType? Instrument { get; init; }
    public required StemSetAudio Audio { get; init; }
    public required ICommand SelectCommand { get; init; }
    public required ICommand EditCommand { get; init; }
    public required ICommand GenerateCommand { get; init; }
    public required ICommand ImportCommand { get; init; }

    public bool IsVoice => Voice is not null;
    /// <summary>The colour of the voice in the piano roll; instruments have none.</summary>
    public Brush? VoiceBrush
    {
        get
        {
            if (Voice is not { } v) return null;
            var b = new SolidColorBrush(VoiceConfig.GetColor(v));
            b.Freeze();
            return b;
        }
    }

    public int Count
    {
        get => _count;
        set { if (_count == value) return; _count = value; Changed(); Changed(nameof(CountText)); Changed(nameof(CountUnit)); Changed(nameof(HasNotes)); Changed(nameof(IsEmpty)); }
    }
    public bool HasNotes => _count > 0;
    public bool IsEmpty => _count == 0;
    public string CountText => _count > 0 ? _count.ToString() : "—";
    public string CountUnit => _count > 0 ? L.T("notas") : L.T("vacío");
    public IReadOnlyList<DifficultyLight> Lights { get => _lights; set { if (_lights.SequenceEqual(value)) return; _lights = value; Changed(); } }
    public bool IsSelected { get => _isSelected; set { if (_isSelected == value) return; _isSelected = value; Changed(); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// What the main window shows of the open song: its channels, its phrases, how it plays and what the checks
/// say. It is worked out from the song's notes shortly after they change, and only when a window asked for it
/// (<see cref="EnableBoard"/>): the songs built off-screen do not pay for it.
/// </summary>
public partial class MainViewModel
{
    private bool _boardOn, _boardPending;
    private DispatcherTimer? _checkTimer;
    private string? _boardSong;
    private TempoGrid? _boardGrid;

    /// <summary>Called by the window that shows the board.</summary>
    public void EnableBoard()
    {
        if (_boardOn) return;
        _boardOn = true;
        _checkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _checkTimer.Tick += (_, _) => { _checkTimer.Stop(); RunBoardChecks(); };
        _voiceManager.ActiveVoiceChanged += SelectVoiceChannel;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CurrentTimeMs)) BoardTick();
            else if (e.PropertyName == nameof(IsPlaying)) OnPropertyChanged(nameof(PreviewIsPlaying));
        };
        ScheduleBoard();
    }

    /// <summary>Several edits in a row cost one update.</summary>
    private void ScheduleBoard()
    {
        if (!_boardOn || _boardPending) return;
        _boardPending = true;
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => { _boardPending = false; RefreshBoard(); });
    }

    internal void RefreshBoard()
    {
        if (!_service.IsLoaded) { _boardSong = null; Channels.Clear(); PhraseLines.Clear(); return; }
        _boardGrid = BuildTempoGrid();
        RefreshChannels();
        BoardNotes = Notes.Where(n => n.EndMs > n.StartMs)
            .Select(n => new PreviewNote(n.StartMs, n.EndMs, n.MidiPitch, n.Voice, false, n.Text ?? "")).ToList();
        OnPropertyChanged(nameof(BoardGrid));
        OnPropertyChanged(nameof(HasNoAudio));
        RefreshPhraseLines();
        RefreshPreview();
        BoardTick();
        _checkTimer?.Stop();
        _checkTimer?.Start();
    }

    // ── the time screen ───────────────────────────────────────────────

    private string _barLabel = "1.1", _tempoLabel = "120", _clock = "0:00.000";
    public string BarLabel { get => _barLabel; private set { if (_barLabel == value) return; _barLabel = value; OnPropertyChanged(); } }
    public string TempoLabel { get => _tempoLabel; private set { if (_tempoLabel == value) return; _tempoLabel = value; OnPropertyChanged(); } }
    public string Clock { get => _clock; private set { if (_clock == value) return; _clock = value; OnPropertyChanged(); } }
    public TempoGrid? BoardGrid => _boardGrid;

    private void BoardTick()
    {
        double ms = CurrentTimeMs;
        Clock = MidiLyricService.FormatMs(ms);
        if (_boardGrid is { } g)
        {
            BarLabel = g.Label(ms + 1);                     // a beat that falls on 0.9999 reads as the beat
            TempoLabel = g.BpmAt(ms).ToString("0.#");
        }
        UpdateCurrentPhrase(ms);
        if (IsPreviewInstrument && _preview is { } p && Math.Abs(p.CurrentTimeMs - ms) > 0.01) p.Seek(ms);
    }

    // ── channels ──────────────────────────────────────────────────────

    public ObservableCollection<ChannelViewModel> Channels { get; } = [];
    /// <summary>The channels and, last, «General».</summary>
    public IReadOnlyList<object> Strips { get => _strips; private set { _strips = value; OnPropertyChanged(); } }
    private IReadOnlyList<object> _strips = [];
    public bool HasNoAudio => _service.IsLoaded && LoadedAudioPaths.Length == 0;

    /// <summary>The instrument the next «Generar instrumentos» window starts with (null = its usual choice).</summary>
    public InstrumentType? GenerateFocus { get; set; }
    /// <summary>The instrument the next instrument editor opens on (null = the one with most notes).</summary>
    private InstrumentType? _editFocus;

    private static string VoiceTitle(VoiceId v) => v == VoiceId.Main ? L.T("Voz") : L.F($"Armonía {(int)v}");

    private void RefreshChannels()
    {
        var voices = new[] { VoiceId.Main }.Concat(VoiceIds.Harmonies.Where(v => Notes.Any(n => n.Voice == v))).ToList();
        var have = Channels.Where(c => c.Voice is not null).Select(c => c.Voice!.Value).ToList();
        if (Channels.Count == 0 || !have.SequenceEqual(voices))
        {
            Channels.Clear();
            foreach (var v in voices) Channels.Add(VoiceChannel(v));
            foreach (var t in InstrumentTracks) Channels.Add(InstrumentChannel(t.Instrument));
            Strips = [.. Channels, new GeneralChannel(this)];
            SelectVoiceChannel();
        }
        foreach (var c in Channels)
        {
            if (c.Voice is { } v) c.Count = Notes.Count(n => n.Voice == v);
            else if (c.Instrument is { } i)
            {
                var track = InstrumentTracks.First(t => t.Instrument == i);
                var best = track.NotesByDifficulty[Difficulty.Expert].Count;
                c.Count = best > 0 ? best : track.NotesByDifficulty.Values.Max(l => l.Count);
                c.Lights = Enum.GetValues<Difficulty>().OrderBy(d => d)
                    .Select(d => Light(i, d, track.NotesByDifficulty[d].Count)).ToList();
            }
        }
    }

    private readonly Dictionary<(InstrumentType, Difficulty), ICommand> _showLight = [];

    private DifficultyLight Light(InstrumentType i, Difficulty d, int count)
    {
        if (!_showLight.TryGetValue((i, d), out var show))
            _showLight[(i, d)] = show = new RelayCommand(() => ShowInPreview(i, d));
        return new DifficultyLight(InstrumentCheck.Letter(d) switch { "E" when !L.IsEnglish => "F", "H" when !L.IsEnglish => "D", var l => l }, count > 0,
            count > 0 ? L.F($"{SongSummary.DiffName(d)}: {count} notas. Pulsa para verla en «Así se juega»") : L.F($"{SongSummary.DiffName(d)}: vacía"), show);
    }

    private ChannelViewModel VoiceChannel(VoiceId v) => new()
    {
        Title = VoiceTitle(v), Voice = v, Audio = StemSetAudio.Vocals,
        SelectCommand = new RelayCommand(() => WorkOnVoice(v)),
        EditCommand = new RelayCommand(() => { WorkOnVoice(v); OpenMidiEditorCommand.Execute(null); }),
        GenerateCommand = new RelayCommand(() => { WorkOnVoice(v); GenerateVocalAiCommand.Execute(null); }),
        ImportCommand = new RelayCommand(() => { WorkOnVoice(v); ImportVocalMidiCommand.Execute(null); }),
    };

    private ChannelViewModel InstrumentChannel(InstrumentType i) => new()
    {
        Title = InstrumentMeta.DisplayName(i), Instrument = i, Audio = InstrumentAudio.For(i),
        SelectCommand = new RelayCommand(() => ShowInPreview(i, null)),
        EditCommand = new RelayCommand(() => { _editFocus = i; OpenInstrumentEditorCommand.Execute(null); }),
        GenerateCommand = new RelayCommand(() => { GenerateFocus = i; GenerateChartAiCommand.Execute(null); }),
        ImportCommand = ImportPartsCommand,
    };

    /// <summary>The voice whose phrases and syllables are shown and edited.</summary>
    private void WorkOnVoice(VoiceId v)
    {
        if (_voiceManager.IsDualMode && v != VoiceId.Main) { _voiceManager.ActiveVoice = v; return; }
        _voiceManager.Mode = v == VoiceId.Main ? VoiceMode.Single : VoiceMode.Harmony;
        _voiceManager.ActiveVoice = v;
        SelectVoiceChannel();
    }

    private void SelectVoiceChannel()
    {
        foreach (var c in Channels) c.IsSelected = c.Voice == _voiceManager.ActiveVoice;
        OnPropertyChanged(nameof(BoardVoice));
    }

    public VoiceId BoardVoice => _voiceManager.ActiveVoice;

    // ── phrases ───────────────────────────────────────────────────────

    private IReadOnlyList<PreviewNote>? _boardNotes;
    /// <summary>Every voice, for the piano roll of the main window.</summary>
    public IReadOnlyList<PreviewNote>? BoardNotes { get => _boardNotes; private set { _boardNotes = value; OnPropertyChanged(); } }

    public ObservableCollection<PhraseLine> PhraseLines { get; } = [];
    private PhraseLine? _currentPhrase;

    /// <summary>The phrase being sung. Choosing another (arrow keys) goes to it.</summary>
    public PhraseLine? CurrentPhrase
    {
        get => _currentPhrase;
        set
        {
            if (value is null || ReferenceEquals(value, _currentPhrase)) return;
            GoToPhrase(value);
        }
    }

    public void GoToPhrase(PhraseLine line)
    {
        _currentPhrase = line;
        OnPropertyChanged(nameof(CurrentPhrase));
        if (Events.FirstOrDefault(e => e.Voice == line.Voice && e.StartMs >= line.StartMs - 1 && e.StartMs <= line.EndMs + 1) is { } first) SelectedEvent = first;
        if (_audio.IsLoaded) SeekToMs(line.StartMs);
        else CurrentTimeMs = line.StartMs;
    }

    private void UpdateCurrentPhrase(double ms)
    {
        int lo = 0, hi = PhraseLines.Count - 1, at = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (PhraseLines[mid].StartMs <= ms + 1) { at = mid; lo = mid + 1; } else hi = mid - 1;
        }
        var now = at >= 0 ? PhraseLines[at] : null;
        if (ReferenceEquals(now, _currentPhrase)) return;
        _currentPhrase = now;
        OnPropertyChanged(nameof(CurrentPhrase));
    }

    private static readonly Dictionary<string, string> ShortWarnings = new()
    {
        ["short"] = L.T("nota muy corta"), ["overlap"] = L.T("notas solapadas"), ["outside"] = L.T("fuera de frase"), ["range"] = L.T("tono fuera de rango"),
        ["nolyric"] = L.T("nota sin letra"), ["emptyphrase"] = L.T("frase vacía"), ["phraseoverlap"] = L.T("se solapa con otra"), ["harmphrase"] = L.T("fuera de las frases de V1"),
    };

    private void RefreshPhraseLines()
    {
        VoiceId[] shown = _voiceManager.IsDualMode ? VoiceIds.Harmonies.ToArray() : [_voiceManager.ActiveVoice];
        var issues = _vocalIssues.Where(i => i.Level != CheckLevel.Info && ShortWarnings.ContainsKey(i.Kind)).ToList();
        var lines = shown.SelectMany(GetPhraseGroups).OrderBy(g => g.StartMs).Select(g =>
        {
            var bad = issues.FirstOrDefault(i => i.Voice == g.Voice && i.AtMs >= g.StartMs - 1 && i.AtMs <= g.EndMs + 1);
            int syllables = g.Notes.Count(n => (n.Text ?? "").Trim() is { Length: > 0 } t && t[0] != '+');
            return new PhraseLine(g.Voice, g.StartMs, g.EndMs, MidiLyricService.FormatMs(g.StartMs),
                g.Text.Trim().Length > 0 ? g.Text : L.T("(sin letra)"),
                bad is not null ? ShortWarnings[bad.Kind] : syllables == 1 ? L.T("1 sílaba") : L.F($"{syllables} sílabas"), bad is not null, bad?.Message);
        }).ToList();
        // only the lines that changed are replaced: the list keeps its place while the user edits
        for (int i = 0; i < lines.Count; i++)
            if (i >= PhraseLines.Count) PhraseLines.Add(lines[i]);
            else if (PhraseLines[i] != lines[i]) PhraseLines[i] = lines[i];
        while (PhraseLines.Count > lines.Count) PhraseLines.RemoveAt(PhraseLines.Count - 1);
        UpdateCurrentPhrase(CurrentTimeMs);
    }

    private bool _showSyllables;
    /// <summary>The table with every syllable instead of the phrases.</summary>
    public bool ShowSyllables
    {
        get => _showSyllables;
        set { if (value) SetTable(true); else OnPropertyChanged(); }       // like a radio button: pressing the lit one keeps it
    }
    public bool ShowPhrases { get => !_showSyllables; set { if (value) SetTable(false); else OnPropertyChanged(); } }
    private void SetTable(bool on) { _showSyllables = on; OnPropertyChanged(nameof(ShowSyllables)); OnPropertyChanged(nameof(ShowPhrases)); }

    // ── what the checks say ───────────────────────────────────────────

    private List<CheckIssue> _vocalIssues = [];
    private List<InstrumentIssue> _instrumentIssues = [];
    private int _vocalWarnings, _instrumentWarnings;
    public string VocalCheckLabel => WarningText(L.T("Voces"), _vocalWarnings);
    public string InstrumentCheckLabel => WarningText(L.T("Instrumentos"), _instrumentWarnings);
    public int WarningCount => _vocalWarnings + _instrumentWarnings;
    public string WarningLabel => WarningCount switch { 0 => L.T("sin avisos"), 1 => L.T("1 aviso"), var n => L.F($"{n} avisos") };
    public bool HasWarnings => WarningCount > 0;

    private static string WarningText(string what, int n) => $"{what}: " + n switch { 0 => L.T("sin avisos"), 1 => L.T("1 aviso"), _ => L.F($"{n} avisos") };

    /// <summary>The same checks as the two «Revisar» windows, counting what is an error or a warning.</summary>
    internal void RunBoardChecks()
    {
        if (!_service.IsLoaded) return;
        try
        {
            _vocalIssues = VocalCheck.Run(Notes, Phrases, Overdrive);
            _vocalWarnings = _vocalIssues.Count(i => i.Level != CheckLevel.Info);
            _instrumentIssues = InstrumentCheck.Run(InstrumentTracks, _boardGrid ?? BuildTempoGrid(), AudioDurationMs);
            _instrumentWarnings = _instrumentIssues.Count(i => i.Level != CheckLevel.Info);
        }
        catch (Exception ex) { AppLog.Error("board checks", ex); return; }
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(WarningLabel));
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(VocalCheckLabel));
        OnPropertyChanged(nameof(InstrumentCheckLabel));
        if (_boardOn) RefreshPhraseLines();
    }

    /// <summary>
    /// What the two checks found, one line per kind of problem and part («… y 11 más»), the worst first:
    /// the list the export window shows before writing the song.
    /// </summary>
    internal List<ExportWarning> CollectWarnings()
    {
        RunBoardChecks();
        static string More(string message, int n) => n > 1 ? L.F($"{message.TrimEnd('.')} (y {n - 1} más)") : message.TrimEnd('.');
        var voices = _vocalIssues.Where(i => i.Level != CheckLevel.Info).GroupBy(i => (i.Voice, i.Kind))
            .Select(g => (g.First().Level, new ExportWarning(g.First().TimeLabel, VoiceTitle(g.Key.Voice), More(g.First().Message, g.Count()), g.First().AtMs, true, g.Any(i => i.CanFix))));
        var parts = _instrumentIssues.Where(i => i.Level != CheckLevel.Info).GroupBy(i => (i.Instrument, i.Kind))
            .Select(g => (g.First().Level, new ExportWarning(g.First().TimeLabel, InstrumentMeta.DisplayName(g.Key.Instrument), More(g.First().Message, g.Count()), g.First().AtMs, false, false)));
        return voices.Concat(parts).OrderBy(x => x.Item1).ThenBy(x => x.Item2.AtMs).Select(x => x.Item2).ToList();
    }

    // ── «Así se juega» ────────────────────────────────────────────────

    private InstrumentEditorViewModel? _preview;
    private List<InstrumentTrack> _previewTracks = [];
    private InstrumentType? _previewInstrument;
    private IReadOnlyList<PreviewTab> _previewTabs = [];

    /// <summary>
    /// The highway of the main window. It has tracks of its own that share the note lists of the song, so it
    /// always shows the song as it is, and choosing a difficulty here does not move the instrument editor.
    /// </summary>
    public InstrumentEditorViewModel? Preview { get => _preview; private set { _preview = value; OnPropertyChanged(); } }
    public bool PreviewIsPlaying => IsPlaying;
    public bool IsPreviewInstrument => _previewInstrument is not null;
    public bool IsPreviewVocals => _previewInstrument is null;
    public IReadOnlyList<PreviewTab> PreviewTabs { get => _previewTabs; private set { if (_previewTabs.SequenceEqual(value)) return; _previewTabs = value; OnPropertyChanged(); } }

    private readonly Dictionary<int, ICommand> _tabCommands = [];

    private void RefreshPreview()
    {
        if (_preview is null)
        {
            _previewTracks = InstrumentTracks.Select(t =>
            {
                var copy = new InstrumentTrack(t.Instrument);
                foreach (var (d, list) in t.NotesByDifficulty) copy.NotesByDifficulty[d] = list;
                return copy;
            }).ToList();
            Preview = new InstrumentEditorViewModel(_previewTracks) { View = InstrumentView.Highway };
        }
        foreach (var copy in _previewTracks)
        {
            var real = InstrumentTracks.First(t => t.Instrument == copy.Instrument);
            if (copy.Phrases.SequenceEqual(real.Phrases)) continue;
            copy.Phrases.Clear();
            foreach (var p in real.Phrases) copy.Phrases.Add(p);
        }
        _preview!.Grid = _boardGrid!;
        _preview.TotalDurationMs = Math.Max(AudioDurationMs, _boardGrid!.TotalMs);

        var played = InstrumentTracks.Where(HasAnyNote).Select(t => t.Instrument).ToList();
        if (_boardSong != LoadedFilePath)
        {
            _boardSong = LoadedFilePath;
            _currentPhrase = null;
            _previewInstrument = played.Count > 0 ? played[0] : null;
            PointPreview(null);
        }
        else if (_previewInstrument is { } gone && !played.Contains(gone)) { _previewInstrument = null; PointPreview(null); }
        else if (_previewInstrument is not null) { _preview.Seek(CurrentTimeMs); }
        RaisePreview();
    }

    private static bool HasAnyNote(InstrumentTrack t) => t.NotesByDifficulty.Values.Any(l => l.Count > 0);

    private void ShowInPreview(InstrumentType? instrument, Difficulty? difficulty)
    {
        if (instrument is { } i && !HasAnyNote(InstrumentTracks.First(t => t.Instrument == i))) return;
        _previewInstrument = instrument;
        PointPreview(difficulty);
        RaisePreview();
    }

    private void PointPreview(Difficulty? difficulty)
    {
        if (_preview is null || _previewInstrument is not { } i) return;
        var track = _previewTracks.First(t => t.Instrument == i);
        var d = difficulty ?? Enum.GetValues<Difficulty>().OrderByDescending(x => x).FirstOrDefault(x => track.NotesByDifficulty[x].Count > 0, Difficulty.Expert);
        if (track.NotesByDifficulty[d].Count == 0) return;
        _preview.ActiveTrack = track;
        _preview.ActiveDifficulty = d;
        _preview.Seek(CurrentTimeMs);
        OnPropertyChanged(nameof(PreviewDifficulty));
    }

    public string PreviewDifficulty => _preview is null || _previewInstrument is null ? "" : SongSummary.DiffName(_preview.ActiveDifficulty);

    private void RaisePreview()
    {
        ICommand Tab(InstrumentType? t)
        {
            int key = t is { } i ? (int)i : -1;
            return _tabCommands.TryGetValue(key, out var c) ? c : _tabCommands[key] = new RelayCommand(() => ShowInPreview(t, null));
        }
        PreviewTabs = InstrumentTracks.Where(HasAnyNote)
            .Select(t => new PreviewTab(InstrumentMeta.DisplayName(t.Instrument), t.Instrument, _previewInstrument == t.Instrument, Tab(t.Instrument)))
            .Append(new PreviewTab(L.T("Voz"), null, _previewInstrument is null, Tab(null))).ToList();
        OnPropertyChanged(nameof(IsPreviewInstrument));
        OnPropertyChanged(nameof(IsPreviewVocals));
        OnPropertyChanged(nameof(PreviewDifficulty));
    }

    // ── start screen: a link ──────────────────────────────────────────

    private string _startLink = "";
    public string StartLink
    {
        get => _startLink;
        set { _startLink = value ?? ""; OnPropertyChanged(); (_createFromLink as RelayCommand)?.RaiseCanExecuteChanged(); }
    }

    /// <summary>What was pasted in the start screen, for the window that creates the songs (and it is forgotten here).</summary>
    public string TakeStartLink() { var l = StartLink.Trim(); StartLink = ""; return l; }

    private ICommand? _createFromLink;
    public ICommand CreateFromLinkCommand => _createFromLink ??= new RelayCommand(
        () => FromUrlRequested?.Invoke(), () => _startLink.Trim().StartsWith("http", StringComparison.OrdinalIgnoreCase));

    /// <summary>The engine of the AI is not there: the start screen says so and offers to install it.</summary>
    public bool AiMissing => !Services.VocalAi.VocalAiEnvironment.IsInstalled;
    public void RefreshAiState() => OnPropertyChanged(nameof(AiMissing));

    // ── the theme ─────────────────────────────────────────────────────

    public bool IsThemeGrafito => AppSettings.Theme == Theme.Grafito;
    public bool IsThemeOscuro => AppSettings.Theme == Theme.Oscuro;
    public ICommand SetThemeCommand => _setTheme ??= new RelayCommand<string>(name =>
    {
        AppSettings.Theme = Theme.Normalize(name);
        Theme.Apply(AppSettings.Theme);
        RefreshThemeState();
    });
    private ICommand? _setTheme;
    public void RefreshThemeState() { OnPropertyChanged(nameof(IsThemeGrafito)); OnPropertyChanged(nameof(IsThemeOscuro)); }
}
