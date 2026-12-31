using System.IO;
using System.Windows;
using System.Windows.Input;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// Work on the song's own files: swapping the audio for a better copy and cutting the intro or the
/// ending. Both rewrite audio and notes.mid on disk, so the song is saved and its audio files are
/// closed first, and the whole folder is loaded again afterwards.
/// </summary>
public partial class MainViewModel
{
    // ── opening a song: the chart and then its audio ──────────────────

    /// <summary>
    /// The user opens a song by its file (.mid, .chart, or an audio of its folder): the chart and then the
    /// audio that is its own (<see cref="SongAudio"/>). False, and nothing changes, when the user keeps the open song.
    /// </summary>
    public bool OpenSong(string path)
    {
        if (SongProject.IsAudioFile(path)) return LoadMidiFile(path);      // it opens the folder, audio included
        if (!LoadMidiFile(path)) return false;
        LoadSongAudio(wholeFolder: false);
        return true;
    }

    /// <summary>Whatever was dropped on the window or given to the program: a song folder, a chart or an audio.</summary>
    public void OpenPath(string path, bool attachAudio = false)
    {
        if (Directory.Exists(path)) { LoadFolder(path); return; }
        if (!File.Exists(path)) return;
        if (SongProject.IsAudioFile(path))
        {
            // dropped on an open song: attached to it; otherwise a song starts from this audio
            if (attachAudio && _service.IsLoaded) LoadAudioFromPath(path);
            else OpenSong(path);
        }
        else if (Path.GetExtension(path).ToLowerInvariant() is ".mid" or ".midi" or ".chart") OpenSong(path);
    }

    /// <summary>The audio of the song that was just opened; the previous one's always goes.</summary>
    private void LoadSongAudio(bool wholeFolder)
    {
        var loadStatus = StatusText;
        UnloadSongAudio();
        if (LoadedFilePath is not { } chart || SongFolder is not { } folder) return;

        // .opus stems (YARG-only): offer to convert them to .ogg, then load the audio again
        var opus = SongAudio.Find(chart, wholeFolder).PendingOpus;
        if (opus.Count > 0 && ConvertOpusRequested is not null)
            _ = ConvertOpusAndReloadAsync(folder, opus, wholeFolder);

        StatusText = loadStatus;
        LoadOwnAudio(wholeFolder);
    }

    private void LoadOwnAudio(bool wholeFolder)
    {
        if (LoadedFilePath is not { } chart) return;
        var found = SongAudio.Find(chart, wholeFolder);
        if (found.Files.Count > 1) { LoadAudioStems([.. found.Files]); return; }
        if (found.Files.Count == 1) { LoadAudioFile(found.Files[0]); return; }

        AudioMixer.Configure([]);          // only now: with audio, the channels that keep their name keep their faders
        SetAudioState(found.PendingOpus.Count > 0 ? SongAudioState.NeedsConversion
                    : found.HasOther ? SongAudioState.NotSure : SongAudioState.NoneInFolder);
        RebuildLyricMarkers();
        RefreshSongInfo();
        RebuildWaveSections();
        Notify($"{StatusText} {NoAudioText}.", ToastKind.Info);
    }

    private async Task ConvertOpusAndReloadAsync(string folder, IReadOnlyList<string> opus, bool wholeFolder)
    {
        var song = LoadedFilePath;
        try
        {
            if (await ConvertOpusRequested!(folder, opus))
            {
                // another song may have been opened while this one was being converted
                if (song == LoadedFilePath) LoadOwnAudio(wholeFolder);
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
            Notify(L.X("No se pudo convertir el audio .opus: {0}", ex.Message), ToastKind.Error);
        }
    }

    /// <summary>Stops and forgets the audio, its waveform and the position.</summary>
    private void UnloadSongAudio()
    {
        _stopAtMs = -1;
        _audio.Unload();
        _playbackTimer.Stop();
        IsPlaying = false;
        PlayPauseLabel = L.T("Reproducir");
        _loadedAudioPath = null;
        _loadedStemPaths = null;
        DropWaveform();
        LyricMarkers = null;
        CurrentTimeMs = 0;
        PlaybackProgress = 0;
        SetAudioState(SongAudioState.Unknown);
        RefreshAudioCommands();
        UpdateAudioTimeDisplay();
    }

    // ── the waveform is drawn in the background ───────────────────────

    /// <summary>Grows with every audio change: a waveform that arrives late belongs to another audio.</summary>
    private int _waveformRun;
    private bool _waveformBusy;

    private void EndWaveformBusy()
    {
        if (_waveformBusy) SetBusy(false);
        _waveformBusy = false;
    }

    private void DropWaveform()
    {
        _waveformRun++;
        EndWaveformBusy();
        WaveformData = null;
    }

    // ── why there is no sound ─────────────────────────────────────────

    private string? _audioError;
    public SongAudioState AudioState { get; private set; }

    /// <summary>The song cannot be heard: the main window says why and offers to load an audio.</summary>
    public bool HasNoAudio => _service.IsLoaded && (LoadedAudioPaths.Length == 0 || AudioState == SongAudioState.Failed);

    public string NoAudioText => AudioState switch
    {
        SongAudioState.Failed => L.T("No se pudo cargar el audio de la canción"),
        SongAudioState.NoneInFolder => L.T("No hay audio en la carpeta de la canción"),
        SongAudioState.NeedsConversion => L.T("El audio está en .opus: hay que convertirlo a .ogg"),
        SongAudioState.NotSure => L.T("Hay audio en la carpeta, pero no está claro que sea de esta canción"),
        _ => L.T("La canción no tiene audio"),
    };

    /// <summary>The error of the audio that could not be loaded.</summary>
    public string? NoAudioDetail => _audioError;

    private void SetAudioState(SongAudioState state, string? error = null)
    {
        AudioState = state;
        _audioError = error;
        OnPropertyChanged(nameof(HasNoAudio));
        OnPropertyChanged(nameof(NoAudioText));
        OnPropertyChanged(nameof(NoAudioDetail));
    }

    /// <summary>The files are still known (the AI can read them without a sound device), but nothing plays.</summary>
    private void AudioFailed(Exception ex)
    {
        AppLog.Error("load audio", ex);
        DropWaveform();
        SetAudioState(SongAudioState.Failed, ex.Message);
        RefreshAudioCommands();
        UpdateAudioTimeDisplay();
        RefreshSongInfo();
    }

    /// <summary>The folder of the song that is open (null for a lone .mid outside a song folder).</summary>
    public string? SongFolder => LoadedFilePath is { } path ? Path.GetDirectoryName(path) : null;

    private bool CanWorkOnFiles =>
        _service.IsLoaded && SongFolder is { } folder && SongProject.IsWritable(folder) &&
        LoadedAudioPaths.Length > 0;

    public event Action? ReplaceAudioRequested;

    public ICommand ReplaceAudioCommand => _replaceAudioCommand ??= new RelayCommand(
        () => ReplaceAudioRequested?.Invoke(), () => CanWorkOnFiles);
    private RelayCommand? _replaceAudioCommand;

    public event Action? TrimSongRequested;

    /// <summary>Audio → «Re-sincronizar el chart con el audio…».</summary>
    public event Action? ResyncRequested;

    public ICommand ResyncCommand => _resyncCommand ??= new RelayCommand(
        () => ResyncRequested?.Invoke(), () => CanWorkOnFiles);
    private RelayCommand? _resyncCommand;

    public ICommand TrimSongCommand => _trimSongCommand ??= new RelayCommand(
        () => TrimSongRequested?.Invoke(), () => CanWorkOnFiles);
    private RelayCommand? _trimSongCommand;

    /// <summary>
    /// Saves what is pending so the notes.mid on disk is the chart on screen. Returns false when the
    /// user has been told why it could not be done.
    /// </summary>
    public bool SaveBeforeFileWork()
    {
        if (!IsDirty) return true;
        try
        {
            SaveTo(null);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(L.X("Hay cambios sin guardar y no se han podido guardar: {0}", ex.Message),
                            L.T("Guardar antes de editar el audio"), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>
    /// Closes the audio files of the song (Windows does not let an open file be moved) and forgets
    /// the waveform that was measured from them.
    /// </summary>
    public void ReleaseAudioFiles()
    {
        PlaybackManager.Instance.StopAll();
        IsPlaying = false;
        _audio.Unload();
        WaveformService.Forget(LoadedAudioPaths);
        WaveformData = null;
        RefreshAudioCommands();
    }

    /// <summary>Loads the song folder again after its files were rewritten.</summary>
    public void ReloadSongFromDisk()
    {
        if (SongFolder is not { } folder) return;
        _dirtyConfirmed = true;          // the files on disk were rewritten on purpose: what is in memory goes
        try { LoadFolder(folder); }
        finally { _dirtyConfirmed = false; }
    }

    /// <summary>
    /// Notes that a cut would throw away: the ones before <paramref name="startMs"/> and the ones
    /// after <paramref name="endMs"/>, counting every voice and every difficulty of every instrument.
    /// </summary>
    public (int Before, int After) NotesOutside(double startMs, double? endMs)
    {
        int before = Notes.Count(n => n.EndMs <= startMs);
        int after = endMs is { } end ? Notes.Count(n => n.StartMs >= end) : 0;
        foreach (var track in InstrumentTracks)
            foreach (var (_, notes) in track.NotesByDifficulty)
            {
                before += notes.Count(n => n.EndMs <= startMs);
                if (endMs is { } end2) after += notes.Count(n => n.StartMs >= end2);
            }
        return (before, after);
    }

    /// <summary>First sung or played note of the song, in ms (0 when there is nothing yet).</summary>
    public double FirstNoteMs
    {
        get
        {
            double first = Notes.Count > 0 ? Notes.Min(n => n.StartMs) : double.MaxValue;
            foreach (var track in InstrumentTracks)
                foreach (var (_, notes) in track.NotesByDifficulty)
                    if (notes.Count > 0) first = Math.Min(first, notes.Min(n => n.StartMs));
            return first == double.MaxValue ? 0 : first;
        }
    }

    /// <summary>End of the last note of the song, in ms (0 when there is nothing yet).</summary>
    public double LastNoteMs
    {
        get
        {
            double last = 0;
            if (Notes.Count > 0) last = Notes.Max(n => n.EndMs);
            foreach (var track in InstrumentTracks)
                foreach (var (_, notes) in track.NotesByDifficulty)
                    if (notes.Count > 0) last = Math.Max(last, notes.Max(n => n.EndMs));
            return last;
        }
    }
}
