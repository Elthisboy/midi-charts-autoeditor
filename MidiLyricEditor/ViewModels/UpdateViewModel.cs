using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// The strip under the menu that tells about a new version. The public edition downloads it on its own and
/// puts it in place when the program closes; the personal edition, which has parts the published one lacks,
/// only says it exists.
/// </summary>
public sealed class UpdateViewModel : INotifyPropertyChanged
{
    public static UpdateViewModel Current { get; } = new(
        new AppUpdater(new HttpClient { Timeout = TimeSpan.FromMinutes(30) }, AppPaths.AppDir, typeof(App).Assembly.GetName().Version!), Edition.IsPublic);

    private readonly AppUpdater _updater;
    private readonly bool _installs;
    private string _text = "", _page = "";
    private bool _ready, _reopen, _busy;

    public UpdateViewModel(AppUpdater updater, bool installs)
    {
        _updater = updater;
        _installs = installs;
        RestartCommand = new RelayCommand(Restart);
        NewsCommand = new RelayCommand(() => Process.Start(new ProcessStartInfo(_page) { UseShellExecute = true }));
        HideCommand = new RelayCommand(() => Set("", _page, _ready));
        CheckCommand = new RelayCommand(async () => await CheckAsync(asked: true));
    }

    public string Text => _text;
    public bool IsVisible => _text.Length > 0;
    /// <summary>It can be put in place now.</summary>
    public bool IsReady => _ready;
    public bool HasPage => _page.Length > 0;
    public bool AtStart { get => AppSettings.CheckUpdates; set { AppSettings.CheckUpdates = value; Raise(); } }

    public ICommand RestartCommand { get; }
    public ICommand NewsCommand { get; }
    public ICommand HideCommand { get; }
    public ICommand CheckCommand { get; }

    public async Task StartAsync()
    {
        if (_installs) await Task.Run(_updater.CleanUp);
        if (AtStart) await CheckAsync(asked: false);
    }

    /// <param name="asked">The user asked: says also that there is nothing new, or what went wrong.</param>
    public async Task CheckAsync(bool asked)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (asked) Set("Buscando una versión nueva…", "", false);
            var release = await _updater.CheckAsync(CancellationToken.None);
            if (release is null) { Set(asked ? "Ya tienes la última versión." : "", "", false); return; }
            var found = $"Hay una versión nueva: {release.Version}.";
            if (!_installs) { Set(found, release.PageUrl, false); return; }
            if (_updater.Failed(release.Version) && !asked) { Set(found + " No se pudo instalar sola: descárgala desde su página.", release.PageUrl, false); return; }
            if (!_updater.CanWrite()) { Set(found + " No se puede escribir en la carpeta del programa: descárgala desde su página.", release.PageUrl, false); return; }
            Set(found + " Descargando…", release.PageUrl, false);
            var progress = new Progress<double>(p => { if (!_ready && IsVisible) Set($"{found} Descargando… {p:0} %", release.PageUrl, false); });
            await _updater.DownloadAsync(release, progress, CancellationToken.None);
            Set($"La versión {release.Version} está lista: se instalará al cerrar el programa.", release.PageUrl, true);
        }
        catch (Exception ex)
        {
            AppLog.Write("update: " + ex.Message);           // without a connection there is nothing to say
            Set(asked ? "No se pudo comprobar o descargar la versión nueva: " + ex.Message : "", _page, false);
        }
        finally { _busy = false; }
    }

    private void Restart()
    {
        if (Application.Current.MainWindow is not { } window) return;
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        _reopen = true;
        window.Close();                      // asks about unsaved changes, as always
        if (!closed) _reopen = false;
    }

    /// <summary>Windows is shutting down: it could cut the installation halfway. It waits for the next time.</summary>
    public bool ShuttingDown { get; set; }

    /// <summary>The program is closing: the downloaded version takes its place.</summary>
    public void OnExit()
    {
        if (!_ready || !_installs || ShuttingDown) return;
        try { _updater.InstallOnExit(_reopen); }
        catch (Exception ex) { AppLog.Error("update install", ex); }
    }

    private void Set(string text, string page, bool ready)
    {
        (_text, _page, _ready) = (text, page, ready);
        Raise(null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
