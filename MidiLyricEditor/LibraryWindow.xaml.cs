using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Window: every song of a folder with what is wrong with it, and the fixes.</summary>
public partial class LibraryWindow : Window
{
    private readonly LibraryViewModel _vm;
    private readonly string _start;

    /// <summary>Open this song folder in the editor.</summary>
    public event Action<string>? OpenSongRequested;

    public LibraryWindow(LibraryViewModel vm, string startFolder)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        _start = startFolder;
        vm.FolderRequested += PickFolder;
        vm.FixRequested += Fix;
        vm.ExportRequested += Export;
        vm.OpenRequested += folder => OpenSongRequested?.Invoke(folder);
        vm.ShowFolderRequested += folder => Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private async void PickFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = L.T("Elegir la carpeta con las canciones"),
            InitialDirectory = _vm.Root.Length > 0 ? _vm.Root : _start,
        };
        if (dlg.ShowDialog(this) == true) await _vm.AnalyzeAsync(dlg.FolderName);
    }

    private async void Fix()
    {
        var r = MessageBox.Show(this,
            L.F($"Se va a hacer en las {_vm.MarkedCount} canciones marcadas:\n\n{_vm.Plan}\n\nNada se borra: los archivos que salen se guardan en una carpeta aparte, y de los charts queda la versión anterior.\n\n¿Seguir?"),
            L.T("Arreglar canciones"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r == MessageBoxResult.Yes) await _vm.FixAsync();
    }

    private void Export()
    {
        var dlg = new SaveFileDialog { Title = L.T("Guardar la lista"), Filter = L.T("Tabla para Excel (*.csv)|*.csv"), FileName = "canciones.csv" };
        if (dlg.ShowDialog(this) != true) return;
        try { File.WriteAllText(dlg.FileName, _vm.ToCsv(), new UTF8Encoding(true)); }
        catch (Exception ex)
        {
            AppLog.Error("library csv", ex);
            MessageBox.Show(this, L.X("No se pudo guardar la lista: {0}", ex.Message), L.T("Guardar la lista"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnTick(object sender, RoutedEventArgs e) => _vm.RaiseCounts();

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: LibrarySong song }) OpenSongRequested?.Invoke(song.Folder);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy) _vm.CancelCommand.Execute(null);      // the song being fixed is finished or left as it was
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
