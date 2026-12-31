using MidiLyricEditor.Services;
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
        Services.VocalAi.AiInstaller.Changed += vm.Recheck;
        Closed += (_, _) => Services.VocalAi.AiInstaller.Changed -= vm.Recheck;
        Height = Math.Min(960, SystemParameters.WorkArea.Height - 20);
        vm.DestinationRequested += PickDestination;
        // the run may have been left alone: a sound, and the window shows what is missing
        vm.LyricsNeeded += () =>
        {
            System.Media.SystemSounds.Exclamation.Play();
            if (!IsActive) Activate();
            Dispatcher.BeginInvoke(() => SongPanel.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
        };
    }

    private void PickDestination()
    {
        var dlg = new OpenFolderDialog
        {
            Title = L.T("Carpeta donde se crearán las canciones"),
            InitialDirectory = Directory.Exists(_vm.Destination) ? _vm.Destination : "",
        };
        if (dlg.ShowDialog(this) == true) _vm.Destination = dlg.FolderName;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy)
        {
            var r = MessageBox.Show(this, L.T("Se están creando canciones. ¿Parar y cerrar? Las que ya estén terminadas se quedan en el destino."),
                                    L.T("Crear canciones"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
            _vm.CancelCommand.Execute(null);
        }
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnOpenAiInstaller(object sender, RoutedEventArgs e) => (Application.Current.MainWindow as MainWindow)?.ShowAiInstaller();

    private void OnOpenGuide(object sender, RoutedEventArgs e) => Services.WebHelp.Open(Services.WebHelp.FromUrl);
}
