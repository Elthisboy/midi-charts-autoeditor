using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace MidiLyricEditor;

public partial class App : Application
{
    private static string CrashLogPath => Services.AppPaths.CrashLogFile;

    protected override void OnStartup(StartupEventArgs e)
    {
        // the new version, started by the old one only to take its place
        if (Services.AppUpdater.RunInstaller(e.Args)) Environment.Exit(0);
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
        if (System.Reflection.Assembly.GetEntryAssembly() == typeof(App).Assembly)      // not from the tests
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
        ViewModels.UpdateViewModel.Current.OnExit();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception);
        MessageBox.Show(
            $"Ocurrió un error inesperado:\n\n{e.Exception.Message}\n\n" +
            $"La aplicación seguirá abierta para que puedas guardar tu trabajo.\n" +
            $"Detalle guardado en:\n{CrashLogPath}",
            "Error", MessageBoxButton.OK, MessageBoxImage.Error);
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
