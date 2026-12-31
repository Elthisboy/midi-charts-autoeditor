using MidiLyricEditor.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Window: create the notes of a voice from the audio and a lyrics text with the AI pipeline.</summary>
public partial class VocalAiWindow : Window
{
    public VocalAiWindow(VocalAiViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Services.VocalAi.AiInstaller.Changed += vm.Recheck;
        Closed += (_, _) => Services.VocalAi.AiInstaller.Changed -= vm.Recheck;
        vm.BrowseRequested += Browse;
        vm.KaraokeCluesRequested += BrowseKaraoke;
        vm.PasteCluesRequested += PasteClues;
        vm.SearchCluesRequested += OpenInBrowser;
        vm.Imported += Close;
        vm.GoToLineRequested += GoToLine;
        Preview.Seek += vm.SeekPreview;
        Closed += (_, _) => vm.Closed();
        LyricsBox.PreviewKeyDown += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            RoutedEventHandler? h = e.Key switch
            {
                Key.D1 or Key.NumPad1 => MarkBacking, Key.D2 or Key.NumPad2 => MarkBoth,
                Key.D3 or Key.NumPad3 => MarkOver, Key.D4 or Key.NumPad4 => MarkOver3, _ => null,
            };
            if (h is null) return;
            h(this, new RoutedEventArgs());
            e.Handled = true;
        };
        Closing += (_, e) =>
        {
            if (vm.IsBusy)
            {
                var r = MessageBox.Show(this, L.T("Hay un proceso en marcha. ¿Cancelarlo y cerrar?"), L.T("Generar voz con IA"),
                                        MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
                vm.CancelCommand.Execute(null);
            }
        };
    }

    private void BrowseKaraoke()
    {
        if (DataContext is not VocalAiViewModel vm) return;
        var dlg = new OpenFileDialog
        {
            Title = L.T("Elegir un karaoke UltraStar de dos cantantes"),
            Filter = L.T("Karaoke UltraStar (*.txt)|*.txt|Todos los archivos (*.*)|*.*"),
        };
        if (vm.SongFolder is { } folder && Services.UltraStarSong.FindIn(folder) is not null) dlg.InitialDirectory = folder;
        if (dlg.ShowDialog(this) == true) vm.UseKaraokeClues(dlg.FileName);
    }

    private void PasteClues()
    {
        string text = "";
        try { text = Clipboard.GetText(); } catch (System.Runtime.InteropServices.ExternalException) { /* another program holds the clipboard */ }
        (DataContext as VocalAiViewModel)?.UseTextClues(text);
    }

    private void OpenInBrowser(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { MessageBox.Show(this, L.X("No se pudo abrir el navegador: {0}", ex.Message), L.T("Generar voz con IA")); }
    }

    private void Browse()
    {
        if (DataContext is not VocalAiViewModel vm) return;
        var dlg = new OpenFileDialog
        {
            Title = L.T("Elegir la letra (.txt o .lrc, una línea por frase)"),
            Filter = L.T("Letra (*.txt;*.lrc)|*.txt;*.lrc|Todos los archivos (*.*)|*.*"),
        };
        if (dlg.ShowDialog(this) == true) vm.LoadTxt(dlg.FileName);
    }

    /// <summary>Selects one line of the lyrics box (a warning of the lyrics checker was clicked).</summary>
    private void GoToLine(int line)
    {
        var tb = LyricsBox;
        if (line < 0 || line >= tb.LineCount) return;
        tb.Focus();
        int at = tb.GetCharacterIndexFromLineIndex(line);
        int len = tb.GetLineLength(line);
        var text = tb.Text;
        while (len > 0 && at + len - 1 < text.Length && text[at + len - 1] is '\r' or '\n') len--;
        tb.Select(at, len);
        tb.ScrollToLine(line);
    }

    // ── mark buttons: they write ( ) [ ] { } {3: } and V1: / V2: for the user ──

    private void Apply(Func<string, int, int, Services.MarkEdit> edit)
    {
        var tb = LyricsBox;
        if (tb.IsReadOnly || !tb.IsEnabled) return;
        var r = edit(tb.Text, tb.SelectionStart, tb.SelectionLength);
        if (r.Text == tb.Text) { tb.Focus(); return; }
        // through the selection, so Ctrl+Z undoes it in one step
        tb.Focus();
        tb.SelectAll();
        tb.SelectedText = r.Text;
        tb.Select(Math.Min(r.SelStart, tb.Text.Length), Math.Min(r.SelLength, tb.Text.Length - Math.Min(r.SelStart, tb.Text.Length)));
    }

    private void MarkBacking(object sender, RoutedEventArgs e) => Apply((t, s, l) => Services.LyricsMarks.Wrap(t, s, l, "(", ")"));
    private void MarkBoth(object sender, RoutedEventArgs e) => Apply((t, s, l) => Services.LyricsMarks.Wrap(t, s, l, "[", "]"));
    private void MarkOver(object sender, RoutedEventArgs e) => Apply((t, s, l) => Services.LyricsMarks.Wrap(t, s, l, "{", "}"));
    private void MarkOver3(object sender, RoutedEventArgs e) => Apply((t, s, l) => Services.LyricsMarks.Wrap(t, s, l, "{3: ", "}"));
    private void LineA(object sender, RoutedEventArgs e) => Apply((t, s, l) => Services.LyricsMarks.SetLinePrefix(t, s, l, "V1:"));
    private void LineB(object sender, RoutedEventArgs e) => Apply((t, s, l) => Services.LyricsMarks.SetLinePrefix(t, s, l, "V2:"));
    private void LineAB(object sender, RoutedEventArgs e) => Apply((t, s, l) => Services.LyricsMarks.SetLinePrefix(t, s, l, "V1+V2:"));
    private void ClearMarks(object sender, RoutedEventArgs e) => Apply(Services.LyricsMarks.ClearMarks);

    private void OnLogChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb) tb.ScrollToEnd();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnOpenAiInstaller(object sender, RoutedEventArgs e) => (Application.Current.MainWindow as MainWindow)?.ShowAiInstaller();

    private void OnOpenGuide(object sender, RoutedEventArgs e) => Services.WebHelp.Open(Services.WebHelp.VocalAi);
}
