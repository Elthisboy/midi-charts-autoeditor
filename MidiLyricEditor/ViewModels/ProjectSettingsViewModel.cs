using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// "Ajustes del proyecto (song.ini)": the credits, timing and difficulty keys of the loaded song's
/// song.ini, edited in place. Keys the dialog does not know are kept exactly as they were.
/// </summary>
public sealed class ProjectSettingsViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private readonly string? _folder;
    private readonly SongIni _ini;
    private string _name = "", _artist = "", _album = "", _genre = "", _year = "", _charter = "", _loadingPhrase = "", _icon = "";
    private string _delay = "0", _previewStart = "", _songLength = "", _status = "";
    private int _diffBand = -1, _diffVocals = -1, _diffVocalsHarm = -1, _diffGuitar = -1, _diffBass = -1, _diffDrums = -1, _diffKeys = -1;
    private bool _proDrums;

    public ProjectSettingsViewModel(MainViewModel main)
    {
        _main = main;
        _folder = main.LoadedFilePath is { } p ? Path.GetDirectoryName(p) : null;
        _ini = SongIni.TryLoad(_folder) ?? new SongIni();
        IsNew = _folder is not null && !File.Exists(Path.Combine(_folder, "song.ini"));

        _name = _ini.Get("name") ?? "";
        _artist = _ini.Get("artist") ?? "";
        _album = _ini.Get("album") ?? "";
        _genre = _ini.Get("genre") ?? "";
        _year = _ini.Get("year") ?? "";
        _charter = _ini.Get("charter") ?? _ini.Get("frets") ?? "";
        _loadingPhrase = _ini.Get("loading_phrase") ?? "";
        _icon = _ini.Get("icon") ?? "";
        _delay = _ini.Get("delay") ?? "0";
        _previewStart = _ini.Get("preview_start_time") ?? "";
        _songLength = _ini.Get("song_length") ?? "";
        _diffBand = _ini.GetInt("diff_band", -1);
        _diffVocals = _ini.GetInt("diff_vocals", -1);
        _diffVocalsHarm = _ini.GetInt("diff_vocals_harm", -1);
        _diffGuitar = _ini.GetInt("diff_guitar", -1);
        _diffBass = _ini.GetInt("diff_bass", -1);
        _diffDrums = _ini.GetInt("diff_drums", -1);
        _diffKeys = _ini.GetInt("diff_keys", -1);
        _proDrums = (_ini.Get("pro_drums") ?? "").Trim().Equals("True", StringComparison.OrdinalIgnoreCase) || _ini.Get("pro_drums")?.Trim() == "1";
        if (_name.Length == 0 && _folder is not null)
        {
            var (artist, title) = SongProject.GuessCredits(Path.GetFileName(_folder.TrimEnd('\\', '/')));
            _name = title;
            if (_artist.Length == 0) _artist = artist;
        }

        SaveCommand = new RelayCommand(Save, () => _folder is not null);
        EstimateCommand = new RelayCommand(EstimateDifficulties);
        LengthCommand = new RelayCommand(ComputeLength, () => _folder is not null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? Saved;
    public ICommand SaveCommand { get; }
    public ICommand EstimateCommand { get; }
    public ICommand LengthCommand { get; }

    public bool IsNew { get; }
    public string FolderInfo => _folder is null ? L.T("No hay ninguna canción abierta.") : (IsNew ? L.T("Se creará ") : L.T("Archivo: ")) + Path.Combine(_folder, "song.ini");
    public List<KeyValuePair<int, string>> DiffLevels { get; } =
    [
        new(-1, L.T("Sin pista / ?")), new(0, "0"), new(1, "1"), new(2, "2"), new(3, "3"), new(4, "4"), new(5, "5"), new(6, L.T("6 · Máxima")),
    ];

    public string Name { get => _name; set { _name = value; OnPropertyChanged(); } }
    public string Artist { get => _artist; set { _artist = value; OnPropertyChanged(); } }
    public string Album { get => _album; set { _album = value; OnPropertyChanged(); } }
    public string Genre { get => _genre; set { _genre = value; OnPropertyChanged(); } }
    public string Year { get => _year; set { _year = value; OnPropertyChanged(); } }
    public string Charter { get => _charter; set { _charter = value; OnPropertyChanged(); } }
    public string LoadingPhrase { get => _loadingPhrase; set { _loadingPhrase = value; OnPropertyChanged(); } }
    public string Icon { get => _icon; set { _icon = value; OnPropertyChanged(); } }
    public string Delay { get => _delay; set { _delay = value; OnPropertyChanged(); } }
    public string PreviewStart { get => _previewStart; set { _previewStart = value; OnPropertyChanged(); } }
    public string SongLength { get => _songLength; set { _songLength = value; OnPropertyChanged(); OnPropertyChanged(nameof(SongLengthInfo)); } }
    public string SongLengthInfo => long.TryParse(_songLength.Trim(), out var ms) && ms > 0 ? $"= {TimeSpan.FromMilliseconds(ms):m\\:ss}" : "";
    public int DiffBand { get => _diffBand; set { _diffBand = value; OnPropertyChanged(); } }
    public int DiffVocals { get => _diffVocals; set { _diffVocals = value; OnPropertyChanged(); } }
    public int DiffVocalsHarm { get => _diffVocalsHarm; set { _diffVocalsHarm = value; OnPropertyChanged(); } }
    public int DiffGuitar { get => _diffGuitar; set { _diffGuitar = value; OnPropertyChanged(); } }
    public int DiffBass { get => _diffBass; set { _diffBass = value; OnPropertyChanged(); } }
    public int DiffDrums { get => _diffDrums; set { _diffDrums = value; OnPropertyChanged(); } }
    public int DiffKeys { get => _diffKeys; set { _diffKeys = value; OnPropertyChanged(); } }
    public bool ProDrums { get => _proDrums; set { _proDrums = value; OnPropertyChanged(); } }
    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }

    /// <summary>Keys the dialog does not edit, shown so nothing is hidden (they are kept as they are).</summary>
    public string OtherKeys
    {
        get
        {
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "name", "artist", "album", "genre", "year", "charter", "frets", "loading_phrase", "icon", "delay", "preview_start_time", "song_length",
                "diff_band", "diff_vocals", "diff_vocals_harm", "diff_guitar", "diff_bass", "diff_drums", "diff_keys", "pro_drums",
            };
            var rest = _ini.Entries.Where(e => !known.Contains(e.Key)).Select(e => $"{e.Key} = {e.Value}").ToList();
            return rest.Count == 0 ? "" : L.X("Otras claves (se conservan): {0}", string.Join(" · ", rest));
        }
    }

    /// <summary>What the chart carries: a rating for each part with notes, "Sin pista" for the rest.</summary>
    private void EstimateDifficulties()
    {
        bool hasVocals = _main.Notes.Any(n => n.Voice == VoiceId.Main);
        bool hasHarm = _main.Notes.Any(n => n.Voice != VoiceId.Main);
        DiffVocals = hasVocals ? (_diffVocals > 0 ? _diffVocals : 3) : -1;
        DiffVocalsHarm = hasHarm ? (_diffVocalsHarm > 0 ? _diffVocalsHarm : DiffVocals) : -1;
        foreach (var (type, set) in new (InstrumentType, Action<int>)[]
                 {
                     (InstrumentType.Guitar, v => DiffGuitar = v), (InstrumentType.Bass, v => DiffBass = v),
                     (InstrumentType.Drums, v => DiffDrums = v), (InstrumentType.Keys, v => DiffKeys = v),
                 })
        {
            var track = _main.InstrumentTracks.FirstOrDefault(t => t.Instrument == type);
            bool has = track is not null && track.NotesByDifficulty.Values.Any(c => c.Count > 0);
            set(has ? SongExporter.EstimateIntensity(track!) : -1);
            if (type == InstrumentType.Drums && has) ProDrums = track!.NotesByDifficulty.Values.Any(c => c.Any(n => n.IsTom));
        }
        var rated = new[] { DiffVocals, DiffGuitar, DiffBass, DiffDrums, DiffKeys }.Where(d => d >= 0).ToList();
        DiffBand = rated.Count > 0 ? (int)Math.Round(rated.Average()) : -1;
        Status = L.T("Dificultades estimadas por la densidad de notas de cada pista (Expert).");
    }

    private void ComputeLength()
    {
        var len = SongExporter.SongLengthMs(_folder);
        if (len is null) { Status = L.T("No se pudo leer la duración del audio (¿.opus sin convertir?)."); return; }
        SongLength = len.Value.ToString();
        Status = L.F($"Duración del audio: {TimeSpan.FromMilliseconds(len.Value):m\\:ss}.");
    }

    private void Save()
    {
        if (_folder is null) return;
        try
        {
            _ini.Set("name", _name.Trim());
            _ini.Set("artist", _artist.Trim());
            _ini.Set("album", _album.Trim());
            _ini.Set("genre", _genre.Trim());
            _ini.Set("year", _year.Trim());
            _ini.Set("charter", _charter.Trim());
            SetOrDrop("loading_phrase", _loadingPhrase.Trim());
            SetOrDrop("icon", _icon.Trim());
            _ini.Set("delay", int.TryParse(_delay.Trim(), out var d) ? d.ToString() : "0");
            if (long.TryParse(_previewStart.Trim(), out var ps)) _ini.Set("preview_start_time", ps.ToString());
            else if (_previewStart.Trim().Length == 0) _ini.Remove("preview_start_time");
            if (!long.TryParse(_songLength.Trim(), out var len) || len <= 0) len = SongExporter.SongLengthMs(_folder) ?? 0;
            _ini.Set("song_length", len.ToString());
            _ini.Set("diff_band", _diffBand.ToString());
            _ini.Set("diff_vocals", _diffVocals.ToString());
            if (_diffVocalsHarm >= 0 || _ini.Get("diff_vocals_harm") is not null) _ini.Set("diff_vocals_harm", _diffVocalsHarm.ToString());
            _ini.Set("diff_guitar", _diffGuitar.ToString());
            _ini.Set("diff_bass", _diffBass.ToString());
            _ini.Set("diff_drums", _diffDrums.ToString());
            _ini.Set("diff_keys", _diffKeys.ToString());
            if (_proDrums || _ini.Get("pro_drums") is not null) _ini.Set("pro_drums", _proDrums ? "True" : "False");
            var path = Path.Combine(_folder, "song.ini");
            _ini.Save(path);
            _main.Notify(L.F($"song.ini guardado en {_folder}."), ToastKind.Success);
            AppLog.Write("song.ini saved: " + path);
            Saved?.Invoke();
        }
        catch (Exception ex)
        {
            Status = L.X("No se pudo guardar: {0}", ex.Message);
            AppLog.Error("song.ini save", ex);
        }
    }

    private void SetOrDrop(string key, string value)
    {
        if (value.Length > 0) _ini.Set(key, value);
        else _ini.Remove(key);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
