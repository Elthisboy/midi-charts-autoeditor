using System.Diagnostics;
using System.IO;
using System.Windows;
using MidiLyricEditor.Services;

namespace MidiLyricEditor;

/// <summary>Window: the dated copies of the song, and the way back to one of them.</summary>
public partial class VersionsWindow : Window
{
    private readonly string _songPath;

    /// <summary>Set when the user restored a version: the host reloads the song.</summary>
    public bool Restored { get; private set; }

    public VersionsWindow(string songPath)
    {
        InitializeComponent();
        _songPath = songPath;
        Title = L.X("Versiones guardadas — {0}", Path.GetFileName(songPath));
        Reload();
    }

    private void Reload()
    {
        List.ItemsSource = SongVersions.List(_songPath);
        if (List.Items.Count > 0) List.SelectedIndex = 0;
    }

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not SongVersions.Version v) return;
        var answer = MessageBox.Show(this,
            L.X("Se va a dejar la canción como estaba el {0:dd/MM/yyyy} a las {1:HH:mm:ss}.\n\nLa versión de ahora se guarda antes, así que esto también se puede deshacer. ¿Seguir?", v.When, v.When),
            L.T("Restaurar una versión"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            SongVersions.Restore(_songPath, v.Path);
            Restored = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, L.X("No se pudo restaurar: {0}", ex.Message), L.T("Versiones"), MessageBoxButton.OK, MessageBoxImage.Warning);
            AppLog.Error("restore version", ex);
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var dir = SongVersions.FolderFor(_songPath);
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
