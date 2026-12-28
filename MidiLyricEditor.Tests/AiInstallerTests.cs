using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>The quick AI installer, with everything outside the program made up.</summary>
[Collection("AppSettings")]      // alone: it moves the AI folder for a moment
public class AiInstallerTests
{
    private sealed class Fake
    {
        public readonly Dictionary<string, AiState> States = AiInstaller.Components.ToDictionary(c => c.Id, _ => AiState.Missing);
        public readonly List<string> Installed = [];
        public readonly HashSet<string> Fails = [];
        public string? Gpu = "RTX";
        public long Free = 100_000_000_000;
        public bool EngineWorks = true;
        public Func<string, CancellationToken, Task>? During;

        public AiInstallViewModel.Backend Backend => new(
            _ => Task.FromResult(AiInstaller.Components.ToDictionary(c => c.Id, c => (States[c.Id], States[c.Id] == AiState.Ok ? 0.0 : c.DownloadMb))),
            async (id, progress, _, ct) =>
            {
                Installed.Add(id);
                progress.Report(new VocalAiProgress(id, 50, "a medias"));
                if (During is not null) await During(id, ct);
                if (Fails.Contains(id)) throw new InvalidOperationException("sin conexión");
                States[id] = AiState.Ok;
            },
            _ => Task.FromResult(Gpu), () => Free, _ => Task.FromResult(EngineWorks));
    }

    private static AiInstallItem Item(AiInstallViewModel vm, string id) => vm.Items.First(i => i.Component.Id == id);

    [Fact]
    public async Task Installs_everything_missing_with_the_engine_first()
    {
        var fake = new Fake();
        fake.States["mert"] = AiState.Ok;
        var vm = new AiInstallViewModel(fake.Backend);
        await vm.Ready;
        Assert.True(Item(vm, AiInstaller.UrlTools).Selected);          // the YouTube downloader is part of it
        Assert.False(Item(vm, "mert").Selected);
        await vm.InstallAsync();
        Assert.Equal(AiInstaller.Engine, fake.Installed[0]);
        Assert.Equal(AiInstaller.Components.Count - 1, fake.Installed.Count);
        Assert.DoesNotContain("mert", fake.Installed);
        Assert.All(vm.Items, i => Assert.True(i.IsInstalled));
        Assert.Contains("Todo está instalado", vm.Summary);
        Assert.False(vm.CanInstall);
    }

    [Fact]
    public async Task What_fails_can_be_tried_again_alone()
    {
        var fake = new Fake { Fails = { "some" } };
        var vm = new AiInstallViewModel(fake.Backend);
        await vm.Ready;
        await vm.InstallAsync();
        Assert.True(Item(vm, "fretformer3").IsInstalled);                // the ones after it went on
        Assert.True(Item(vm, "some").Failed);
        Assert.Equal("Reintentar lo que falló", vm.InstallLabel);
        fake.Fails.Clear();
        fake.Installed.Clear();
        await vm.InstallAsync();
        Assert.Equal(["some"], fake.Installed);
        Assert.True(Item(vm, "some").IsInstalled);
    }

    [Fact]
    public async Task Without_the_engine_nothing_else_is_tried()
    {
        var fake = new Fake { Fails = { AiInstaller.Engine } };
        var vm = new AiInstallViewModel(fake.Backend);
        await vm.Ready;
        await vm.InstallAsync();
        Assert.Equal([AiInstaller.Engine], fake.Installed);
        Assert.True(Item(vm, "demucs").Selected);
        // the engine goes with whatever needs it, and nothing stays without it
        vm.NoneCommand.Execute(null);
        Item(vm, "demucs").Selected = true;
        Assert.True(Item(vm, AiInstaller.Engine).Selected);
        Item(vm, AiInstaller.Engine).Selected = false;
        Assert.False(Item(vm, "demucs").Selected);
    }

    [Fact]
    public async Task Stopping_keeps_what_was_done_and_the_rest_ticked()
    {
        var fake = new Fake();
        AiInstallViewModel vm = null!;
        fake.During = async (id, ct) => { if (id == "beat") { vm.Cancel(); await Task.Delay(Timeout.Infinite, ct); } };
        vm = new AiInstallViewModel(fake.Backend);
        await vm.Ready;
        await vm.InstallAsync();
        Assert.False(vm.IsBusy);
        Assert.Equal("beat", fake.Installed[^1]);
        Assert.True(Item(vm, "demucs").IsInstalled);
        Assert.True(Item(vm, "beat").Selected);
        Assert.False(Item(vm, "beat").Failed);
        Assert.True(Item(vm, "fretformer3").Selected);
        Assert.Contains("parada", vm.Status);
    }

    [Fact]
    public async Task Says_when_it_does_not_fit_and_when_there_is_no_card()
    {
        var fake = new Fake { Free = 5_000_000_000, Gpu = null };
        var vm = new AiInstallViewModel(fake.Backend);
        await vm.Ready;
        Assert.True(vm.NoGpu);
        Assert.Contains("NVIDIA", vm.GpuText);
        Assert.False(vm.CanInstall);
        Assert.Contains("No cabe", vm.Summary);
        fake.Free = 100_000_000_000;
        Assert.True(vm.CanInstall);
    }

    [Fact]
    public async Task An_engine_that_does_not_work_is_offered_again()
    {
        var fake = new Fake { EngineWorks = false };
        foreach (var id in fake.States.Keys) fake.States[id] = AiState.Ok;
        var vm = new AiInstallViewModel(fake.Backend);
        await vm.Ready;
        await vm.EngineChecked;
        Assert.Equal(AiState.Broken, Item(vm, AiInstaller.Engine).State);
        Assert.True(vm.CanInstall);
    }

    [Fact]
    public void Only_one_install_at_a_time()
    {
        var root = Directory.CreateTempSubdirectory("mle_lock_").FullName;
        Environment.SetEnvironmentVariable("MLE_AI_ROOT", root);
        try
        {
            Assert.Equal(root, VocalAiEnvironment.AiRoot);
            using (VocalAiEnvironment.BeginInstall())
                Assert.Throws<InvalidOperationException>(() => VocalAiEnvironment.BeginInstall());
            VocalAiEnvironment.BeginInstall().Dispose();
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MLE_AI_ROOT", null);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void The_list_matches_the_python_side()
    {
        var py = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "tools", "vocalai", "installer.py"));
        var checks = py[py.IndexOf("CHECKS = {", StringComparison.Ordinal)..];
        checks = checks[..checks.IndexOf("\n}", StringComparison.Ordinal)];
        var ids = System.Text.RegularExpressions.Regex.Matches(checks, "^\\s+\"([\\w-]+)\":", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(AiInstaller.Components.Select(c => c.Id).Except([AiInstaller.Engine, AiInstaller.UrlTools]).ToHashSet(), ids);
    }

    /// <summary>The real thing, on a folder of its own: MLE_AI_ROOT and MLE_AI_INSTALL (ids separated by commas).</summary>
    [Fact]
    public async Task Real_install()
    {
        var ids = Environment.GetEnvironmentVariable("MLE_AI_INSTALL");
        if (string.IsNullOrEmpty(ids)) return;
        Assert.False(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MLE_AI_ROOT")));
        var log = Path.Combine(VocalAiEnvironment.AiRoot, "real.log");
        Directory.CreateDirectory(VocalAiEnvironment.AiRoot);
        void Say(string s) { lock (log) File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss} {s}\n"); }
        using var cts = new CancellationTokenSource();
        if (Environment.GetEnvironmentVariable("MLE_AI_STOP") is { Length: > 0 } s) cts.CancelAfter(TimeSpan.FromSeconds(double.Parse(s)));
        foreach (var id in ids.Split(','))
        {
            Say("== " + id);
            try { await AiInstaller.InstallAsync(id, new Progress<VocalAiProgress>(p => Say($"{p.Pct:0} {p.Message}")), new Progress<string>(Say), cts.Token); }
            catch (Exception ex) { Say("ERROR " + ex.GetType().Name + ": " + ex.Message); }
        }
        foreach (var (id, st) in await AiInstaller.CheckAsync(CancellationToken.None)) Say($"{id}: {st.State} {st.Mb:0}");
    }

    /// <summary>Pictures of the window (MLE_AI_SHOTS = folder).</summary>
    [Fact]
    public void Render_window()
    {
        var outDir = Environment.GetEnvironmentVariable("MLE_AI_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        ImportIntoSongTests.Sta(() =>
        {
            if (Application.Current is null) { var app = new App(); app.InitializeComponent(); }
            var fresh = new Fake { Gpu = "NVIDIA GeForce RTX 3060 Ti" };
            Shoot(fresh, "nueva", 820, 860);
            Shoot(fresh, "pequena", 560, 460);
            var part = new Fake { Gpu = null, Free = 9_000_000_000 };
            foreach (var id in new[] { "engine", "demucs", "beat", "align-es" }) part.States[id] = AiState.Ok;
            part.States["fretformer3"] = AiState.Outdated;
            part.States["karaoke"] = AiState.Broken;
            Shoot(part, "a_medias", 820, 860);
            Shoot(new Fake { Free = 2_000_000_000 }, "no_cabe", 700, 700);
            var busy = new Fake { During = (id, ct) => id == "demucs" ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask };
            Shoot(busy, "instalando", 820, 860, start: true);
            return true;
        });

        void Shoot(Fake fake, string name, double w, double h, bool start = false)
        {
            var vm = new AiInstallViewModel(fake.Backend);
            var win = new AiInstallWindow(vm) { Width = w, Height = h, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000, ShowInTaskbar = false };
            win.Height = h;
            win.Show();
            if (start) _ = vm.InstallAsync();
            for (int i = 0; i < 20; i++) win.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            foreach (var scale in new[] { 1.0, 1.5 })
            {
                var root = (FrameworkElement)win.Content;
                var rtb = new RenderTargetBitmap((int)(win.ActualWidth * scale), (int)(win.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                rtb.Render(win);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using var f = File.Create(Path.Combine(outDir, $"{name}_{scale * 100:0}.png"));
                enc.Save(f);
            }
            vm.Cancel();
            for (int i = 0; i < 20; i++) win.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            win.Close();
        }
    }
}
