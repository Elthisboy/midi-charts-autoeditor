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
