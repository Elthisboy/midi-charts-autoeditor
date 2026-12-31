using MidiLyricEditor.Services;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: bring the voice of an UltraStar / WorldParty karaoke file into the song.</summary>
public partial class ImportUltraStarWindow : Window
{
    public ImportUltraStarWindow(ImportUltraStarViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.BrowseRequested += Browse;
        vm.Imported += () => { DialogResult = true; Close(); };
        Loaded += (_, _) => { if (!vm.HasFile) Browse(); };
    }

    private void Browse()
    {
        if (DataContext is not ImportUltraStarViewModel vm) return;
        var dlg = new OpenFileDialog
        {
            Title = L.T("Elegir el .txt de UltraStar"),
            Filter = L.T("Karaoke de UltraStar (*.txt)|*.txt|Todos los archivos (*.*)|*.*"),
            InitialDirectory = LastFolder(),
        };
        if (dlg.ShowDialog(this) == true) vm.LoadFile(dlg.FileName);
    }

    /// <summary>The songs folder of UltraStar WorldParty, when it is installed where it usually is.</summary>
    private static string LastFolder()
    {
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var songs = Path.Combine(Environment.GetFolderPath(root), "UltraStar WorldParty", "songs");
            if (Directory.Exists(songs)) return songs;
        }
        var docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "UltraStar WorldParty", "songs");
        return Directory.Exists(docs) ? docs : "";
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
