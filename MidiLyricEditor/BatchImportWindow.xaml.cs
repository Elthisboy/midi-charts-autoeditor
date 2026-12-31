using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: convert a whole UltraStar library into song folders the game can play.</summary>
public partial class BatchImportWindow : Window
{
    private readonly BatchImportViewModel _vm;

    public BatchImportWindow(BatchImportViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        vm.AddFolderRequested += AddFolder;
        vm.DestinationRequested += PickDestination;
        vm.Songs.CollectionChanged += (_, _) => vm.RaiseCounts();
    }

    private async void AddFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = L.T("Elegir la carpeta con las canciones de UltraStar"),
            Multiselect = true,
            InitialDirectory = UltraStarLibrary(),
        };
        if (dlg.ShowDialog(this) != true) return;
        foreach (var folder in dlg.FolderNames)
            await _vm.AddFolderAsync(folder);
    }

    private void OnOtherAudio(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not BatchSong song) return;
        var dlg = new OpenFileDialog
        {
            Title = L.X("Otro audio para {0}", song.Display),
            Filter = L.T("Audio|*.mp3;*.ogg;*.opus;*.wav;*.flac;*.m4a|Todos los archivos|*.*"),
        };
        if (dlg.ShowDialog(this) == true) _vm.UseAudio(song, dlg.FileName);
    }

    private void PickDestination()
    {
        var dlg = new OpenFolderDialog
        {
            Title = L.T("Carpeta donde se guardarán las canciones convertidas"),
            InitialDirectory = Directory.Exists(_vm.Destination) ? _vm.Destination : "",
        };
        if (dlg.ShowDialog(this) == true) _vm.Destination = dlg.FolderName;
    }

    /// <summary>Where UltraStar WorldParty keeps its songs, when it is installed as usual.</summary>
    private static string UltraStarLibrary()
    {
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.MyDocuments })
        {
            var songs = Path.Combine(Environment.GetFolderPath(root), "UltraStar WorldParty", "songs");
            if (Directory.Exists(songs)) return songs;
        }
        return "";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy)
        {
            var r = MessageBox.Show(this, L.T("La conversión sigue en marcha. ¿Pararla y cerrar?"),
                                    L.T("Convertir en lote"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
            _vm.CancelCommand.Execute(null);
        }
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
