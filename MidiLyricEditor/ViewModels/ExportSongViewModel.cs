using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// "Exportar canción…": a new folder with notes.mid (all edits), song.ini (edited credits
/// and metadata) and the audio / art copied from the song folder — ready for the game.
/// </summary>
public sealed class ExportSongViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private readonly string? _sourceFolder;
    private readonly SongIni _ini;
    private string _baseFolder;
    private string _folderName;
    private string _name = "", _artist = "", _album = "", _genre = "", _year = "", _charter = "", _loadingPhrase = "";
    private int _diffVocals = 3, _diffVocalsHarm = -1;
    private bool _copyAudio = true, _copyMedia = true, _copyOther = true, _includeChart, _openAfter = true;
    private string _status = "";

    public ExportSongViewModel(MainViewModel main)
    {
        _main = main;
        _sourceFolder = main.LoadedFilePath is { } p ? Path.GetDirectoryName(p) : null;
        _ini = SongIni.TryLoad(_sourceFolder) ?? new SongIni();

        _name = _ini.Get("name") ?? "";
        _artist = _ini.Get("artist") ?? "";
        _album = _ini.Get("album") ?? "";
        _genre = _ini.Get("genre") ?? "";
        _year = _ini.Get("year") ?? "";
        _charter = _ini.Get("charter") ?? _ini.Get("frets") ?? "";
        _loadingPhrase = _ini.Get("loading_phrase") ?? "";
        if (_name.Length == 0 && _sourceFolder is not null)
        {
            // "Artist - Name" folders are the convention
            var folder = Path.GetFileName(_sourceFolder);
            int dash = folder.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) { _artist = _artist.Length > 0 ? _artist : folder[..dash]; _name = folder[(dash + 3)..]; }
            else _name = folder;
        }
        bool hasVocals = main.Notes.Any(n => n.Voice == VoiceId.Main);
        bool hasHarm = main.Notes.Any(n => n.Voice != VoiceId.Main);
        int iniVocals = _ini.GetInt("diff_vocals", -1);
        int iniHarm = _ini.GetInt("diff_vocals_harm", -1);
        _diffVocals = hasVocals ? (iniVocals >= 0 ? iniVocals : 3) : iniVocals;
        _diffVocalsHarm = hasHarm ? (iniHarm >= 0 ? iniHarm : _diffVocals) : iniHarm;
        _includeChart = false;
        OwnLipsync = Services.VocalAi.LipsyncRunner.OwnLipsyncFile(_sourceFolder);

        var parent = _sourceFolder is not null ? Path.GetDirectoryName(_sourceFolder) : null;
        _baseFolder = AppSettings.ExportFolder.Length > 0 && Directory.Exists(AppSettings.ExportFolder)
            ? AppSettings.ExportFolder
            : parent ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        if (_charter.Length == 0) _charter = AppSettings.Charter;
        _folderName = SongExporter.SuggestFolderName(_artist, _name);
        if (_sourceFolder is not null && string.Equals(Path.Combine(_baseFolder, _folderName), _sourceFolder, StringComparison.OrdinalIgnoreCase))
            _folderName += " (export)";

        BrowseCommand = new RelayCommand(() => BrowseRequested?.Invoke());
        EditDataCommand = new RelayCommand(() => { _editingData = !_editingData; OnPropertyChanged(nameof(IsEditingData)); });
        FixVoicesCommand = new RelayCommand(() => { Status = _main.FixVocalIssues(); RefreshWarnings(); });
        SeeCommand = new RelayCommand<ExportWarning>(w => { GoTo = w; CloseRequested?.Invoke(); });
        Cover = SongSummary.LoadCover(_sourceFolder is null ? null : SongSummary.FindCover(_sourceFolder), 280);
        if (_sourceFolder is null || !Directory.EnumerateFiles(_sourceFolder).Any(SongExporter.IsAudio)) Missing.Add(L.T("La carpeta no tiene audio: la canción no sonará."));
        if (Cover is null) Missing.Add(L.T("No tiene carátula (album.png o album.jpg)."));
        RefreshWarnings();
        ExportCommand = new RelayCommand(Export, () => _folderName.Trim().Length > 0 && _baseFolder.Trim().Length > 0);
    }

    public event Action? BrowseRequested;
    public event Action<string>? Exported;
    public event Action? CloseRequested;

    // ── what is exported and what is wrong with it ────────────────────

    public System.Windows.Media.ImageSource? Cover { get; }
    public bool HasNoCover => Cover is null;
    public string ArtistLine => string.Join(", ", new[] { _artist.Trim(), _year.Trim() }.Where(s => s.Length > 0));
    public IReadOnlyList<PartLight> Parts
    {
        get
        {
            int harmonies = VoiceIds.Harmonies.Count(v => _main.Notes.Any(n => n.Voice == v));
            var list = new List<PartLight>
            {
                new(L.T("Voz"), _main.Notes.Any(n => n.Voice == VoiceId.Main), VocalsInfo),
                new(harmonies == 1 ? L.T("1 armonía") : harmonies == 0 ? L.T("Armonías") : L.F($"{harmonies} armonías"), harmonies > 0, VocalsInfo),
            };
            list.AddRange(_main.InstrumentTracks.Select(t => new PartLight(InstrumentMeta.DisplayName(t.Instrument), t.NotesByDifficulty.Values.Any(c => c.Count > 0),
                L.F($"{t.NotesByDifficulty[Difficulty.Expert].Count} notas en Experto"))));
            return list;
        }
    }

    public ICommand EditDataCommand { get; }
    private bool _editingData;
    /// <summary>The credits are already in the project settings: here they only open when they have to change.</summary>
    public bool IsEditingData => _editingData;

    public ICommand FixVoicesCommand { get; }
    public ICommand SeeCommand { get; }
    /// <summary>The problem to show in the editor once the window is closed («Ver»).</summary>
    public ExportWarning? GoTo { get; private set; }
    /// <summary>Things that are not in the folder (audio, cover): nothing to jump to.</summary>
    public List<string> Missing { get; } = [];
    public IReadOnlyList<ExportWarning> Warnings { get => _warnings; private set { _warnings = value; OnPropertyChanged(); } }
    private IReadOnlyList<ExportWarning> _warnings = [];
    public string WarningsLabel => _warnings.Count + Missing.Count == 0 ? L.T("todo en orden") : _main.WarningCount + Missing.Count is 1 ? L.T("1 aviso") : L.F($"{_main.WarningCount + Missing.Count} avisos");
    public bool HasNoWarnings => _warnings.Count + Missing.Count == 0;
    public bool CanFixVoices => _warnings.Any(w => w.CanFix);

    private void RefreshWarnings()
    {
        Warnings = _main.CollectWarnings();
        OnPropertyChanged(nameof(WarningsLabel));
        OnPropertyChanged(nameof(HasNoWarnings));
        OnPropertyChanged(nameof(CanFixVoices));
    }

    public ICommand BrowseCommand { get; }
    public ICommand ExportCommand { get; }

    public string SourceInfo => _sourceFolder is null ? L.T("Sin carpeta de origen.") : L.F($"Origen: {_sourceFolder}");

    // ── destination ───────────────────────────────────────────────────

    public string BaseFolder { get => _baseFolder; set { _baseFolder = value; OnPropertyChanged(); OnPropertyChanged(nameof(Destination)); OnPropertyChanged(nameof(FullPath)); Raise(); } }
    public string FolderName { get => _folderName; set { _folderName = value; OnPropertyChanged(); OnPropertyChanged(nameof(Destination)); OnPropertyChanged(nameof(FullPath)); Raise(); } }
    /// <summary>Folder name as typed, minus the characters Windows refuses (?, :, *, …).</summary>
    public string SafeFolderName
    {
        get
        {
            var s = _folderName.Trim();
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s.TrimEnd('.', ' ');
        }
    }
    public string Destination => Path.Combine(_baseFolder.Trim(), SafeFolderName);
    /// <summary>Where the song goes, as one path: the last folder is the one that is created.</summary>
    public string FullPath
    {
        get => Path.Combine(_baseFolder.Trim(), _folderName);
        set
        {
            var path = (value ?? "").Trim().TrimEnd('\\', '/');
            int cut = path.LastIndexOfAny(['\\', '/']);
            _baseFolder = cut < 0 ? "" : path[..cut] is { Length: 2 } drive ? drive + "\\" : path[..cut];
            _folderName = path[(cut + 1)..];
            OnPropertyChanged(nameof(BaseFolder)); OnPropertyChanged(nameof(FolderName)); OnPropertyChanged(nameof(Destination));
            Raise();
        }
    }
    public bool DestinationExists => Directory.Exists(Destination);

    // ── metadata ──────────────────────────────────────────────────────

    public string Name { get => _name; set { _name = value; OnPropertyChanged(); SuggestFolder(); } }
    public string Artist { get => _artist; set { _artist = value; OnPropertyChanged(); OnPropertyChanged(nameof(ArtistLine)); SuggestFolder(); } }
    public string Album { get => _album; set { _album = value; OnPropertyChanged(); } }
    public string Genre { get => _genre; set { _genre = value; OnPropertyChanged(); } }
    public string Year { get => _year; set { _year = value; OnPropertyChanged(); OnPropertyChanged(nameof(ArtistLine)); } }
    public string Charter { get => _charter; set { _charter = value; OnPropertyChanged(); } }
    public string LoadingPhrase { get => _loadingPhrase; set { _loadingPhrase = value; OnPropertyChanged(); } }

    public List<KeyValuePair<int, string>> DiffLevels { get; } =
    [
        new(-1, L.T("Sin pista")), new(0, L.T("0 · Sin dificultad")), new(1, "1"), new(2, "2"), new(3, "3"), new(4, "4"), new(5, "5"), new(6, L.T("6 · Máxima")),
    ];
    public int DiffVocals { get => _diffVocals; set { _diffVocals = value; OnPropertyChanged(); } }
    public int DiffVocalsHarm { get => _diffVocalsHarm; set { _diffVocalsHarm = value; OnPropertyChanged(); } }

    public string VocalsInfo
    {
        get
        {
            int v0 = _main.Notes.Count(n => n.Voice == VoiceId.Main);
            var harms = VoiceIds.Harmonies.Where(v => _main.Notes.Any(n => n.Voice == v)).Select(VoiceConfig.GetShortLabel).ToList();
            return v0 == 0 ? L.T("La canción no tiene notas de voz todavía.") :
                L.X("Voz principal: {0} notas{1}", v0, harms.Count > 0 ? L.F($" · armonías: {string.Join(", ", harms)}") : L.T(" · sin armonías"));
        }
    }

    // ── files ─────────────────────────────────────────────────────────

    public bool CopyAudio { get => _copyAudio; set { _copyAudio = value; OnPropertyChanged(); } }
    public bool CopyMedia { get => _copyMedia; set { _copyMedia = value; OnPropertyChanged(); } }
    public bool CopyOther { get => _copyOther; set { _copyOther = value; OnPropertyChanged(); } }
    public bool IncludeChart { get => _includeChart; set { _includeChart = value; OnPropertyChanged(); } }
    public bool HasChart => _sourceFolder is not null && Directory.GetFiles(_sourceFolder, "*.chart").Length > 0;
    public bool OpenAfter { get => _openAfter; set { _openAfter = value; OnPropertyChanged(); } }

    // ── lipsync for YARG (yarg-lipsync, tools\vocalai\lipsync) ─────────

    /// <summary>The AI Python environment is there (lipsync needs only its numpy and mido).</summary>
    public bool LipsyncAvailable { get; } = Services.VocalAi.LipsyncRunner.IsAvailable;
    /// <summary>The song's folder has lipsync of its own: it is copied as is and nothing is generated.</summary>
    public string? OwnLipsync { get; }
    /// <summary>The lipsync follows the main voice, or the first harmony when there is no main voice.</summary>
    public bool HasLeadVocals => _main.Notes.Any(n => n.Voice is VoiceId.Main or VoiceId.Harmony1);
    public bool CanGenerateLipsync => LipsyncAvailable && OwnLipsync is null && HasLeadVocals;
    public bool GenerateLipsync
    {
        get => _generateLipsync && CanGenerateLipsync;
        set { _generateLipsync = value; AppSettings.ExportLipsync = value; OnPropertyChanged(); }
    }
    private bool _generateLipsync = AppSettings.ExportLipsync;

    public List<KeyValuePair<string, string>> LipsyncLanguages { get; } =
        [new("auto", L.T("Automático")), new("es", L.T("Español")), new("en", L.T("Inglés"))];
    /// <summary>Chosen per song: every export starts at "auto", so one song's choice never leaks into another.</summary>
    public string LipsyncLanguage
    {
        get => _lipsyncLanguage;
        set { _lipsyncLanguage = Services.VocalAi.LipsyncRunner.NormalizeLanguage(value); OnPropertyChanged(); }
    }
    private string _lipsyncLanguage = "auto";

    public string LipsyncHint =>
        OwnLipsync is not null ? L.F($"La canción ya trae lipsync propio ({OwnLipsync}): no se genera otro; se copia con «otros archivos».") :
        !HasLeadVocals ? L.T("Sin notas de voz no hay lipsync que generar.") :
        !LipsyncAvailable ? L.T("Necesita la IA instalada (menú IA).") :
        L.T("El cantante de YARG mueve los labios con la letra.");
    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }

    private void SuggestFolder()
    {
        FolderName = SongExporter.SuggestFolderName(_artist, _name);
    }

    private bool _exporting;

    private async void Export()
    {
        if (_exporting) return;
        _exporting = true;
        try
        {
            var ini = _ini;
            ini.Set("name", _name.Trim());
            ini.Set("artist", _artist.Trim());
            ini.Set("album", _album.Trim());
            ini.Set("genre", _genre.Trim());
            ini.Set("year", _year.Trim());
            ini.Set("charter", _charter.Trim());
            if (_loadingPhrase.Trim().Length > 0 || ini.Get("loading_phrase") is not null) ini.Set("loading_phrase", _loadingPhrase.Trim());
            ini.Set("diff_vocals", _diffVocals.ToString());
            if (_diffVocalsHarm >= 0 || ini.Get("diff_vocals_harm") is not null) ini.Set("diff_vocals_harm", _diffVocalsHarm.ToString());
            if (ini.Get("song_length") is null && SongExporter.SongLengthMs(_sourceFolder) is { } len) ini.Set("song_length", len.ToString());
            if (ini.Get("delay") is null) ini.Set("delay", "0");
            // Instrument tracks the chart carries get a rating (the game shows "?" / hides -1 otherwise) and
            // pro drums are flagged when the drums have tom markers.
            foreach (var (type, key) in new[] { (InstrumentType.Drums, "diff_drums"), (InstrumentType.Bass, "diff_bass"),
                                                (InstrumentType.Guitar, "diff_guitar"), (InstrumentType.Keys, "diff_keys") })
            {
                var track = _main.InstrumentTracks.FirstOrDefault(t => t.Instrument == type);
                if (track is null || !track.NotesByDifficulty.Values.Any(c => c.Count > 0)) continue;
                if (ini.GetInt(key, -1) < 0) ini.Set(key, SongExporter.EstimateIntensity(track).ToString());
                if (type == InstrumentType.Drums)
                {
                    if (ini.Get("pro_drums") is null && track.NotesByDifficulty.Values.Any(c => c.Any(n => n.IsTom))) ini.Set("pro_drums", "True");
                    if (ini.GetInt("diff_drums_real", -1) < 0 && ini.Get("diff_drums_real") is not null) ini.Set("diff_drums_real", ini.Get("diff_drums")!);
                }
            }

            var report = SongExporter.Export(_sourceFolder, new ExportOptions
            {
                DestinationFolder = Destination, Ini = ini,
                CopyAudio = _copyAudio, CopyImagesAndVideo = _copyMedia, CopyOtherFiles = _copyOther, IncludeChart = _includeChart,
            }, _main.ExportMidiTo);

            Status = L.F($"Exportado: {report.Copied.Count} archivos ({report.Bytes / 1_048_576.0:0.#} MB) en {report.Folder}");
            AppLog.Write($"export: {report.Folder} — {string.Join(", ", report.Copied)}");
            string lipsyncNote = "";
            if (GenerateLipsync)
            {
                Status = L.T("Exportado. Generando el lipsync para YARG…");
                var lip = await Services.VocalAi.LipsyncRunner.RunAsync(report.Folder, null, LipsyncLanguage);
                lipsyncNote = " " + lip.Describe();
                Status = lip.Describe();
            }
            _main.Notify(L.F($"Canción exportada a {report.Folder} ({report.Copied.Count} archivos).{lipsyncNote}"), ToastKind.Success);
            if (_openAfter)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{report.Folder}\"") { UseShellExecute = true }); }
                catch { /* ignore */ }
            }
            Exported?.Invoke(report.Folder);
        }
        catch (Exception ex)
        {
            Status = L.X("Error: {0}", ex.Message);
            AppLog.Error("export", ex);
        }
        finally
        {
            _exporting = false;
        }
    }

    private void Raise()
    {
        (ExportCommand as RelayCommand)?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(DestinationExists));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
