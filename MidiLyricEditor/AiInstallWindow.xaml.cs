using MidiLyricEditor.Services;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>«IA → Instalar la IA»: the engine, every model and the YouTube downloader from one window.</summary>
public partial class AiInstallWindow : Window
{
    private readonly AiInstallViewModel _vm;

    public AiInstallWindow(AiInstallViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 20);
    }

    /// <summary>False = an installation is running and the user wants it to go on. True = nothing runs any more.</summary>
    public bool ConfirmStop()
    {
        if (!_vm.IsBusy) return true;
        var r = MessageBox.Show(this, L.T("La IA se está instalando. ¿Parar y cerrar?\n\nLo que ya esté terminado se conserva, y la próxima vez seguirá por lo que falte."),
                                L.T("Instalar la IA"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (r != MessageBoxResult.Yes) return false;
        _vm.Cancel();
        return true;
    }

    private bool _stopped;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_stopped && !(_stopped = ConfirmStop())) e.Cancel = true;
        base.OnClosing(e);
    }

    private void OnLogChanged(object sender, TextChangedEventArgs e) => ((TextBox)sender).ScrollToEnd();

    private void OnOpenGuide(object sender, RoutedEventArgs e) => Services.WebHelp.Open(Services.WebHelp.InstallAi);

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
