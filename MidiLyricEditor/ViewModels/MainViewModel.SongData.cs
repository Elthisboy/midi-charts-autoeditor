using System.IO;
using System.Windows.Input;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// The editor's own files about a song (AI work, versions, replaced audio) live outside the song
/// folder, see <see cref="SongData"/>; songs edited by older versions get theirs moved out on open.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Archivo → «Abrir los datos del editor de esta canción».</summary>
    public ICommand ShowSongDataCommand => _showSongDataCommand ??= new RelayCommand(ShowSongData, () => SongFolder is not null);
    private RelayCommand? _showSongDataCommand;

    /// <summary>Archivo → «Limpiar subcarpetas del editor en una biblioteca…».</summary>
    public event Action? CleanLibraryRequested;

    public ICommand CleanLibraryCommand => _cleanLibraryCommand ??= new RelayCommand(() => CleanLibraryRequested?.Invoke());
    private RelayCommand? _cleanLibraryCommand;

    private void ShowSongData()
    {
        if (SongFolder is not { } folder) return;
        try
        {
            var dir = SongData.DirFor(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("show song data", ex);
            Notify(L.X("No se pudo abrir la carpeta de datos: {0}", ex.Message), ToastKind.Error);
        }
    }

    /// <summary>Moves the subfolders an older version left inside the song folder (see <see cref="SongData.Migrate"/>).</summary>
    private void MoveOldSongData(string songFile)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(songFile)) is not { } folder || !SongData.NeedsMigration(folder)) return;
        int moved = SongData.Migrate(folder);
        if (moved > 0)
            Notify(L.F($"Los datos del editor de esta canción ({moved} archivos) ya no están dentro de su carpeta: YARG dejará de avisar por subcarpetas."), ToastKind.Info);
    }
}
