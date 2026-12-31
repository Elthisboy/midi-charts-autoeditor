using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor;

/// <summary>Dialog: the app-wide preferences (default export folder, default charter) and learning from the user's corrections.</summary>
public partial class AppSettingsWindow : Window
{
    private readonly CancellationTokenSource _cts = new();
    private bool _learning;

    public AppSettingsWindow()
    {
        InitializeComponent();
        ExportFolderBox.Text = AppSettings.ExportFolder;
        CharterBox.Text = AppSettings.Charter;
        LanguageBox.SelectedValue = AppSettings.Language;
        (Theme.Current == Theme.Oscuro ? ThemeOscuro : ThemeGrafito).IsChecked = true;
        DataFolderHint.Text = (AppPaths.UsingPortableData
                ? L.X("Modo portátil: los ajustes y el registro viajan con el programa, en «{0}».", AppPaths.DataDir)
                : L.X("Los ajustes y el registro se guardan en «{0}».", AppPaths.DataDir))
            + (AppPaths.IsPortable
                ? L.T(" El motor de IA (unos 8 GB) se instala en cada equipo, no en el pendrive.")
                : "");
        Loaded += async (_, _) => await RefreshLearnStatusAsync();
        Closed += (_, _) => { _cts.Cancel(); Theme.Apply(AppSettings.Theme); };       // cancelled: the theme that was there
    }

    // ── learning from the corrections ─────────────────────────────────

    private static string CurrentModelText()
    {
        try
        {
            if (!File.Exists(VocalAiRunner.UserModelInfoPath)) return L.T("Ahora usa el modelo de fábrica.");
            using var doc = JsonDocument.Parse(File.ReadAllText(VocalAiRunner.UserModelInfoPath));
            var r = doc.RootElement;
            if (!r.TryGetProperty("enabled", out var en) || !en.GetBoolean()) return L.T("Ahora usa el modelo de fábrica.");
            var when = r.TryGetProperty("when", out var w) ? w.GetString() : "";
            var n = r.TryGetProperty("songs", out var s) ? s.GetInt32() : 0;
            var b = r.TryGetProperty("before", out var bb) ? bb.GetDouble() : 0;
            var a = r.TryGetProperty("after", out var aa) ? aa.GetDouble() : 0;
            return L.F($"Ahora usa lo aprendido el {when} de {n} canciones ({b:P0} → {a:P0} de notas acertadas en tus canciones).");
        }
        catch { return L.T("Ahora usa el modelo de fábrica."); }
    }

    private async Task RefreshLearnStatusAsync()
    {
        var current = CurrentModelText();
        ForgetButton.IsEnabled = File.Exists(VocalAiRunner.UserModelInfoPath);
        if (!VocalAiEnvironment.IsInstalled)
        {
            LearnStatus.Text = L.T("El motor de IA no está instalado (se instala desde «Generar voces con IA»).");
            LearnButton.IsEnabled = false;
            return;
        }
        LearnStatus.Text = L.X("Buscando canciones corregidas… {0}", current);
        try
        {
            var r = await VocalAiRunner.LearnAsync("status", null, _cts.Token);
            int usable = r.GetProperty("usable").GetInt32();
            int min = r.GetProperty("min_songs").GetInt32();
            int generated = r.GetProperty("songs").GetArrayLength();
            LearnStatus.Text = generated == 0
                ? L.X("Todavía no hay canciones con voces generadas por la IA. {0}", current)
                : L.X("{0} de {1} canciones con voces generadas tienen correcciones tuyas{2}{3}", usable, generated, usable < min ? L.F($" (hacen falta {min} para aprender). ") : ". ", current);
            LearnButton.IsEnabled = usable >= min && !_learning;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LearnStatus.Text = L.X("No se pudo revisar las canciones: {0}", ex.Message);
            AppLog.Write("learn status: " + ex);
        }
    }

    private async void OnLearn(object sender, RoutedEventArgs e)
    {
        _learning = true;
        LearnButton.IsEnabled = ForgetButton.IsEnabled = false;
        LearnProgress.Visibility = Visibility.Visible;
        LearnProgress.Value = 0;
        var progress = new Progress<VocalAiProgress>(p =>
        {
            LearnProgress.Value = p.Pct;
            if (p.Message.Length > 0) LearnStatus.Text = p.Message;
        });
        try
        {
            var r = await VocalAiRunner.LearnAsync("", progress, _cts.Token);
            var msg = L.Engine(r.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "");
            LearnStatus.Text = msg;
            MessageBox.Show(this, msg, L.T("Aprender de tus correcciones"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            AppLog.Write("learn: " + ex);
            MessageBox.Show(this, L.X("No se pudo aprender: {0}", ex.Message), L.T("Aprender de tus correcciones"),
                            MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _learning = false;
            LearnProgress.Visibility = Visibility.Collapsed;
        }
        await RefreshLearnStatusAsync();
    }

    private async void OnForget(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, L.T("¿Olvidar lo aprendido de tus correcciones y volver al modelo de fábrica? Tus canciones no cambian; puedes volver a aprender cuando quieras."),
                            L.T("Olvidar lo aprendido"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        try
        {
            await VocalAiRunner.LearnAsync("reset", null, _cts.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            AppLog.Write("learn reset: " + ex);
            MessageBox.Show(this, L.X("No se pudo: {0}", ex.Message), L.T("Olvidar lo aprendido"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RefreshLearnStatusAsync();
    }

    // ── the rest ──────────────────────────────────────────────────────

    /// <summary>Seen at once; it stays only with «Guardar».</summary>
    private void OnTheme(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Theme.Apply(ThemeOscuro.IsChecked == true ? Theme.Oscuro : Theme.Grafito);
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("Carpeta donde exportar las canciones") };
        if (Directory.Exists(ExportFolderBox.Text)) dlg.InitialDirectory = ExportFolderBox.Text;
        if (dlg.ShowDialog(this) == true) ExportFolderBox.Text = dlg.FolderName;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var folder = ExportFolderBox.Text.Trim();
        if (folder.Length > 0 && !Directory.Exists(folder))
        {
            MessageBox.Show(this, L.T("Esa carpeta no existe."), L.T("Ajustes generales"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        AppSettings.ExportFolder = folder;
        AppSettings.Charter = CharterBox.Text;
        AppSettings.Theme = Theme.Current;
        AppSettings.Language = LanguageBox.SelectedValue as string;
        bool other = L.Resolve(AppSettings.Language) != L.Current;
        if (other && MessageBox.Show(this, L.T("El idioma cambia al volver a abrir el programa. ¿Reiniciarlo ahora?"), L.T("Idioma"),
                                     MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            Close();
            Restart();
            return;
        }
        Close();
    }

    /// <summary>Closes the program as always (it asks about unsaved changes) and opens it again.</summary>
    private static void Restart()
    {
        if (Application.Current.MainWindow is not { } main) return;
        bool closed = false;
        main.Closed += (_, _) => closed = true;
        App.Reopen = true;
        main.Close();
        if (!closed) App.Reopen = false;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
