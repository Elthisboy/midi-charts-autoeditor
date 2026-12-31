using MidiLyricEditor.Services;
using System.Windows;
using Microsoft.Win32;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: export the song (notes.mid + song.ini + audio / art) into a new folder.</summary>
public partial class ExportSongWindow : Window
{
    public ExportSongWindow(ExportSongViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.BrowseRequested += Browse;
        vm.Exported += _ => Close();
        vm.CloseRequested += Close;
    }

    private void Browse()
    {
        if (DataContext is not ExportSongViewModel vm) return;
        var dlg = new OpenFolderDialog
        {
            Title = L.T("Carpeta donde se creará la carpeta de la canción"),
            InitialDirectory = System.IO.Directory.Exists(vm.BaseFolder) ? vm.BaseFolder : null,
        };
        if (dlg.ShowDialog(this) == true) vm.BaseFolder = dlg.FolderName;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
