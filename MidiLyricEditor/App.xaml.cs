using MidiLyricEditor.Services;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace MidiLyricEditor;

public partial class App : Application
{
    private static string CrashLogPath => Services.AppPaths.CrashLogFile;

    /// <summary>The program closes only to open again (a new language).</summary>
    public static bool Reopen { get; set; }

    private static bool IsTheProgram => System.Reflection.Assembly.GetEntryAssembly() == typeof(App).Assembly;      // not the tests

    public App()
    {
        if (IsTheProgram) Services.L.Start(Services.AppPaths.SettingsFile);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // the new version, started by the old one only to take its place
        if (Services.AppUpdater.RunInstaller(e.Args)) Environment.Exit(0);
        Services.Theme.WatchWindows();
        Services.Theme.Apply(Services.AppSettings.Theme);
        base.OnStartup(e);

        // Any unhandled exception on the UI thread used to close the app silently.
        // Show the error, log it, and keep the app alive so the user can still save.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.SetObserved();
        };
        if (IsTheProgram)
        {
            _ = ViewModels.UpdateViewModel.Current.StartAsync();
            if (ViewModels.TourViewModel.ShowsAtStart(e.Args))
                Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowTourAtStart(), DispatcherPriority.ApplicationIdle);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ViewModels.UpdateViewModel.Current.ShuttingDown = true;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        base.OnExit(e);
        if (ViewModels.UpdateViewModel.Current.OnExit(Reopen) || !Reopen || Environment.ProcessPath is not { } exe) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false })?.Dispose(); }
        catch (Exception ex) { Services.AppLog.Error("reopen", ex); }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception);
        MessageBox.Show(
            L.X("Ocurrió un error inesperado:\n\n{0}\n\nLa aplicación seguirá abierta para que puedas guardar tu trabajo.\nDetalle guardado en:\n{1}", e.Exception.Message, CrashLogPath),
            L.T("Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex) LogCrash(ex);
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
            File.AppendAllText(CrashLogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{ex}\n\n");
        }
        catch { /* logging must never throw */ }
    }
}
