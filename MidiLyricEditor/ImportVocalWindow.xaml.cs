using MidiLyricEditor.Services;
using System.Windows;
using Microsoft.Win32;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: bring a melody from an external MIDI file into one voice of the song.</summary>
public partial class ImportVocalWindow : Window
{
    public ImportVocalWindow(ImportVocalViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.BrowseRequested += Browse;
        vm.Imported += () => { DialogResult = true; Close(); };
        Loaded += (_, _) => { if (!vm.HasFile) Browse(); };
    }

    private void Browse()
    {
        if (DataContext is not ImportVocalViewModel vm) return;
        var dlg = new OpenFileDialog
        {
            Title = L.T("Elegir el MIDI con la melodía"),
            Filter = L.T("Archivos MIDI (*.mid;*.midi)|*.mid;*.midi|Todos los archivos (*.*)|*.*"),
        };
        if (dlg.ShowDialog(this) == true) vm.LoadFile(dlg.FileName);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
