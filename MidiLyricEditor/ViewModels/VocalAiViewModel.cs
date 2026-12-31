using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.Controls;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// "Generar voz con IA (experimental)": lyrics + language + target voice → runs the
/// Python pipeline (separation, pitch, alignment) and imports the result as notes.
/// </summary>
public sealed partial class VocalAiViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private readonly (string Path, bool IsVocals)? _audio;
    private readonly string? _workDir;
    private CancellationTokenSource? _cts;
    private VocalAiResult? _result;
    private VoiceId _voice;
    private string _lyricsText = "";
    private string _lang = "en";
    private bool _replace;
    private bool _isBusy;
    private bool _isInstalling;
    private bool _isChecking;
    private bool _envReady;
    private string _envStatus = L.T("Comprobando el entorno…");
    private string _stageText = "";
    private double _progress;
    private readonly StringBuilder _log = new();
    private ChartFile? _chart;
    private bool _useChartTiming;
    private int _voices = 2;
    private VocalArrangement _arrangement = VocalArrangement.Auto;
    private int _parenVoice;   // 0 = automatic (V2, or V3 when two voices are already taken), 2 = V2, 3 = V3
    private bool _copyLeadToV1 = true;
    private bool _splitSingers = true;
    private bool _replaceHarmony;

    public VocalAiViewModel(MainViewModel main, VoiceId voice, bool checkEnvironment = true, string? workDir = null,
                            (string Path, bool IsVocals)? audio = null)
    {
        _main = main;
        _voice = VoiceId.Main;   // the lead always goes to V0; harmonies to V2 / V3
        _audio = audio ?? VocalAiRunner.PickAudio(main.LoadedAudioPaths);
        var midi = main.LoadedFilePath;
        _workDir = workDir ?? (midi is null ? null : VocalAiRunner.WorkDirFor(midi));
        Replace = main.NotesOf(voice).Count > 0;
        LoadChartLyrics(midi);

        LoadTxtCommand  = new RelayCommand(() => BrowseRequested?.Invoke(), () => !IsBusy);
        InstallCommand  = new RelayCommand(() => _ = InstallAsync(), () => !IsBusy && !_isInstalling && VocalAiEnvironment.HasTools);
        GenerateCommand = new RelayCommand(() => _ = GenerateAsync(), () => CanGenerate);
        CancelCommand   = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        ImportCommand   = new RelayCommand(Import, () => HasResult && !IsBusy);
        OpenFolderCommand = new RelayCommand(OpenFolder, () => _workDir is not null && Directory.Exists(_workDir));
        SwapSingersCommand = new RelayCommand(SwapSingers, () => HasSingersResult && !IsBusy);
        ToggleReviewCommand = new RelayCommand(() => { _reviewing = !_reviewing; OnPropertyChanged(nameof(ShowSingerLines)); });
        NameTheRestCommand = new RelayCommand(NameTheRest, () => HasSingersResult && !IsBusy && SamplesOf(1) >= SingerSamples.Needed && SamplesOf(2) >= SingerSamples.Needed);
        KaraokeCluesCommand = new RelayCommand(() => KaraokeCluesRequested?.Invoke(), () => HasSingersResult && !IsBusy);
        PasteCluesCommand = new RelayCommand(() => PasteCluesRequested?.Invoke(), () => HasSingersResult && !IsBusy);
        SearchCluesCommand = new RelayCommand(() => SearchCluesRequested?.Invoke(CluesSearchUrl), () => HasSingersResult && _main.SongTitle.Length > 0);
        ResetSingersCommand = new RelayCommand(ResetSingers, () => HasSingersResult && !IsBusy && SingerLines.Any(l => l.IsConfirmed || l.IsChanged));

        // A previous run left its lyrics next to the song, or the song folder has a lyrics.txt: start from them
        // (unless the chart's own lyrics are in use).
        if (!_useChartTiming)
        {
            var candidates = new List<string>();
            if (_workDir is not null) candidates.Add(Path.Combine(_workDir, "lyrics.txt"));
            if (midi is not null && Path.GetDirectoryName(midi) is { } songFolder)
            {
                candidates.Add(Path.Combine(songFolder, "lyrics.txt"));
                candidates.Add(Path.Combine(songFolder, "letra.txt"));
            }
            var prev = candidates.FirstOrDefault(File.Exists);
            if (prev is not null)
                try { _lyricsText = File.ReadAllText(prev); } catch { /* ignore */ }
        }
        ReplaceHarmony = main.NotesOf(VoiceId.Harmony2).Count > 0 || main.NotesOf(VoiceId.Harmony3).Count > 0;

        StripHeadersCommand = new RelayCommand(StripHeaders, () => HasHeaders && LyricsEditable);
        FixLyricsCommand = new RelayCommand(FixLyrics, () => CanFixLyrics && LyricsEditable);
        UndoFixCommand = new RelayCommand(UndoFix, () => _beforeFix is not null && LyricsEditable);
        GoToIssueCommand = new RelayCommand<LyricIssue>(i => { if (i is not null) GoToLineRequested?.Invoke(i.Line); });
        PlayPreviewCommand = new RelayCommand(TogglePreview, () => HasResult && _main.AudioDurationMs > 0);
        ClearSelectionCommand = new RelayCommand(() => { SelectionStartMs = -1; SelectionEndMs = -1; }, () => HasSelection);

        _interactive = checkEnvironment;   // the window (tests build the view model without one): remember options per song
        if (_interactive) ApplyOptions(VocalAiOptions.Load(_workDir));
        if (!_langManual && LyricsCheck.DetectLanguage(_lyricsText) is { } detected) _lang = detected;
        RecheckLyrics();
        if (_interactive) LoadPreviousResult();
        _main.PropertyChanged += OnMainChanged;
        if (checkEnvironment) _ = CheckEnvironmentAsync();
    }

    // ── remembered options (per song) ─────────────────────────────────

    private void ApplyOptions(VocalAiOptions? o)
    {
        if (o is null) return;
        _lang = o.Lang is "es" ? "es" : "en";
        _langManual = o.LangManual;
        Arrangement = VocalAiOptions.ParseArrangement(o.Arrangement);
        _parenVoice = o.ParenVoice is 2 or 3 ? o.ParenVoice : 0;
        _copyLeadToV1 = o.CopyLeadToV1;
        _splitSingers = o.SplitSingers;
        if (_chart is not null && !o.UseChartTiming) _useChartTiming = false;
        _scope = o.Scope switch { "lead" => ImportScope.Lead, "backing" => ImportScope.Backing, _ => ImportScope.All };
        _guideTones = o.GuideTones;
        _hintRange = o.HintRange ?? "";
        if (_hintRange.Length > 0 && !VocalHints.VoiceTypes.Any(v => v.Name == _hintRange)) _rangeNotes = _hintRange;
        _hintV2 = o.HintV2 ?? "";
        _hintV3 = o.HintV3 ?? "";
        _savedSingers = o.Singers;
        _savedConfirmed = o.SingersConfirmed;
        _savedSwapped = o.SingersSwapped;
        _savedClues = o.SingersFromClues ?? [];
        _savedTicks = o.ResultTicks;
        if (!_useChartTiming && _workDir is not null && File.Exists(Path.Combine(_workDir, "lyrics.txt")))
            try { _lyricsText = File.ReadAllText(Path.Combine(_workDir, "lyrics.txt")); } catch { /* ignore */ }
    }

    private readonly bool _interactive;
    private Dictionary<string, int> _savedSingers = [];
    private List<int> _savedConfirmed = [];
    private bool? _savedSwapped;
    private Dictionary<string, int> _savedClues = [];
    private long _savedTicks;

    /// <summary>Writes the current choices next to the song (called on generate, import and close).</summary>
    public void SaveOptions()
    {
        if (!_interactive) return;
        long ticks = _result?.Path is { } p && File.Exists(p) ? File.GetLastWriteTimeUtc(p).Ticks : 0;
        new VocalAiOptions
        {
            Lang = _lang, LangManual = _langManual, Arrangement = _arrangement.Flag(), ParenVoice = _parenVoice,
            CopyLeadToV1 = _copyLeadToV1, SplitSingers = _splitSingers, UseChartTiming = _useChartTiming,
            Scope = _scope switch { ImportScope.Lead => "lead", ImportScope.Backing => "backing", _ => "all" },
            GuideTones = _guideTones,
            HintRange = HintRange, HintV2 = _hintV2, HintV3 = _hintV3,
            Singers = _result?.Singers?.Lines is { } l ? new Dictionary<string, int>(l) : [],
            SingersConfirmed = _result?.Singers?.Confirmed.Order().ToList() ?? [],
            SingersSwapped = _result?.Singers?.Swapped,
            SingersFromClues = _result?.Singers?.FromClues ?? [],
            ResultTicks = ticks,
        }.Save(_workDir);
    }

    /// <summary>A previous run of the same lyrics left its vocalai.json: show it, ready to preview and import.</summary>
    private void LoadPreviousResult()
    {
        if (_workDir is null) return;
        var json = Path.Combine(_workDir, "vocalai.json");
        var txt = Path.Combine(_workDir, "lyrics.txt");
        if (!File.Exists(json) || !File.Exists(txt)) return;
        try
        {
            static string Norm(string s) => s.Replace("\r\n", "\n").Trim();
            if (Norm(File.ReadAllText(txt)) != Norm(_lyricsText)) return;
            var r = VocalAiResult.Load(json);
            var when = File.GetLastWriteTime(json);
            if (_savedSingers.Count > 0 && _savedTicks == File.GetLastWriteTimeUtc(json).Ticks) r.RestoreSingers(_savedSingers, _savedSwapped, _savedConfirmed, _savedClues);
            UseResult(r);
            StageText = L.F($"Resultado anterior ({when:dd/MM HH:mm}) con esta misma letra: revísalo abajo e impórtalo, o vuelve a generar.");
        }
        catch (Exception ex) { AppLog.Write("vocalai: previous result: " + ex.Message); }
    }

    /// <summary>The window is closing: stop the guide tones and remember the options.</summary>
    public void Closed()
    {
        _main.PropertyChanged -= OnMainChanged;
        _main.SetGuideNotes(null);
        SaveOptions();
    }

    /// <summary>Take an already computed result (a previous run's vocalai.json) as if the pipeline had just produced it.</summary>
    public void UseResult(VocalAiResult result)
    {
        _result = result;
        OnPropertyChanged(nameof(HasResult)); OnPropertyChanged(nameof(ResultSummary)); OnPropertyChanged(nameof(HasHarmonyResult));
        BuildSingerLines();
        OnPropertyChanged(nameof(HasSingersResult)); OnPropertyChanged(nameof(SingersInfo)); OnPropertyChanged(nameof(ImportPlan));
        OnPropertyChanged(nameof(ShowSingerLines)); OnPropertyChanged(nameof(SingerLinesHint));
        OnPropertyChanged(nameof(HasParenLyrics)); OnPropertyChanged(nameof(ShowParenChoice)); OnPropertyChanged(nameof(ParenHint)); OnPropertyChanged(nameof(ReplaceInfo)); OnPropertyChanged(nameof(HasExistingNotes));
        Raise();
    }

    /// <summary>
    /// The voices of a song made from a link, with its lyrics already set. A duet: V0 has every line, V1 and V2 each
    /// singer's. Not a duet: the lines of every singer («V2: …») are the lead's. Without harmonies nothing else is
    /// written: no (coros), no second voice heard under the lead.
    /// </summary>
    public void SetSongVoices(bool duet, bool harmonies)
    {
        if (!duet) LyricsText = LyricsMarks.SetLinePrefix(LyricsText, 0, LyricsText.Length, "").Text;
        Arrangement = duet ? VocalArrangement.DuetAlt : harmonies ? VocalArrangement.Coros : VocalArrangement.Solo;
        _singersByVoice = duet;
        _writtenOnly = !harmonies;
        if (harmonies) return;
        CopyLeadToV1 = false;
        Scope = ImportScope.Lead;
    }
    private bool _singersByVoice;
    private bool _writtenOnly;      // a duet without harmonies: what is only heard in the backing is left out

    /// <summary>Runs the import of the current result (what the «Importar» button does).</summary>
    public void ImportResult() => Import();

    // ── lyrics with times from a Clone Hero .chart ────────────────────

    private void LoadChartLyrics(string? midiPath)
    {
        try
        {
            var folder = midiPath is null ? null : Path.GetDirectoryName(midiPath);
            var chartPath = folder is null ? null : Directory.GetFiles(folder, "*.chart").FirstOrDefault();
            if (chartPath is null) return;
            var chart = ChartFile.Load(chartPath);
            if (chart.LyricSyllables.Count == 0) return;
            _chart = chart;
            _useChartTiming = true;
            _lyricsText = string.Join(Environment.NewLine, chart.LyricLines);
            if (chart.LyricLines.Any(l => l.IndexOfAny(['ñ', 'á', 'é', 'í', 'ó', 'ú', '¿', '¡']) >= 0))
                _lang = "es";
        }
        catch (Exception ex) { AppLog.Write("vocalai: chart lyrics: " + ex.Message); }
    }

    public bool HasChartLyrics => _chart is not null;
    public string ChartLyricsInfo => _chart is null ? "" :
        L.F($"notes.chart con {_chart.LyricSyllables.Count} sílabas ya colocadas en el tiempo ({_chart.LyricLines.Count} frases).");

    /// <summary>true: keep the .chart syllable times and only detect the pitch; false: align the text below.</summary>
    public bool UseChartTiming
    {
        get => _useChartTiming;
        set
        {
            _useChartTiming = value && _chart is not null;
            if (_useChartTiming) LyricsText = string.Join(Environment.NewLine, _chart!.LyricLines);
            OnPropertyChanged(); OnPropertyChanged(nameof(LyricsEditable)); OnPropertyChanged(nameof(LyricsHint)); RecheckLyrics();
        }
    }
    public bool LyricsEditable => !_useChartTiming && !IsBusy;

    public event Action? BrowseRequested;
    public event Action? Imported;

    public ICommand LoadTxtCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand GenerateCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand OpenFolderCommand { get; }

    // ── audio ─────────────────────────────────────────────────────────

    public bool HasAudio => _audio is not null;
    public string AudioInfo => _audio is null
        ? L.T("No hay audio cargado: carga la canción (Audio → Cargar) antes de generar.")
        : _audio.Value.IsVocals
            ? L.F($"Pista de voz: {Path.GetFileName(_audio.Value.Path)} — se usa directamente.")
            : L.F($"Sin pista de voz con sonido: la voz se separará de {Path.GetFileName(_audio.Value.Path)} con Demucs (unos 10–20 s más con GPU).");
    public string WorkDirInfo => _workDir is null ? "" : L.F($"Archivos generados en: {_workDir}");

    // ── lyrics ────────────────────────────────────────────────────────

    public string LyricsText
    {
        get => _lyricsText;
        set
        {
            _lyricsText = value;
            if (!_langManual && LyricsCheck.DetectLanguage(value) is { } lang && lang != _lang)
            {
                _lang = lang;
                OnPropertyChanged(nameof(IsEnglish)); OnPropertyChanged(nameof(IsSpanish));
            }
            OnPropertyChanged(); OnPropertyChanged(nameof(LineCount)); OnPropertyChanged(nameof(LyricsHint)); OnPropertyChanged(nameof(HasParenLyrics));
            OnPropertyChanged(nameof(ShowParenChoice)); OnPropertyChanged(nameof(ParenHint)); OnPropertyChanged(nameof(LangHint));
            RecheckLyrics();
            Raise();
        }
    }
    public int LineCount => _lyricsText.Split('\n').Count(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("//"));
    public string LyricsHint => _useChartTiming
        ? L.T("Letra y tiempos del .chart: solo se detecta el tono de cada sílaba (desmarca la casilla para alinear otra letra).")
        : LineCount == 0
            ? L.T("Pega la letra: una línea por frase (cada línea será una frase del juego).")
            : L.F($"{LineCount} frases. Guiones manuales separan sílabas («can-tan-do»). Pasa el ratón por «Marcas» para ver cómo indicar coros y duetos.");
    public string MarksHelp => L.T("""
        Marcas (valen con coros y con duetos: la «otra voz» es V2):
        (texto) = solo la otra voz
        [texto] = las dos a la vez, cada una con su nota
        {texto} = la otra voz canta esto encima de la principal
        {3: texto} = tercera voz
        «V1:» / «V2:» al inicio de la línea = quién la canta
        «V1+V2:» = toda la línea a dos voces
        Se pueden anidar. Las líneas que empiezan por // se ignoran.
        """);

    public IReadOnlyList<KeyValuePair<VocalArrangement, string>> ArrangementOptions { get; } =
    [
        new(VocalArrangement.Auto, L.T("Automático")),
        new(VocalArrangement.Solo, L.T("Solo la voz principal")),
        new(VocalArrangement.Coros, L.T("Un cantante + coros (V2)")),
        new(VocalArrangement.DuetAlt, L.T("Dueto alternado: se turnan (V1 / V2)")),
        new(VocalArrangement.DuetHarm, L.T("Dueto armonizado: a la vez (V2)")),
        new(VocalArrangement.Trio, L.T("Tres voces a la vez (V2 aguda, V3 grave)")),
    ];

    // ── hints for the AI (tools/vocalai/hints.py) ─────────────────────

    private string _hintRange = "", _hintV2 = "", _hintV3 = "";

    private const string ExactNotes = "notas";

    /// <summary>The range box: nothing, a voice type, or «Notas exactas…» (then <see cref="RangeNotes"/>).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> RangeOptions { get; } =
        [new("", L.T("Sin indicar")), .. VocalHints.VoiceTypes.Select(v => new KeyValuePair<string, string>(v.Name, $"{L.T(v.Name)} ({VocalHints.NoteName(v.Lo)}–{VocalHints.NoteName(v.Hi)})")),
         new(ExactNotes, L.T("Notas exactas…"))];

    private string _rangeNotes = "";

    public string RangeChoice
    {
        get => _hintRange.Length == 0 ? "" : VocalHints.VoiceTypes.Any(v => v.Name == _hintRange) ? _hintRange : ExactNotes;
        set
        {
            value ??= "";
            _hintRange = value == ExactNotes ? (_rangeNotes.Length > 0 ? _rangeNotes : " ") : value;
            OnPropertyChanged(); OnPropertyChanged(nameof(IsExactRange)); OnPropertyChanged(nameof(RangeHint));
        }
    }

    public bool IsExactRange => RangeChoice == ExactNotes;

    /// <summary>Two notes typed by hand: «Sol2-Do4».</summary>
    public string RangeNotes
    {
        get => _rangeNotes;
        set
        {
            _rangeNotes = value ?? "";
            if (IsExactRange) _hintRange = _rangeNotes.Length > 0 ? _rangeNotes : " ";
            OnPropertyChanged(); OnPropertyChanged(nameof(RangeHint));
        }
    }

    public string HintRange => _hintRange.Trim();

    public string RangeHint => IsExactRange && _rangeNotes.Trim().Length == 0
        ? L.T("Escribe dos notas, como Sol2-Do4 (Do4 = do central).")
        : VocalHints.DescribeRange(HintRange);

    public IReadOnlyList<KeyValuePair<string, string>> SideOptions { get; } =
    [
        new("", L.T("Sin indicar")),
        new("arriba", L.T("Por encima de la melodía")),
        new("abajo", L.T("Por debajo de la melodía")),
    ];

    public string HintV2 { get => _hintV2; set { _hintV2 = value ?? ""; OnPropertyChanged(); } }
    public string HintV3 { get => _hintV3; set { _hintV3 = value ?? ""; OnPropertyChanged(); } }
    public bool HasThirdVoice => _voices >= 3;
    /// <summary>The side of the melody only means something for harmonies (in a duet that takes turns V2 is a singer).</summary>
    public bool ShowHarmonyHints => _voices >= 2 && _arrangement != VocalArrangement.DuetAlt;

    public IReadOnlyList<KeyValuePair<int, string>> ParenOptions { get; } =
    [
        new(0, L.T("Automático (V2; V3 si ya hay dos voces)")),
        new(2, "V2"),
        new(3, "V3"),
    ];

    public void LoadTxt(string path)
    {
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            // an .lrc (karaoke) works too: the timestamps are dropped and each line is a phrase
            if (LrcFile.LooksLikeLrc(text))
            {
                text = LrcFile.ToPlainLyrics(text);
                AppendLog(L.T("Letra leída de un .lrc: se han quitado los tiempos."));
            }
            LyricsText = text;
        }
        catch (Exception ex) { AppendLog(L.X("No se pudo leer la letra: {0}", ex.Message)); }
    }

    public bool IsEnglish { get => _lang == "en"; set { if (value && _lang != "en") { _lang = "en"; _langManual = true; LangChanged(); } } }
    public bool IsSpanish { get => _lang == "es"; set { if (value && _lang != "es") { _lang = "es"; _langManual = true; LangChanged(); } } }
    private bool _langManual;
    private void LangChanged()
    {
        OnPropertyChanged(nameof(IsEnglish)); OnPropertyChanged(nameof(IsSpanish)); OnPropertyChanged(nameof(LangHint));
        RecheckLyrics();
    }
    public string LangHint => _langManual ? L.T("elegido a mano") : LyricsCheck.DetectLanguage(_lyricsText) is null ? "" : L.T("detectado de la letra");

    // ── lyric help ────────────────────────────────────────────────────

    public ObservableCollection<LyricIssue> LyricIssues { get; } = [];
    public bool HasLyricIssues => LyricIssues.Count > 0;
    public bool HasHeaders => LyricIssues.Any(i => i.Kind == LyricIssueKind.Header);
    public string LyricIssuesTitle => LyricIssues.Count == 1 ? L.T("1 cosa que revisar en la letra (clic para ir a la línea):")
                                                             : L.F($"{LyricIssues.Count} cosas que revisar en la letra (clic para ir a la línea):");
    public ICommand StripHeadersCommand { get; }
    public ICommand GoToIssueCommand { get; }
    /// <summary>The view selects this 0-based line of the lyrics box.</summary>
    public event Action<int>? GoToLineRequested;

    private void RecheckLyrics()
    {
        LyricIssues.Clear();
        if (!_useChartTiming)
            foreach (var i in LyricsCheck.Check(_lyricsText, _lang).Take(60)) LyricIssues.Add(i);
        _fixPreview = _useChartTiming ? null : LyricsFixer.Fix(_lyricsText, _lang);
        if (_fixedText is not null && _lyricsText != _fixedText) { _beforeFix = null; _fixedText = null; }   // edited since: no undo
        OnPropertyChanged(nameof(HasLyricIssues)); OnPropertyChanged(nameof(HasHeaders)); OnPropertyChanged(nameof(LyricIssuesTitle));
        OnPropertyChanged(nameof(CanFixLyrics)); OnPropertyChanged(nameof(FixLyricsTip)); OnPropertyChanged(nameof(CanUndoFix));
        (StripHeadersCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (FixLyricsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (UndoFixCommand as RelayCommand)?.RaiseCanExecuteChanged();
        RebuildVoiceLines();
    }

    private void StripHeaders() => LyricsText = LyricsCheck.StripHeaders(_lyricsText);

    // ── lyric fixer: numbers to words, chat spellings, headers… ───────

    private LyricsFixResult? _fixPreview;
    private string? _beforeFix, _fixedText;
    public ICommand FixLyricsCommand { get; }
    public ICommand UndoFixCommand { get; }
    public bool CanFixLyrics => _fixPreview?.Changed == true;
    public bool CanUndoFix => _beforeFix is not null;
    public string FixLyricsTip => _fixPreview is not { Changed: true } p
        ? L.T("Nada que arreglar.")
        : L.X("{0}{1} cambio{2}\n", _lang == "es" ? L.T("Español: ") : L.T("Inglés: "), p.Changes.Count, p.Changes.Count == 1 ? "" : "s")
          + (p.Singers.Count >= 2 ? L.F($"Dueto: A (V1) = {p.Singers[0].Name}, B (V2) = {p.Singers[1].Name}\n") : "")
          + string.Join("\n", p.Changes.Take(14).Select(c => c.Label)) + (p.Changes.Count > 14 ? "\n…" : "");

    /// <summary>Numbers to words in the language of the song, chat spellings, headers and «x2», apostrophes and spaces.</summary>
    public void FixLyrics()
    {
        var r = LyricsFixer.Fix(_lyricsText, _lang);
        if (!r.Changed) return;
        var before = _lyricsText;
        LyricsText = r.Text;
        _beforeFix = before; _fixedText = r.Text;
        AppendLog(L.X("Letra arreglada ({0} cambios): {1}{2}.", r.Changes.Count, string.Join("; ", r.Changes.Take(8).Select(c => c.To.Length == 0 ? L.F($"quitado «{c.From}»") : $"«{c.From}» → «{c.To}»")), r.Changes.Count > 8 ? "…" : ""));
        AfterWebSingers(r);
        RecheckLyrics();
    }

    private void UndoFix()
    {
        if (_beforeFix is null) return;
        var t = _beforeFix;
        _beforeFix = null; _fixedText = null;
        LyricsText = t;
    }

    // ── preview of the result ─────────────────────────────────────────

    private double _playheadMs = -1, _selStart = -1, _selEnd = -1;
    private bool _onlySelection, _guideTones = true;
    private IReadOnlyList<PreviewNote> _preview = [];

    /// <summary>What the import would write, note by note, for the preview piano roll.</summary>
    public IReadOnlyList<PreviewNote> PreviewNotes => _preview;
    public double PlayheadMs { get => _playheadMs; private set { _playheadMs = value; OnPropertyChanged(); } }
    public bool IsPreviewPlaying => _main.IsPlaying;
    public string PlayPreviewLabel => _main.IsPlaying ? L.T("Pausa") : HasSelection ? L.T("Escuchar el tramo") : L.T("Escuchar");
    public ICommand PlayPreviewCommand { get; }
    public ICommand ClearSelectionCommand { get; }

    public double SelectionStartMs { get => _selStart; set { _selStart = value; SelectionChanged(); } }
    public double SelectionEndMs { get => _selEnd; set { _selEnd = value; SelectionChanged(); } }
    public bool HasSelection => _selStart >= 0 && _selEnd > _selStart + 50;
    public string SelectionLabel => HasSelection
        ? L.F($"Solo el tramo {TimeSpan.FromMilliseconds(_selStart):m\\:ss}–{TimeSpan.FromMilliseconds(_selEnd):m\\:ss} (el resto de la voz no se toca)")
        : L.T("Solo un tramo (arrástralo en la vista previa)");
    /// <summary>Import only inside the selected span: what is outside keeps its current notes.</summary>
    public bool OnlySelection { get => _onlySelection && HasSelection; set { _onlySelection = value; OnPropertyChanged(); OnPropertyChanged(nameof(ImportPlan)); } }

    private void SelectionChanged()
    {
        if (HasSelection && !_onlySelection) _onlySelection = true;   // dragging a span means «this part»
        OnPropertyChanged(nameof(SelectionStartMs)); OnPropertyChanged(nameof(SelectionEndMs)); OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionLabel)); OnPropertyChanged(nameof(OnlySelection)); OnPropertyChanged(nameof(PlayPreviewLabel));
        OnPropertyChanged(nameof(ImportPlan));
        (ClearSelectionCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    /// <summary>Plays the generated notes as guide tones along with the song.</summary>
    public bool GuideTones { get => _guideTones; set { _guideTones = value; OnPropertyChanged(); if (_main.IsPlaying) PushGuide(); } }

    private void PushGuide() => _main.SetGuideNotes(_guideTones
        ? _preview.Where(n => n.Text is not "#").Select(n => new SynthNote(n.StartMs, n.EndMs, n.Midi)).ToList()
        : null);

    private void TogglePreview()
    {
        if (_main.IsPlaying) { _main.PausePlayback(); return; }
        PushGuide();
        if (HasSelection) _main.PlayRange(_selStart, _selEnd);
        else _main.PlayRange(Math.Max(0, _playheadMs), _main.AudioDurationMs);
    }

    /// <summary>A click on the preview: listen from there.</summary>
    public void SeekPreview(double ms)
    {
        PushGuide();
        PlayheadMs = ms;
        _main.PlayRange(ms + 300, HasSelection && ms < _selEnd ? _selEnd : _main.AudioDurationMs);
    }

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentTimeMs)) PlayheadMs = _main.CurrentTimeMs;
        else if (e.PropertyName == nameof(MainViewModel.IsPlaying))
        {
            OnPropertyChanged(nameof(IsPreviewPlaying)); OnPropertyChanged(nameof(PlayPreviewLabel));
            if (!_main.IsPlaying) _main.SetGuideNotes(null);
        }
    }

    private void RebuildPreview()
    {
        var list = new List<PreviewNote>();
        if (_result is not null)
        {
            var (lead, plan) = (IncludesLead, BuildImportPlan());
            if (lead)
                list.AddRange(_result.Notes.Select(n => new PreviewNote(n.Start * 1000, Math.Max(n.Start * 1000 + 20, n.End * 1000),
                    Math.Clamp(n.Midi, 36, 84), VoiceId.Main, !string.IsNullOrEmpty(n.Review), n.Text)));
            foreach (var (voice, notes, _) in plan)
            {
                if (!Includes(voice, plan)) continue;
                if (voice == VoiceId.Harmony1 && plan.IsLeadCopy) continue;   // the same notes as V0
                list.AddRange(notes.Select(n => new PreviewNote(n.StartMs, n.EndMs, n.MidiPitch, voice, false, n.Text)));
            }
        }
        _preview = list;
        OnPropertyChanged(nameof(PreviewNotes));
        OnPropertyChanged(nameof(PreviewLegend));
        (PlayPreviewCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public string PreviewLegend
    {
        get
        {
            if (_preview.Count == 0) return "";
            var shown = _preview.Where(n => InSpan(n.StartMs)).ToList();
            var parts = shown.GroupBy(n => n.Voice).OrderBy(g => g.Key).Select(g => $"{VoiceConfig.GetShortLabel(g.Key)} {g.Count()}");
            int review = shown.Count(n => n.Review);
            return string.Join(" · ", parts) + (review > 0 ? L.F($" · {review} para revisar (borde rojo)") : "");
        }
    }

    // ── what to import: everything, only the lead, only the backing ───

    private ImportScope _scope = ImportScope.All;
    public IReadOnlyList<KeyValuePair<ImportScope, string>> ScopeOptions { get; } =
    [
        new(ImportScope.All, L.T("Todo")),
        new(ImportScope.Lead, L.T("Solo la voz principal (V0 / V1)")),
        new(ImportScope.Backing, L.T("Solo coros y armonías (V2 / V3)")),
    ];
    /// <summary>Which voices the import replaces; the others keep their notes (e.g. regenerate only the coros).</summary>
    public ImportScope Scope { get => _scope; set { _scope = value; OnPropertyChanged(); OnPropertyChanged(nameof(ImportPlan)); } }
    private bool IncludesLead => _scope != ImportScope.Backing;

    /// <summary>Lead = V0, V1 (lead copy or singer A) and, in a duet, V2 (singer B); backing = the rest.</summary>
    private bool Includes(VoiceId voice, ImportPlanData plan)
    {
        bool isLead = voice == VoiceId.Main || voice == VoiceId.Harmony1 || (IsDuetImport && plan.SingerOf.ContainsKey(voice));
        return _scope switch { ImportScope.Lead => isLead, ImportScope.Backing => !isLead, _ => true };
    }

    // ── target voice ──────────────────────────────────────────────────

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
    public bool Replace { get => _replace; set { _replace = value; OnPropertyChanged(); } }
    public string ReplaceLabel => L.F($"Reemplazar las notas que ya tiene {VoiceConfig.GetShortLabel(_voice)} ({_main.NotesOf(_voice).Count})");

    // ── harmony (backing vocals) ──────────────────────────────────────

    /// <summary>How many voices to create: 1 = lead only; 2 = + coros → V2; 3 = + two backing lines → V2 (higher) and V3 (lower).</summary>
    public int Voices
    {
        get => _voices;
        set
        {
            _voices = Math.Clamp(value, 1, 3);
            OnPropertyChanged(); OnPropertyChanged(nameof(IsVoices1)); OnPropertyChanged(nameof(IsVoices2)); OnPropertyChanged(nameof(IsVoices3));
            OnPropertyChanged(nameof(HarmonyHint)); OnPropertyChanged(nameof(HasHarmony)); OnPropertyChanged(nameof(ReplaceHarmonyLabel));
            OnPropertyChanged(nameof(ParenHint)); OnPropertyChanged(nameof(ImportPlan)); OnPropertyChanged(nameof(ReplaceInfo)); OnPropertyChanged(nameof(HasExistingNotes));
            OnPropertyChanged(nameof(ReplaceInfo)); OnPropertyChanged(nameof(HasExistingNotes));
            OnPropertyChanged(nameof(HasThirdVoice)); OnPropertyChanged(nameof(ShowHarmonyHints));
        }
    }
    /// <summary>What the singers do; sets <see cref="Voices"/> and the duet split, and is passed to the engine.</summary>
    public VocalArrangement Arrangement
    {
        get => _arrangement;
        set
        {
            _arrangement = value;
            _voices = value.Voices();
            _splitSingers = value is VocalArrangement.Auto or VocalArrangement.DuetAlt;
            OnPropertyChanged(); OnPropertyChanged(nameof(SplitSingers)); OnPropertyChanged(nameof(ShowSingerLines));
            foreach (var n in new[] { nameof(IsArrAuto), nameof(IsArrSolo), nameof(IsArrCoros), nameof(IsArrDuetAlt), nameof(IsArrDuetHarm), nameof(IsArrTrio), nameof(ArrangementHint), nameof(ShowParenChoice) })
                OnPropertyChanged(n);
            Voices = _voices;
            RebuildVoiceLines();
        }
    }
    public bool IsArrAuto { get => _arrangement == VocalArrangement.Auto; set { if (value) Arrangement = VocalArrangement.Auto; else OnPropertyChanged(); } }
    public bool IsArrSolo { get => _arrangement == VocalArrangement.Solo; set { if (value) Arrangement = VocalArrangement.Solo; else OnPropertyChanged(); } }
    public bool IsArrCoros { get => _arrangement == VocalArrangement.Coros; set { if (value) Arrangement = VocalArrangement.Coros; else OnPropertyChanged(); } }
    public bool IsArrDuetAlt { get => _arrangement == VocalArrangement.DuetAlt; set { if (value) Arrangement = VocalArrangement.DuetAlt; else OnPropertyChanged(); } }
    public bool IsArrDuetHarm { get => _arrangement == VocalArrangement.DuetHarm; set { if (value) Arrangement = VocalArrangement.DuetHarm; else OnPropertyChanged(); } }
    public bool IsArrTrio { get => _arrangement == VocalArrangement.Trio; set { if (value) Arrangement = VocalArrangement.Trio; else OnPropertyChanged(); } }
    public string ArrangementHint => _arrangement switch
    {
        VocalArrangement.Solo => L.T("Solo la voz principal → V0 (+ copia en V1). Las palabras marcadas en la letra van igualmente a V2 / V3."),
        VocalArrangement.Coros => L.T("Un cantante → V0 / V1; los coros → V2 con su propio tono (análisis polifónico): las sílabas de la principal donde los coros cantan con ella, y notas sin letra donde cantan otra cosa. Con las marcas mandas tú: [ ] = principal y coros a la vez, { } = los coros cantan encima, ( ) = solo los coros."),
        VocalArrangement.DuetAlt => L.T("Dos cantantes: V0 = los dos, V1 = cantante A, V2 = cantante B. En la letra, lo normal es A, ( ) = lo canta B (líneas o trozos), [ ] = los dos a la vez, { } = el otro canta esto encima; también «V1:» / «V2:». Cuando uno se suma al otro, su voz va a su pista; coros sin nadie en la principal → V3."),
        VocalArrangement.DuetHarm => L.T("Dos voces a la vez con notas distintas: V0 / V1 = melodía, V2 = segunda voz (se busca en todas las sílabas; usa [ ] y { } para decirle qué canta)."),
        VocalArrangement.Trio => L.T("Tres voces a la vez: V0 / V1 = melodía, V2 = voz aguda, V3 = voz grave (análisis polifónico de los coros: cada sílaba con la nota de cada voz; donde los coros dicen otra cosa, notas sin letra)."),
        _ => L.T("Un cantante + coros → V2; si detecta dos voces distintas que se turnan, dueto V1 / V2. Elige una opción para forzarlo. Las marcas [ ] { } ( ) de la letra van a V2 en cualquier caso."),
    };
    public bool IsVoices1 { get => _voices == 1; set { if (value) Voices = 1; else OnPropertyChanged(); } }
    public bool IsVoices2 { get => _voices == 2; set { if (value) Voices = 2; else OnPropertyChanged(); } }
    public bool IsVoices3 { get => _voices == 3; set { if (value) Voices = 3; else OnPropertyChanged(); } }
    public bool HasHarmony => _voices >= 2;

    // ── words between parentheses ──────────────────────────────────────

    /// <summary>Where the "(…)" words of the lyrics go: 0 = automatic, 2 = V2, 3 = V3. They never stay in the lead.</summary>
    public int ParenVoice
    {
        get => _parenVoice;
        set
        {
            _parenVoice = value is 2 or 3 ? value : 0;
            OnPropertyChanged(); OnPropertyChanged(nameof(IsParenAuto)); OnPropertyChanged(nameof(IsParenV2)); OnPropertyChanged(nameof(IsParenV3));
            RebuildVoiceLines();
            OnPropertyChanged(nameof(ParenHint)); OnPropertyChanged(nameof(ImportPlan)); OnPropertyChanged(nameof(ReplaceInfo)); OnPropertyChanged(nameof(HasExistingNotes));
        }
    }
    public bool IsParenAuto { get => _parenVoice == 0; set { if (value) ParenVoice = 0; else OnPropertyChanged(); } }
    public bool IsParenV2 { get => _parenVoice == 2; set { if (value) ParenVoice = 2; else OnPropertyChanged(); } }
    public bool IsParenV3 { get => _parenVoice == 3; set { if (value) ParenVoice = 3; else OnPropertyChanged(); } }
    /// <summary>The lyrics (or the chart's lyrics, or the last result) have words between parentheses.</summary>
    public bool HasParenLyrics => _lyricsText.Contains('(') || _result?.ParenCount > 0;
    /// <summary>The parentheses choice only matters outside a duet: there ( ) simply means singer B.</summary>
    public bool ShowParenChoice => HasParenLyrics && _arrangement != VocalArrangement.DuetAlt;
    public string ParenHint => L.X("Ahora irían a {0}{1}", VoiceConfig.GetShortLabel(ParenTarget), _parenVoice == 0
        ? IsDuetImport ? L.T(" (dueto: V1 y V2 son los dos cantantes).")
          : ParenTarget == VoiceId.Harmony3 ? L.T(" (V2 ya tiene notas y se conservan).") : "."
        : ".");

    private bool IsDuetImport => HasSingersResult && _splitSingers && _result?.Singers is not null;

    /// <summary>
    /// The voice the parenthesised words land in: the user's choice, else V2 — or V3 when two voices
    /// are already in use (a duet puts the singers in V1 / V2; without an automatic backing line an
    /// existing V2 is left alone).
    /// </summary>
    public VoiceId ParenTarget
    {
        get
        {
            if (_parenVoice == 2) return VoiceId.Harmony2;
            if (_parenVoice == 3) return VoiceId.Harmony3;
            if (IsDuetImport) return VoiceId.Harmony3;
            // an automatic backing line replaces V2 anyway; without one, notes already in V2 are kept
            bool autoBackingToV2 = _result is not null
                ? _result.Harmonies.Any(h => h.Detected && h.Notes.Any(n => !n.Paren))
                : _voices >= 2;
            if (!autoBackingToV2 && _main.NotesOf(VoiceId.Harmony2).Count > 0) return VoiceId.Harmony3;
            return VoiceId.Harmony2;
        }
    }
    public string HarmonyHint => _voices switch
    {
        1 => L.T("Solo la voz principal → V0. Las palabras entre paréntesis de la letra, si las hay, nunca se quedan en la principal: van a V2 (o a V3 si V2 ya está ocupada)."),
        2 => L.T("Separa la voz principal de los coros (modelo de karaoke, ≈ 1–2 min más) y analiza los coros de forma polifónica. Principal → V0; coros → V2 con su propio tono: mismas sílabas donde cantan juntos, notas sin letra donde cantan otra cosa."),
        _ => L.T("Separa la principal de los coros y analiza los coros de forma polifónica (≈ 1–2 min más). Principal → V0; voz aguda de los coros → V2; voz grave → V3. Donde los coros cantan otra letra salen notas sin letra: escríbela después o márcala en la letra con ( ), { } o {3: }."),
    };
    public bool ReplaceHarmony { get => _replaceHarmony; set { _replaceHarmony = value; OnPropertyChanged(); } }
    public string ReplaceHarmonyLabel => _voices >= 3
        ? L.F($"Reemplazar las notas que ya tienen V2 ({_main.NotesOf(VoiceId.Harmony2).Count}) y V3 ({_main.NotesOf(VoiceId.Harmony3).Count})")
        : L.F($"Reemplazar las notas que ya tiene V2 ({_main.NotesOf(VoiceId.Harmony2).Count})");

    /// <summary>Which voices already have notes that the import will replace (undo brings them back).</summary>
    public string ReplaceInfo
    {
        get
        {
            var targets = new List<VoiceId> { VoiceId.Main };
            if (_voices >= 2) { targets.Add(VoiceId.Harmony2); if (_copyLeadToV1) targets.Add(VoiceId.Harmony1); }
            if (_voices >= 3) targets.Add(VoiceId.Harmony3);
            if (HasParenLyrics && !targets.Contains(ParenTarget)) targets.Add(ParenTarget);
            var existing = targets.Where(v => _main.NotesOf(v).Count > 0)
                                  .Select(v => $"{VoiceConfig.GetShortLabel(v)} ({_main.NotesOf(v).Count})").ToList();
            return existing.Count == 0 ? "" : L.X("Al importar se reemplazan las notas que ya tienen {0} (se puede deshacer).", string.Join(", ", existing));
        }
    }
    public bool HasExistingNotes => ReplaceInfo.Length > 0;
    /// <summary>YARG / Rock Band: HARM1 is normally a copy of the lead when harmonies exist.</summary>
    public bool CopyLeadToV1 { get => _copyLeadToV1; set { _copyLeadToV1 = value; OnPropertyChanged(); OnPropertyChanged(nameof(ReplaceInfo)); OnPropertyChanged(nameof(HasExistingNotes)); OnPropertyChanged(nameof(ImportPlan)); } }

    // ── environment ───────────────────────────────────────────────────

    public bool EnvReady { get => _envReady; private set { _envReady = value; OnPropertyChanged(); OnPropertyChanged(nameof(NeedsInstall)); Raise(); } }
    public bool NeedsInstall => !_envReady && !_isInstalling && !_isChecking;
    public string EnvStatus { get => _envStatus; private set { _envStatus = value; OnPropertyChanged(); } }
    public string InstallHint => VocalAiEnvironment.HasTools
        ? L.T("Se instalan Python 3.11, PyTorch (CUDA) y los modelos en una carpeta propia (~5 GB). Solo la primera vez.")
        : L.F($"Falta la carpeta tools\\vocalai junto a la aplicación ({VocalAiEnvironment.ToolsDir}).");

    /// <summary>The quick installer finished: look again.</summary>
    public void Recheck() { if (!IsBusy) _ = CheckEnvironmentAsync(); }

    private async Task CheckEnvironmentAsync()
    {
        if (!VocalAiEnvironment.HasTools) { EnvStatus = L.T("Faltan los archivos del motor (tools\\vocalai)."); EnvReady = false; return; }
        if (!VocalAiEnvironment.IsInstalled)
        {
            EnvStatus = File.Exists(VocalAiEnvironment.PythonExe)
                ? L.T("El entorno está desactualizado: pulsa «Instalar / actualizar».")
                : L.T("El motor de IA no está instalado todavía.");
            EnvReady = false;
            return;
        }
        _isChecking = true;
        OnPropertyChanged(nameof(NeedsInstall));
        try
        {
            var check = await VocalAiRunner.CheckAsync(CancellationToken.None);
            EnvStatus = check.Summary;
            EnvReady = check.Ok;
        }
        catch (Exception ex)
        {
            EnvStatus = L.X("No se pudo comprobar el entorno: {0}", ex.Message);
            EnvReady = false;
        }
        finally
        {
            _isChecking = false;
            OnPropertyChanged(nameof(NeedsInstall));
        }
    }

    private async Task InstallAsync()
    {
        _isInstalling = true;
        IsBusy = true;
        OnPropertyChanged(nameof(NeedsInstall));
        _cts = new CancellationTokenSource();
        StageText = L.T("Instalando el motor…");
        Progress = 0;
        try
        {
            await VocalAiEnvironment.InstallAsync(new Progress<string>(AppendLog), _cts.Token);
            StageText = L.T("Instalación terminada.");
            await CheckEnvironmentAsync();
        }
        catch (OperationCanceledException) { StageText = L.T("Instalación cancelada."); AppendLog(L.T("Cancelado.")); }
        catch (Exception ex) { StageText = L.T("Error al instalar."); AppendLog("ERROR: " + ex.Message); AppLog.Error("vocalai install", ex); }
        finally
        {
            _isInstalling = false;
            IsBusy = false;
            OnPropertyChanged(nameof(NeedsInstall));
        }
    }

    // ── generation ────────────────────────────────────────────────────

    public bool IsBusy { get => _isBusy; private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsEditable)); OnPropertyChanged(nameof(LyricsEditable)); Raise(); } }
    public bool IsEditable => !_isBusy;
    public string StageText { get => _stageText; private set { _stageText = value; OnPropertyChanged(); } }
    public double Progress { get => _progress; private set { _progress = value; OnPropertyChanged(); } }
    public string Log => _log.ToString();
    public bool CanGenerate => EnvReady && HasAudio && _workDir is not null && LineCount > 0 && !IsBusy;

    public bool HasResult => _result is not null;
    public string ResultSummary => _result is null ? "" :
        L.X("{0} notas en {1} frases{2}{3}{4}", _result.Notes.Count, _result.Phrases.Count, _result.ReviewCount > 0 ? L.F($" · {_result.ReviewCount} para revisar (sin voz clara o letra dudosa)") : "", _result.Source == "separated" ? L.T(" · voz separada con Demucs") : "", string.Concat(_result.Harmonies.Select((h, k) => h.Detected
            ? L.F($" · coros → {VoiceConfig.GetShortLabel(k == 0 ? VoiceId.Harmony2 : VoiceId.Harmony3)}: {h.Stats.Notes} notas ({h.Stats.Extra} sin letra)")
            : L.F($" · coros {k + 1}: no detectados"))));
    public bool HasHarmonyResult => _result?.Harmonies.Any(h => h.Detected) == true;

    // ── duet: two people singing lead lines ───────────────────────────

    public bool HasSingersResult => _result?.Singers is { TwoSingers: true };
    public string SingersInfo => _result?.Singers is { TwoSingers: true } s
        ? _result.Duet.Count == 2
        ? L.F($"Un hombre y una mujer: {(_result.Duet.First(v => v.Singer == 1).Who == "man" ? L.T("él es A y ella B") : L.T("ella es A y él B"))} ({s.Counts.ElementAtOrDefault(0)} + {s.Counts.ElementAtOrDefault(1)} frases, {s.Lines.Values.Count(v => v == 3)} de los dos).")
        : L.F($"Se detectaron dos cantantes en la voz principal ({s.Counts.ElementAtOrDefault(0)} + {s.Counts.ElementAtOrDefault(1)} frases, similitud {s.InterSimilarity:0.00}).")
        : "";
    /// <summary>Duet layout: V1 = first singer's lines, V2 = second singer's lines, backing → V3.</summary>
    public bool SplitSingers { get => _splitSingers; set { _splitSingers = value; OnPropertyChanged(); OnPropertyChanged(nameof(ImportPlan)); OnPropertyChanged(nameof(ShowSingerLines)); OnPropertyChanged(nameof(ParenHint)); OnPropertyChanged(nameof(ReplaceInfo)); OnPropertyChanged(nameof(HasExistingNotes)); } }

    /// <summary>One row per lyric line so the user can fix who sings it before importing.</summary>
    public ObservableCollection<SingerLineViewModel> SingerLines { get; } = [];
    /// <summary>The list covers the lyrics while the user checks it.</summary>
    public bool ShowSingerLines => HasSingersResult && _splitSingers && _reviewing;
    public bool CanReviewSingers => HasSingersResult && _splitSingers && !_reviewing;
    private bool _reviewing = true;
    public ICommand ToggleReviewCommand { get; }
    public ICommand SwapSingersCommand { get; }
    public string SingerLinesHint => _result?.Singers is { } s
        ? L.F($"Marca A, B o los dos (AB) en cada línea si el reparto está mal ({s.Counts.ElementAtOrDefault(0)} A · {s.Counts.ElementAtOrDefault(1)} B). Las líneas con «?» son dudosas: escúchalas con ▶.")
        : "";

    // ── a few lines the user answers for name the rest ──

    public ICommand NameTheRestCommand { get; }
    public ICommand ResetSingersCommand { get; }
    private string _samplesOutcome = "";

    private int SamplesOf(int singer) => SingerLines.Count(l => l.IsSample && l.Singer == singer);

    public string SamplesHint
    {
        get
        {
            if (_result?.Singers is not { TwoSingers: true } s) return "";
            if (_samplesOutcome.Length > 0) return _samplesOutcome;
            if (s.Prints.Count == 0) return L.T("Para reconocer las demás líneas por la voz, genera otra vez: este resultado es de una versión anterior.");
            int a = SamplesOf(1), b = SamplesOf(2), n = SingerSamples.Needed;
            return a >= n && b >= n
                ? L.F($"Muestras: A {a}, B {b}. Pulsa «Reconocer el resto».")
                : L.F($"Si el reparto falla, corrige o marca con ✓ al menos {n} líneas de cada uno que cante solo (de 1 s o más) y pulsa «Reconocer el resto». Llevas A {a}, B {b}.");
        }
    }

    private void NameTheRest()
    {
        if (_result?.Singers is not { } s) return;
        var r = s.NameTheRest(LongEnough(), _result.Duet.Count == 2);
        string same = L.T("Se deja el reparto detectado, con tus correcciones: ");
        _samplesOutcome = r.Outcome switch
        {
            SamplesOutcome.Applied => L.F($"Reconocidas por la voz: cambian {r.Changed} líneas (en cursiva). Escucha algunas; «Reparto detectado» vuelve atrás."),
            SamplesOutcome.AlreadyRight => L.X("{0}ya acertaba todas tus muestras. Si hay líneas mal, corrígelas y prueba otra vez.", same),
            SamplesOutcome.TooAlike => L.X("{0}las dos voces se parecen demasiado para distinguirlas así.", same),
            SamplesOutcome.SamplesDisagree => L.X("{0}tus muestras no se distinguen bien entre sí. Elige líneas más largas donde cante uno solo.", same),
            SamplesOutcome.FewChanges => L.X("{0}la voz no lo contradice con claridad.", same),
            SamplesOutcome.Unsure => L.X("{0}hay demasiadas líneas dudosas. Corrige o marca unas cuantas más y prueba otra vez.", same),
            SamplesOutcome.TooMany => L.X("{0}cambiaría demasiado con estas muestras. Marca también con ✓ líneas que ya estén bien; si casi todo sale al revés, usa «A ↔ B».", same),
            SamplesOutcome.NoPrints => L.X("{0}este resultado no guarda las voces; genera otra vez.", same),
            _ => L.X("{0}faltan muestras (al menos {1} de cada uno).", same, SingerSamples.Needed),
        };
        AppendLog(L.X("Dueto: {0}", _samplesOutcome));
        RefreshSingerLines();
    }

    /// <summary>The lines that hold enough voice to be compared.</summary>
    private Func<int, bool> LongEnough()
    {
        var length = SingerLines.GroupBy(l => l.Line).ToDictionary(g => g.Key, g => g.Max(l => l.EndS - l.StartS));
        return l => length.GetValueOrDefault(l) >= SingerSamples.MinSeconds;
    }

    private void ResetSingers()
    {
        if (_result?.Singers is not { } s) return;
        s.Reset();
        _samplesOutcome = "";
        RefreshSingerLines();
    }

    internal void Confirm(int line, bool on)
    {
        if (_result?.Singers is not { } s) return;
        if (on) s.Confirmed.Add(line); else s.Confirmed.Remove(line);
        _samplesOutcome = "";
        RefreshSingerLines();
    }

    private void RefreshSingerLines()
    {
        if (_result?.Singers is not { } s) return;
        foreach (var row in SingerLines) row.RefreshFromResult(s.SingerOf(row.Line));
        OnPropertyChanged(nameof(ImportPlan)); OnPropertyChanged(nameof(SingersInfo)); OnPropertyChanged(nameof(SingerLinesHint));
        OnPropertyChanged(nameof(SamplesHint));
        (NameTheRestCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ResetSingersCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    internal bool IsConfirmed(int line) => _result?.Singers?.Confirmed.Contains(line) == true;
    internal bool DiffersFromDetected(int line) =>
        _result?.Singers is { } s && s.Detected.TryGetValue(line.ToString(), out var d) && d != s.SingerOf(line);

    private void BuildSingerLines()
    {
        SingerLines.Clear();
        _reviewing = true;
        _samplesOutcome = "";
        OnPropertyChanged(nameof(SamplesHint));
        if (_result?.Singers is not { TwoSingers: true } s) return;
        foreach (var ph in _result.Phrases.OrderBy(p => p.Start))
            SingerLines.Add(new SingerLineViewModel(this, ph.Line, ph.Text, ph.Start, ph.End, s.SingerOf(ph.Line), s.ConfidenceOf(ph.Line)));
        OnPropertyChanged(nameof(SamplesHint));
    }

    internal void SetSinger(int line, int singer)
    {
        if (_result?.Singers is not { } s || s.SingerOf(line) == singer) return;
        s.SetSinger(line, singer);
        Confirm(line, true);        // what the user corrects is known: it serves as a sample
    }

    private void SwapSingers()
    {
        if (_result?.Singers is null) return;
        _result.SwapSingers();
        RefreshSingerLines();
    }

    internal void PlayLine(double startS, double endS) => _main.PlayRange(startS * 1000.0, endS * 1000.0);

    /// <summary>What Import will do with the current result and options.</summary>
    public string ImportPlan
    {
        get
        {
            if (_result is null) return "";
            var plan = BuildImportPlan();
            var parts = new List<string>();
            if (IncludesLead) parts.Add(L.F($"V0 ← principal ({_result.Notes.Count(n => InSpan(n.Start * 1000))})"));
            foreach (var (voice, all, _) in plan)
            {
                if (!Includes(voice, plan)) continue;
                var notes = all.Where(n => InSpan(n.StartMs)).ToList();
                if (notes.Count == 0) continue;
                int paren = notes.Count(n => n.Voice == voice && ParenNoteIds.Contains(n));
                var what = new List<string>();
                if (voice == VoiceId.Harmony1 && plan.IsLeadCopy) what.Add(L.T("copia de la principal"));
                if (plan.SingerOf.TryGetValue(voice, out var singer)) what.Add(L.F($"cantante {singer} ({notes.Count - paren})"));
                else if (notes.Count - paren > 0) what.Add($"{(_arrangement is VocalArrangement.DuetHarm or VocalArrangement.Trio ? (voice == VoiceId.Harmony3 ? L.T("voz grave") : L.T("2.ª voz")) : L.T("coros"))} ({notes.Count - paren})");
                if (paren > 0) what.Add(L.F($"letra entre paréntesis ({paren})"));
                if (what.Count > 0) parts.Add($"{VoiceConfig.GetShortLabel(voice)} ← {string.Join(" + ", what)}");
            }
            if (parts.Count == 0) return L.T("Con esta elección no hay nada que importar.");
            var kept = new[] { VoiceId.Main, VoiceId.Harmony1, VoiceId.Harmony2, VoiceId.Harmony3 }
                .Where(v => _main.NotesOf(v).Count > 0 && !(v == VoiceId.Main ? IncludesLead : plan.Any(p => p.Voice == v && Includes(v, plan))))
                .Select(VoiceConfig.GetShortLabel).ToList();
            return (OnlySelection ? L.F($"Al importar, solo entre {TimeSpan.FromMilliseconds(_selStart):m\\:ss} y {TimeSpan.FromMilliseconds(_selEnd):m\\:ss}: ") : L.T("Al importar: "))
                   + string.Join(" · ", parts)
                   + (kept.Count > 0 ? L.F($" · se conservan {string.Join(", ", kept)}") : "");
        }
    }

    /// <summary>Inside the span the import is limited to (always true without one).</summary>
    private bool InSpan(double startMs) => !OnlySelection || (startMs >= _selStart && startMs < _selEnd);

    private readonly HashSet<VocalNote> ParenNoteIds = new(ReferenceEqualityComparer.Instance);

    private sealed class ImportPlanData : List<(VoiceId Voice, List<VocalNote> Notes, List<VocalPhrase> Phrases)>
    {
        public bool IsLeadCopy;
        public Dictionary<VoiceId, string> SingerOf = [];
    }

    /// <summary>
    /// What goes where. The "(…)" words always end in <see cref="ParenTarget"/>, merged with whatever
    /// else lands in that voice (automatic backing notes that overlap them are dropped).
    /// </summary>
    private ImportPlanData BuildImportPlan()
    {
        var plan = new ImportPlanData();
        ParenNoteIds.Clear();
        if (_result is null) return plan;
        var harms = _result.Harmonies.Where(h => h.Detected).ToList();
        var byVoice = new Dictionary<VoiceId, (List<VocalNote> Notes, List<VocalPhrase> Phrases)>();
        void Put(VoiceId v, List<VocalNote> notes, List<VocalPhrase> phrases)
        {
            if (byVoice.TryGetValue(v, out var cur))
                byVoice[v] = (VocalAiResult.Merge(cur.Notes, notes), VocalAiResult.MergePhrases(cur.Phrases, phrases));
            else byVoice[v] = (notes, phrases);
        }
        if (IsDuetImport)
        {
            // duet: each singer's lead lines in their own harmony track, the backing vocals after them.
            // V1 keeps every phrase of the lead: the game scores V2 / V3 inside V1's phrases.
            Put(VoiceId.Harmony1, _result.SingerNotes(1, VoiceId.Harmony1), _result.ToVocalPhrases(VoiceId.Harmony1));
            Put(VoiceId.Harmony2, _result.SingerNotes(2, VoiceId.Harmony2), _result.SingerPhrases(2, VoiceId.Harmony2));
            plan.SingerOf[VoiceId.Harmony1] = "A";
            plan.SingerOf[VoiceId.Harmony2] = "B";
            if (harms.Count > 0)
            {
                // [both] words carry a second note with the other singer's own pitch, and { } words (older
                // results keep them here) are the other singer's: both join that singer
                var bothA = harms[0].Notes.Where(n => n.Part is "both" or "over" && _result.LineSinger(n.Line) == 2).ToList();
                var bothB = harms[0].Notes.Where(n => n.Part is "both" or "over" && _result.LineSinger(n.Line) != 2).ToList();
                if (bothB.Count > 0) Put(VoiceId.Harmony2, VocalAiResult.Convert(bothB, VoiceId.Harmony2), []);
                if (bothA.Count > 0) Put(VoiceId.Harmony1, VocalAiResult.Convert(bothA, VoiceId.Harmony1), []);
                // what the analysis hears in the backing while A sings is B joining in (→ V2), while B sings
                // it is A (→ V1); with nobody on lead it is the coros (→ V3)
                var auto = harms[0].Notes.Where(n => !n.IsWritten && !_writtenOnly).ToList();
                // (a man + woman duet already has both voices, each from its own stem: only the coros are new)
                bool own = _result.Duet.Count == 2;
                var joinB = own ? [] : auto.Where(n => _result.SingerAt(n.Start) == 1).ToList();
                var joinA = own ? [] : auto.Where(n => _result.SingerAt(n.Start) == 2).ToList();
                var coros = auto.Where(n => _result.SingerAt(n.Start) == 0).ToList();
                if (joinB.Count > 0)
                {
                    var v2 = VocalAiResult.Convert(joinB, VoiceId.Harmony2);
                    var lines = joinB.Select(n => _result.Notes.FirstOrDefault(m => m.Start <= n.Start && n.Start < m.End)?.Line ?? -1).ToHashSet();
                    Put(VoiceId.Harmony2, v2, VocalAiResult.Convert(_result.Phrases.Where(p => lines.Contains(p.Line)).ToList(), VoiceId.Harmony2));
                }
                if (joinA.Count > 0) Put(VoiceId.Harmony1, VocalAiResult.Convert(joinA, VoiceId.Harmony1), []);
                if (coros.Count > 0)
                {
                    var v3 = VocalAiResult.Convert(coros, VoiceId.Harmony3);
                    Put(VoiceId.Harmony3, v3, VocalPhrase.Generate(v3, VoiceId.Harmony3));
                }
            }
        }
        else
        {
            for (int k = 0; k < harms.Count && k < 2; k++)
            {
                var target = k == 0 ? VoiceId.Harmony2 : VoiceId.Harmony3;
                var auto = harms[k].AutoNotes(target);
                if (auto.Count > 0) Put(target, auto, harms[k].AutoPhrases(target));
                var written = VocalAiResult.Convert(harms[k].Notes.Where(n => n.Part is "both" or "over" or "over3").ToList(), target);
                if (written.Count > 0) Put(target, written, []);
            }
            if (harms.Any(h => h.Notes.Any(n => !n.Paren)) && _copyLeadToV1)
            {
                plan.IsLeadCopy = true;
                Put(VoiceId.Harmony1, _result.ToVocalNotes(VoiceId.Harmony1), _result.ToVocalPhrases(VoiceId.Harmony1));
            }
        }
        var paren = _result.ParenNotes(ParenTarget);
        if (paren.Count > 0)
        {
            foreach (var n in paren) ParenNoteIds.Add(n);
            Put(ParenTarget, paren, _result.ParenPhrases(ParenTarget));
            // a lead copy in V1 only makes sense when V2 / V3 exist; the written backing makes them exist
            if (!IsDuetImport && _copyLeadToV1 && !byVoice.ContainsKey(VoiceId.Harmony1))
            {
                plan.IsLeadCopy = true;
                Put(VoiceId.Harmony1, _result.ToVocalNotes(VoiceId.Harmony1), _result.ToVocalPhrases(VoiceId.Harmony1));
            }
        }
        foreach (var v in new[] { VoiceId.Harmony1, VoiceId.Harmony2, VoiceId.Harmony3 })
            if (byVoice.TryGetValue(v, out var x)) plan.Add((v, x.Notes, x.Phrases));
        return plan;
    }

    /// <summary>Generates with the current lyrics and options and waits (a batch: then <see cref="ImportResult"/>).</summary>
    public Task GenerateAndWaitAsync(CancellationToken ct)
    {
        ct.Register(() => _cts?.Cancel());
        return GenerateAsync();
    }

    private async Task GenerateAsync()
    {
        if (_audio is null || _workDir is null) return;
        _result = null;
        _main.PausePlayback();
        SaveOptions();
        OnPropertyChanged(nameof(HasResult)); OnPropertyChanged(nameof(ResultSummary)); OnPropertyChanged(nameof(ImportPlan));
        IsBusy = true;
        _cts = new CancellationTokenSource();
        Progress = 0;
        StageText = L.T("Preparando…");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var req = new VocalAiRequest
            {
                AudioPath = _audio.Value.Path, IsVocals = _audio.Value.IsVocals,
                LyricsText = LyricsText, Lang = _lang, WorkDir = _workDir,
                TimedAlignJson = _useChartTiming && _chart is not null ? VocalAiRunner.ChartTimedAlignment(_chart, _lang) : null,
                Voices = _voices, Arrangement = _arrangement.Flag(), SingersByVoice = _singersByVoice,
                Hints = VocalHints.Lines(HintRange, _hintV2, _hintV3),
            };
            // stage weights → one bar (Demucs and each karaoke split are the slow parts); a stage
            // that runs several times (karaoke per split, pitch per voice) shares its span
            bool sep = !_audio.Value.IsVocals;
            int karaokeRuns = Math.Max(0, _voices - 1), pitchRuns = _voices;
            var weights = new List<(string Stage, double W, int Runs)>();
            if (sep) weights.Add(("separate", 40, 1));
            if (karaokeRuns > 0) weights.Add(("karaoke", 45 * karaokeRuns, karaokeRuns));
            weights.Add(("pitch", 6 * pitchRuns, pitchRuns));
            weights.Add(("align", _useChartTiming ? 1 : 25, 1));
            weights.Add(("notes", 2, 1));
            double total = weights.Sum(w => w.W);
            var stageStart = new Dictionary<string, double>();
            double acc = 0;
            foreach (var (stage, w, _) in weights) { stageStart[stage] = acc / total * 100; acc += w; }
            var seen = new Dictionary<string, int>();
            string lastStage = "";
            var progress = new Progress<VocalAiProgress>(p =>
            {
                if (stageStart.TryGetValue(p.Stage, out var lo))
                {
                    var (_, w, runs) = weights.First(x => x.Stage == p.Stage);
                    double span = w / total * 100 / runs;
                    if (lastStage != p.Stage) seen[p.Stage] = seen.GetValueOrDefault(p.Stage) + 1;
                    lo += span * Math.Clamp(seen.GetValueOrDefault(p.Stage) - 1, 0, runs - 1);
                    Progress = lo + span * Math.Clamp(p.Pct, 0, 100) / 100.0;
                }
                lastStage = p.Stage;
                StageText = $"{p.StageLabel}: {p.Message}";
                if (p.Stage == "warn") AppendLog(L.X("Aviso: {0}", p.Message));
            });
            _result = await VocalAiRunner.RunAsync(req, progress, new Progress<string>(AppendLog), _cts.Token);
            Progress = 100;
            StageText = L.F($"Listo en {sw.Elapsed.TotalSeconds:0} s. Revisa la vista previa (clic = escuchar desde ahí) e importa.");
            SaveOptions();
            AppendLog(L.F($"Resultado: {ResultSummary}"));
        }
        catch (OperationCanceledException) { StageText = L.T("Cancelado."); AppendLog(L.T("Cancelado.")); }
        catch (Exception ex)
        {
            StageText = L.X("Error: {0}", ex.Message);
            AppendLog("ERROR: " + ex.Message);
            AppLog.Error("vocalai run", ex);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasResult)); OnPropertyChanged(nameof(ResultSummary)); OnPropertyChanged(nameof(HasHarmonyResult));
            BuildSingerLines();
            OnPropertyChanged(nameof(HasSingersResult)); OnPropertyChanged(nameof(SingersInfo)); OnPropertyChanged(nameof(ImportPlan));
            OnPropertyChanged(nameof(ShowSingerLines)); OnPropertyChanged(nameof(SingerLinesHint));
            OnPropertyChanged(nameof(HasParenLyrics)); OnPropertyChanged(nameof(ShowParenChoice)); OnPropertyChanged(nameof(ParenHint)); OnPropertyChanged(nameof(ReplaceInfo)); OnPropertyChanged(nameof(HasExistingNotes));
        }
    }

    private void Import()
    {
        if (_result is null) return;
        if (_writtenOnly) _result.DropBacking();
        _main.PausePlayback();
        _main.SetGuideNotes(null);
        bool span = OnlySelection;
        void Put(IReadOnlyList<VocalNote> n, IReadOnlyList<VocalPhrase> p, VoiceId v)
        {
            if (span) _main.ImportVocalNotesInRange(n, p, v, _selStart, _selEnd);
            else _main.ImportVocalNotes(n, p, v, replace: true);
        }
        var plan = BuildImportPlan();
        if (IncludesLead) Put(_result.ToVocalNotes(_voice), _result.ToVocalPhrases(_voice), _voice);
        foreach (var (voice, vnotes, vphrases) in plan)
            if (Includes(voice, plan)) Put(vnotes, vphrases, voice);
        _main.EnsureHarmonyPhraseCoverage();
        SaveOptions();
        Imported?.Invoke();
    }

    private void OpenFolder()
    {
        if (_workDir is null) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{_workDir}\"") { UseShellExecute = true }); }
        catch { /* ignore */ }
    }

    private void AppendLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        // keep the log readable: drop tqdm carriage-return spam
        var text = line.Contains('\r') ? line[(line.LastIndexOf('\r') + 1)..] : line;
        if (text.Length > 400) text = text[..400] + "…";
        _log.AppendLine(text);
        if (_log.Length > 60_000) _log.Remove(0, _log.Length - 50_000);
        OnPropertyChanged(nameof(Log));
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(CanGenerate));
        void Refresh()
        {
            foreach (var c in new[] { LoadTxtCommand, InstallCommand, GenerateCommand, CancelCommand, ImportCommand, OpenFolderCommand, StripHeadersCommand, FixLyricsCommand, UndoFixCommand, PlayPreviewCommand, ClearSelectionCommand })
                (c as RelayCommand)?.RaiseCanExecuteChanged();
        }
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) Refresh();
        else d.BeginInvoke(Refresh);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        // everything that changes what the import writes also changes the preview
        if (name == nameof(ImportPlan)) RebuildPreview();
        if (name == nameof(ShowSingerLines)) OnPropertyChanged(nameof(CanReviewSingers));
    }
}

/// <summary>Which voices «Importar» replaces.</summary>
public enum ImportScope { All, Lead, Backing }

/// <summary>A lyric line of a duet: who sings it (editable) and how sure the detector was.</summary>
public sealed class SingerLineViewModel : INotifyPropertyChanged
{
    private readonly VocalAiViewModel _owner;
    private int _singer;

    public SingerLineViewModel(VocalAiViewModel owner, int line, string text, double startS, double endS, int singer, double confidence)
    {
        _owner = owner; Line = line; Text = text; StartS = startS; EndS = endS; _singer = singer; Confidence = confidence;
        PlayCommand = new RelayCommand(() => _owner.PlayLine(StartS, EndS));
    }

    public int Line { get; }
    public string Text { get; }
    public double StartS { get; }
    public double EndS { get; }
    public double Confidence { get; }
    public string TimeLabel => TimeSpan.FromSeconds(StartS).ToString(@"m\:ss");
    public int Singer => _singer;
    /// <summary>The user answers for this line: it is not changed, and it serves as a sample of the voice.</summary>
    public bool IsConfirmed { get => _owner.IsConfirmed(Line); set => _owner.Confirm(Line, value); }
    public bool IsSample => IsConfirmed && _singer is 1 or 2 && EndS - StartS >= SingerSamples.MinSeconds;
    /// <summary>Not as the detector left it.</summary>
    public bool IsChanged => _owner.DiffersFromDetected(Line);
    public FontStyle TextStyle => IsChanged && !IsConfirmed ? FontStyles.Italic : FontStyles.Normal;
    public Brush SingerBrush => VocalAiViewModel.SingerColour(_singer);
    public string TextTip => Text + (IsConfirmed ? L.T("\n(comprobada por ti)") : IsChanged ? L.T("\n(cambiada por la voz o por una pista)") : L.T("\n(como la detectó el programa)"));
    public bool IsUncertain => Confidence < 0.3 && !IsConfirmed;
    public string UncertainMark => IsUncertain ? "?" : "";
    public string GroupName => "singer" + Line;
    public ICommand PlayCommand { get; }

    public bool IsA { get => _singer == 1; set { if (value) Set(1); } }
    public bool IsB { get => _singer == 2; set { if (value) Set(2); } }
    public bool IsBoth { get => _singer == 3; set { if (value) Set(3); } }

    private void Set(int singer)
    {
        if (_singer == singer) return;
        _singer = singer;
        _owner.SetSinger(Line, singer);
    }

    internal void RefreshFromResult(int singer)
    {
        _singer = singer;
        OnPropertyChanged("");      // all of it
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
