using MidiLyricEditor.Services;
using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: bring instruments from another chart into this song, in sync with its audio.</summary>
public partial class ImportPartsWindow : Window
{
    private readonly ImportPartsViewModel _vm;
    private readonly string? _startFolder;

    public ImportPartsWindow(ImportPartsViewModel vm, string? startFolder)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        _startFolder = startFolder is not null ? Path.GetDirectoryName(startFolder) ?? startFolder : null;
        _vm.Finished += Close;
    }

    private void OnBrowseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = L.T("Carpeta de la canción de la que traer los instrumentos"),
            InitialDirectory = _startFolder is not null && Directory.Exists(_startFolder) ? _startFolder : "",
        };
        if (dialog.ShowDialog(this) == true) _vm.SetSource(dialog.FolderName);
    }

    private void OnBrowseFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = L.T("Chart del que traer los instrumentos"),
            Filter = L.T("Charts (notes.mid, notes.chart)|*.mid;*.midi;*.chart|Todos los archivos|*.*"),
            InitialDirectory = _startFolder is not null && Directory.Exists(_startFolder) ? _startFolder : "",
        };
        if (dialog.ShowDialog(this) == true) _vm.SetSource(dialog.FileName);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy) { e.Cancel = true; return; }      // still comparing the recordings
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
