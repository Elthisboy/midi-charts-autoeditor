using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>The mini tour and the links to the guide on the web.</summary>
[Collection("AppSettings")]
public class TourTests
{
    private static TourViewModel New(Action? ai = null, Action? guide = null) => new(ai ?? (() => { }), guide ?? (() => { }));

    [Fact]
    public void Goes_forward_and_back_and_the_last_step_finishes()
    {
        int finished = 0, ai = 0, guide = 0;
        var vm = New(() => ai++, () => guide++);
        vm.Finished += () => finished++;
        Assert.False(vm.BackCommand.CanExecute(null));
        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Index);
        vm.BackCommand.Execute(null);
        Assert.Equal(0, vm.Index);
        Assert.False(vm.HasAction);
        for (int i = 1; i < vm.Steps.Count; i++) { vm.NextCommand.Execute(null); vm.ActionCommand.Execute(null); }
        Assert.True(vm.IsLast);
        Assert.Equal((1, 1, 0), (ai, guide, finished));
        vm.NextCommand.Execute(null);
        Assert.Equal(1, finished);
        Assert.True(vm.IsLast);
    }

    [Fact]
    public void Shows_at_start_until_told_not_to_and_never_when_opened_with_something()
    {
        var file = Path.Combine(Path.GetTempPath(), "mle_tour_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            AppSettings.UseFile(file);
            Assert.True(TourViewModel.ShowsAtStart([]));
            Assert.False(TourViewModel.ShowsAtStart([@"C:\canciones\una"]));
            Assert.False(TourViewModel.ShowsAtStart([AppUpdater.UpdatedArg]));
            var vm = New();
            vm.DontShowAgain = true;
            AppSettings.UseFile(file);                      // as when the program opens again
            Assert.False(TourViewModel.ShowsAtStart([]));
            Assert.True(New().DontShowAgain);
            Assert.Equal(false, AppSettings.Merge([])["ShowTour"]);
            vm.DontShowAgain = false;
            AppSettings.UseFile(file);
            Assert.True(TourViewModel.ShowsAtStart([]));
        }
        finally
        {
            AppSettings.UseFile(TestSetup.SettingsFile);
            File.Delete(file);
        }
    }

    [Fact]
    public void Every_help_link_has_its_page()
    {
        Assert.Equal("https://elthisboy.github.io/midi-charts-autoeditor/docs/introduccion/", WebHelp.Url(WebHelp.Start));
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "web", "src"))) root = root.Parent;
        Assert.NotNull(root);
        foreach (var page in new[] { WebHelp.Start, WebHelp.InstallAi, WebHelp.VocalAi, WebHelp.ChartAi, WebHelp.FromUrl })
            Assert.True(File.Exists(Path.Combine(root.FullName, "web", "src", "content", "docs", "docs", page.Split('/')[0] + ".md")), page);
        Assert.Contains("## Desde un enlace", File.ReadAllText(Path.Combine(root.FullName, "web", "src", "content", "docs", "docs", "primera-cancion.md")));
        Assert.Contains("## From a link", File.ReadAllText(Path.Combine(root.FullName, "web", "src", "content", "docs", "en", "docs", "primera-cancion.md")));
    }

    /// <summary>The window opens, its buttons move it and it closes by itself; with MLE_TOUR_SHOTS also leaves pictures.</summary>
    [Fact]
    public void Window_works()
    {
        var outDir = Environment.GetEnvironmentVariable("MLE_TOUR_SHOTS");
        ImportIntoSongTests.Sta(() =>
        {
            if (Application.Current is null) { var app = new App(); app.InitializeComponent(); }
            foreach (var scale in new[] { 0.75, 1.0, 1.25, 1.5 })
            {
                var vm = New();
                var win = new TourWindow(vm, scale) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000 };
                bool closed = false;
                win.Closed += (_, _) => closed = true;
                win.Show();
                foreach (var _ in vm.Steps)
                {
                    Pump(win);
                    if (!string.IsNullOrEmpty(outDir)) Save(win, Path.Combine(outDir, $"recorrido_{scale * 100:0}_{vm.Index + 1}.png"));
                    vm.NextCommand.Execute(null);
                }
                Pump(win);
                Assert.True(closed);
            }
            if (!string.IsNullOrEmpty(outDir))
                foreach (var scale in new[] { 0.75, 1.0, 1.25, 1.5 })
                {
                    var main = new MainWindow { Width = 1280, Height = 760, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000, ShowInTaskbar = false };
                    ((MainViewModel)main.DataContext).UiScale = scale;
                    main.Show();
                    Pump(main);
                    Save(main, Path.Combine(outDir, $"inicio_{scale * 100:0}.png"));
                    main.ShowTourAtStart();
                    Pump(main);
                    var tour = Assert.IsType<TourWindow>(Assert.Single(main.OwnedWindows.Cast<Window>()));
                    bool tourClosed = false;
                    tour.Closed += (_, _) => tourClosed = true;
                    main.ShowTour();                        // asked again: the same window
                    Assert.Single(main.OwnedWindows.Cast<Window>());
                    main.Close();
                    Assert.True(tourClosed);
                }
            return true;
        });

        static void Pump(Window w) { for (int i = 0; i < 10; i++) w.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); }

        static void Save(Window w, string file)
        {
            var rtb = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(w);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var f = File.Create(file);
            enc.Save(f);
        }
    }
}
