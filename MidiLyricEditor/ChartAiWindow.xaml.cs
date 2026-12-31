using MidiLyricEditor.Services;
using System.Windows;
using System.Windows.Controls;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Window: generate PART DRUMS / BASS / GUITAR / KEYS from the audio with the STRUM models + Basic Pitch.</summary>
public partial class ChartAiWindow : Window
{
    public ChartAiWindow(ChartAiViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Services.VocalAi.AiInstaller.Changed += vm.Recheck;
        Closed += (_, _) => Services.VocalAi.AiInstaller.Changed -= vm.Recheck;
        vm.Imported += Close;
        Closing += (_, e) =>
        {
            if (vm.IsBusy)
            {
                var r = MessageBox.Show(this, L.T("Hay un proceso en marcha. ¿Cancelarlo y cerrar?"), L.T("Generar instrumentos con IA"),
                                        MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
                vm.CancelCommand.Execute(null);
            }
        };
    }

    private void OnLogChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb) tb.ScrollToEnd();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private ChartAiViewModel Vm => (ChartAiViewModel)DataContext;

    private void OnOpenLicence(object sender, RoutedEventArgs e) => OpenUrl(Vm.MsLicenceUrl);
    private void OnOpenTokens(object sender, RoutedEventArgs e) => OpenUrl(Vm.MsTokensUrl);

    /// <summary>The token goes straight from the password box to the engine (never to a bound property or the log).</summary>
    private async void OnConnectHf(object sender, RoutedEventArgs e)
    {
        var token = HfToken.Password;
        HfToken.Clear();
        await Vm.ConnectHuggingFaceAsync(token);
    }

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(L.X("No se pudo abrir el navegador: {0}\n\n{1}", ex.Message, url), L.T("Generar instrumentos con IA")); }
    }

    private void OnOpenAiInstaller(object sender, RoutedEventArgs e) => (Application.Current.MainWindow as MainWindow)?.ShowAiInstaller();

    private void OnOpenGuide(object sender, RoutedEventArgs e) => Services.WebHelp.Open(Services.WebHelp.ChartAi);
}
