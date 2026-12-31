using System.IO;
using System.Windows.Input;
using Microsoft.Win32;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// Archivo → «Nuevo proyecto» (a song from an audio file, even with another one open) and
/// «Cerrar canción» (back to the start screen). Unsaved changes are always asked about first.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Set when the unsaved changes were already asked about (or must go): the next load does not ask again.</summary>
    private bool _dirtyConfirmed;

    /// <summary>The editors and players of the open song must let go of it (MainWindow closes the other windows).</summary>
    public event Func<bool>? SongClosing;

    public ICommand NewProjectCommand => _newProjectCommand ??= new RelayCommand(NewProject);
    private RelayCommand? _newProjectCommand;

    public ICommand CloseSongCommand => _closeSongCommand ??= new RelayCommand(CloseSong, () => _service.IsLoaded);
    private RelayCommand? _closeSongCommand;

    /// <summary>Opens a song file after the unsaved changes were dealt with elsewhere (a restored version).</summary>
    public bool LoadMidiFileDiscarding(string path)
    {
        _dirtyConfirmed = true;
        try { return LoadMidiFile(path); }
        finally { _dirtyConfirmed = false; }
    }

    private void NewProject()
    {
        var dialog = new OpenFileDialog
        {
            Filter = L.T("Audio (*.ogg;*.mp3;*.opus;*.wav;*.flac)|*.ogg;*.mp3;*.opus;*.wav;*.flac|Todos los archivos (*.*)|*.*"),
            Title = L.T("Nuevo proyecto: elige el audio de la canción"),
        };
        if (dialog.ShowDialog() != true) return;
        var audio = dialog.FileName;
        var folder = Path.GetDirectoryName(audio);
        if (folder is null) return;
        if (_service.IsLoaded)
        {
            // the editors write their edits back first, so «save» saves them too
            PausePlayback();
            if (SongClosing?.Invoke() == false) return;
            if (!ConfirmDiscardChanges()) return;
        }
        _dirtyConfirmed = true;
        try
        {
            // a new project even where a chart already exists: the dialog then proposes a folder of its own
            OfferNewProject(folder, [audio, .. SongProject.AudioFiles(folder).Where(f => !f.Equals(audio, StringComparison.OrdinalIgnoreCase))]);
        }
        finally { _dirtyConfirmed = false; }
    }

    /// <summary>Closes the open song (asking about unsaved changes) and goes back to the start screen.</summary>
    public void CloseSong()
    {
        if (!_service.IsLoaded) return;
        // the editors write their edits back first, so «save» saves them too
        PausePlayback();
        if (SongClosing?.Invoke() == false) return;
        if (!ConfirmDiscardChanges()) return;

        _audio.Unload();
        _loadedAudioPath = null;
        _loadedStemPaths = null;
        AudioMixer.Configure([]);
        _service.Unload();
        Notes = [];
        Phrases = [];
        Overdrive = [];
        _overdriveDirty = false;
        foreach (var track in InstrumentTracks)
            foreach (var list in track.NotesByDifficulty.Values) list.Clear();
        Sections.Clear();
        _deletedVoices.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        RebuildEvents();
        WaveformData = null;
        LyricMarkers = null;
        CurrentTimeMs = 0;
        PlaybackProgress = 0;
        IsDirty = false;
        RefreshSongInfo();
        RebuildWaveSections();
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(HasNoContent));
        OnPropertyChanged(nameof(HasNoVocals));
        RefreshAudioCommands();
        RefreshCommands();
        RefreshUndoRedoCommands();
        UpdateAudioTimeDisplay();
        LoadRecentSongs();
        StatusText = L.T("Listo. Abre una carpeta de canción o un archivo .mid.");
    }
}
