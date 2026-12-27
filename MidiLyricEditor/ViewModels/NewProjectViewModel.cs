using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// "Empezar una canción desde cero": the folder (or audio file) the user opened has no chart, so
/// offer to create notes.mid + song.ini next to the audio. The result is loaded by the main window.
/// </summary>
public sealed class NewProjectViewModel : INotifyPropertyChanged
{
    private readonly string _sourceFolder;
    private readonly string _root;
    private string _title, _artist, _charter = "", _bpmText = "120", _status = "", _tempoInfo = "";
    private string? _audio;
    private bool _subfolder, _estimating;
    private double _firstBeatMs;
    private readonly UltraStarSong? _karaoke;
    private bool _useKaraoke;

    public NewProjectViewModel(string folder, IReadOnlyList<string> audioFiles)
    {
        _sourceFolder = folder;
        AudioFiles = audioFiles.ToList();
        _audio = AudioFiles.FirstOrDefault();
        // a lone "Artist - Title.mp3" in some Downloads folder → its own folder; a song folder with song.ogg → here
        bool looksLikeSongFolder = _audio is not null && SongProject.HasGameAudioName(_audio) && SongProject.IsAudioOnlyFolder(folder);
        _subfolder = !looksLikeSongFolder;
        var (artist, title) = SongProject.GuessCredits(_audio is not null && !SongProject.HasGameAudioName(_audio)
            ? Path.GetFileNameWithoutExtension(_audio)
            : Path.GetFileName(folder.TrimEnd('\\', '/')));
        _title = title;
        _artist = artist;
        _charter = AppSettings.Charter;

        // A song opened inside the UltraStar installation cannot be written to: put it in Música.
        bool writable = SongProject.IsWritable(folder);
        _root = writable ? folder : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Services.Edition.FolderName);
        if (!writable) _subfolder = true;

        // A karaoke .txt next to the audio: its voice can be the start of the chart.
        if (UltraStarSong.FindIn(folder) is { } txt)
        {
            try
            {
                var song = UltraStarSong.Load(txt);
                if (song.Notes.Count > 0)
                {
                    _karaoke = song;
                    _useKaraoke = true;
                    if (song.Title.Length > 0) _title = song.Title;
                    if (song.Artist.Length > 0) _artist = song.Artist;
                    _bpmText = song.SuggestedSongBpm().ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                    _firstBeatMs = song.SuggestedFirstBeatMs();
                    if (song.AudioFile() is { } karaokeAudio)
                        _audio = AudioFiles.FirstOrDefault(f => string.Equals(f, karaokeAudio, StringComparison.OrdinalIgnoreCase)) ?? _audio;
                }
            }
            catch (Exception ex) { AppLog.Error("ultrastar new project", ex); }
        }

        CreateCommand = new RelayCommand(Create, () => _title.Trim().Length > 0 && Bpm is not null && !_estimating);
        EstimateTempoCommand = new RelayCommand(() => _ = EstimateTempoAsync(), () => CanEstimate);
    }

    public ICommand EstimateTempoCommand { get; }
    /// <summary>The AI engine (librosa) is installed and the audio is something it can read (.opus is converted on load, later).</summary>
    public bool CanEstimate => !_estimating && _audio is not null && VocalAiEnvironment.IsInstalled
        && !Path.GetExtension(_audio).Equals(".opus", StringComparison.OrdinalIgnoreCase);
    public string TempoInfo { get => _tempoInfo; private set { _tempoInfo = value; OnPropertyChanged(); } }
    public double FirstBeatMs => _firstBeatMs;

    /// <summary>The beats and downbeats of the last estimate, while the BPM box and the audio are still the ones it was made for.</summary>
    private (List<double> Beats, List<double> Downbeats, string BpmText, string? Audio)? _beatGrid;
    private bool UseBeatGrid => _beatGrid is { } g && g.BpmText == _bpmText && g.Audio == _audio;

    private async Task EstimateTempoAsync()
    {
        if (_audio is null) return;
        _estimating = true; Raise();
        TempoInfo = "Escuchando el pulso…";
        try
        {
            var t = await VocalAiRunner.EstimateTempoAsync(_audio, CancellationToken.None);
            BpmText = t.Bpm.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            _firstBeatMs = t.FirstBeatMs;
            var alts = string.Join(" · ", t.Alternatives.Select(a => a.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)));
            if (t.BeatTimes.Count >= 8)
            {
                _beatGrid = (t.BeatTimes.Select(s => s * 1000).ToList(), t.DownbeatTimes.Select(s => s * 1000).ToList(), _bpmText, _audio);
                TempoInfo = $"Pulso detectado: {t.BeatTimes.Count} tiempos y {t.DownbeatTimes.Count} compases (≈ {t.Bpm:0.#} BPM). " +
                            "La rejilla seguirá cada tiempo de la canción, también si acelera o frena, y los compases empezarán donde suena el «uno». " +
                            "Si escribes otro BPM se usa ese, fijo para toda la canción.";
            }
            else
            {
                _beatGrid = null;
                TempoInfo = $"Estimado: {t.Bpm:0.#} BPM, primer tiempo a {t.FirstBeatMs / 1000:0.00} s. Si el pulso va a otra velocidad prueba: {alts}. Compruébalo con la rejilla del editor de instrumentos.";
            }
        }
        catch (Exception ex)
        {
            TempoInfo = "No se pudo estimar: " + ex.Message;
            AppLog.Error("tempo estimate", ex);
        }
        finally { _estimating = false; Raise(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<SongProject.Result>? Created;
    public ICommand CreateCommand { get; }

    public List<string> AudioFiles { get; }
    public string? Audio { get => _audio; set { _audio = value; _firstBeatMs = 0; OnPropertyChanged(); OnPropertyChanged(nameof(TargetFolder)); OnPropertyChanged(nameof(AudioInfo)); Raise(); } }
    public string Title { get => _title; set { _title = value; OnPropertyChanged(); OnPropertyChanged(nameof(TargetFolder)); Raise(); } }
    public string Artist { get => _artist; set { _artist = value; OnPropertyChanged(); OnPropertyChanged(nameof(TargetFolder)); } }
    public string Charter { get => _charter; set { _charter = value; OnPropertyChanged(); } }
    public string BpmText { get => _bpmText; set { _bpmText = value; OnPropertyChanged(); Raise(); } }
    public double? Bpm => double.TryParse(_bpmText.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b) && b is >= 20 and <= 400 ? b : null;
    public bool Subfolder { get => _subfolder; set { _subfolder = value; OnPropertyChanged(); OnPropertyChanged(nameof(TargetFolder)); } }

    /// <summary>False when the opened folder is read-only (Program Files): the song goes to Música.</summary>
    public bool CanChooseFolder => string.Equals(_root, _sourceFolder, StringComparison.OrdinalIgnoreCase);
    public string ReadOnlyInfo => CanChooseFolder ? "" :
        "La carpeta abierta es de solo lectura (está dentro de Archivos de programa): la canción nueva se creará en tu carpeta de Música.";

    // ── the karaoke file found next to the audio ──────────────────────

    public bool HasKaraoke => _karaoke is not null;
    public bool UseKaraoke { get => _useKaraoke; set { _useKaraoke = value; OnPropertyChanged(); } }
    public string KaraokeLabel => _karaoke is null ? "" :
        $"Traer la voz del karaoke: {_karaoke.Notes.Count} notas y {_karaoke.Lines.Count} frases de «{Path.GetFileName(_karaoke.Path)}»" +
        (_karaoke.IsDuet ? $" · dueto de {string.Join(" y ", _karaoke.Players.Select(_karaoke.PlayerName))}" : "");
    public string KaraokeInfo => _karaoke is null ? "" :
        "El .txt de UltraStar trae la letra sílaba a sílaba con su tono: se importa en V0 con sus frases y su Star Power. " +
        (_karaoke.IsDuet ? "Al ser un dueto ([MULTI]), V0 lleva la letra completa y cada cantante va además a una armonía (V1 y V2). " : "") +
        "Va sincronizado con el audio de esa misma carpeta; si luego cambias el audio, ajusta con «Voces → Desplazar voz…».";
    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }

    public string SourceInfo => $"Carpeta abierta: {_sourceFolder}";
    public string AudioInfo => _audio is null ? "Sin audio." :
        SongProject.HasGameAudioName(_audio) ? $"Audio: {Path.GetFileName(_audio)} (nombre que el juego reconoce)."
        : $"Audio: {Path.GetFileName(_audio)} — se copiará como song{Path.GetExtension(_audio).ToLowerInvariant()} (el juego solo reproduce song.* y las pistas por nombre).";
    public string TargetFolder => _subfolder
        ? Path.Combine(_root, SafeName(SongExporter.SuggestFolderName(_artist.Trim(), _title.Trim())))
        : _sourceFolder;

    private static string SafeName(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Trim().Length > 0 ? s.Trim() : "Cancion nueva";
    }

    private void Create()
    {
        try
        {
            var r = SongProject.Create(new SongProject.Options
            {
                Folder = TargetFolder, Title = _title, Artist = _artist, Charter = _charter, Bpm = Bpm ?? 120, AudioPath = _audio,
                FirstBeatMs = _firstBeatMs,
                BeatsMs = UseBeatGrid ? _beatGrid!.Value.Beats : null,
                DownbeatsMs = UseBeatGrid ? _beatGrid!.Value.Downbeats : null,
                Genre = _karaoke?.Genre ?? "", Year = _karaoke?.Year ?? "",
                UltraStarPath = _useKaraoke ? _karaoke?.Path : null,
            });
            AppLog.Write($"new project: {r.Folder} (audio {r.CopiedAudio ?? "en su sitio"}, {r.SongLengthMs} ms)");
            Created?.Invoke(r);
        }
        catch (Exception ex)
        {
            Status = "No se pudo crear: " + ex.Message;
            AppLog.Error("new project", ex);
        }
    }

    private void Raise()
    {
        (CreateCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (EstimateTempoCommand as RelayCommand)?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanEstimate));
    }
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
