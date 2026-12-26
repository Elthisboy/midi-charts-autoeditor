using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: songs from YouTube / YouTube Music / Spotify links, made into finished songs.</summary>
public partial class UrlImportWindow : Window
{
    private readonly UrlImportViewModel _vm;

    public UrlImportWindow(UrlImportViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        vm.DestinationRequested += PickDestination;
    }

    private void PickDestination()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Carpeta donde se crearán las canciones",
            InitialDirectory = Directory.Exists(_vm.Destination) ? _vm.Destination : "",
        };
        if (dlg.ShowDialog(this) == true) _vm.Destination = dlg.FolderName;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy)
        {
            var r = MessageBox.Show(this, "Se están creando canciones. ¿Parar y cerrar? Las que ya estén terminadas se quedan en el destino.",
                                    "Crear canciones", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
            _vm.CancelCommand.Execute(null);
        }
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
