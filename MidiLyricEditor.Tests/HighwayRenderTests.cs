using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Controls;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// Pictures of the instrument highway (YargLaneControl) for a song, to look at its design. Runs only with
/// MLE_HIGHWAY_SONG (a song folder's notes.mid) and MLE_HIGHWAY_OUT (folder for the PNGs); MLE_HIGHWAY_AT
/// = the second at the strikeline (default 60).
/// </summary>
public class HighwayRenderTests
{
    [Fact]
    public void Render_highway()
    {
        var mid = Environment.GetEnvironmentVariable("MLE_HIGHWAY_SONG");
        var outDir = Environment.GetEnvironmentVariable("MLE_HIGHWAY_OUT");
        if (string.IsNullOrEmpty(mid) || string.IsNullOrEmpty(outDir)) return;
        double at = double.Parse(Environment.GetEnvironmentVariable("MLE_HIGHWAY_AT") ?? "60", System.Globalization.CultureInfo.InvariantCulture) * 1000;
        ImportIntoSongTests.Sta(() =>
        {
            if (Application.Current is null) { var app = new App(); app.InitializeComponent(); }
            var file = MidiFile.Read(mid, MidiLyricService.ReadingSettings);
            var vm = new InstrumentEditorViewModel { Grid = TempoGrid.FromTempoMap(file.GetTempoMap(), 600_000) };
            InstrumentMidiParser.PopulateTracks(file, vm.Tracks);
            vm.IsHighwayView = true;
            vm.PixelsPerSecond = 420;
            foreach (var inst in new[] { InstrumentType.Guitar, InstrumentType.Drums, InstrumentType.Bass })
            {
                var track = vm.Tracks.FirstOrDefault(t => t.Instrument == inst && t.NotesByDifficulty[Difficulty.Expert].Count > 0);
                if (track is null) continue;
                vm.ActiveTrack = track;
                vm.ActiveDifficulty = Difficulty.Expert;
                vm.ScrollOffsetMs = at;
                // a section and a solo ahead of the strikeline, to see their marks
                vm.Sections = [new SongSection(at + 1600, "Coro 1")];
                if (!track.Phrases.Any(p => p.Kind == PhraseKind.Solo))
                    track.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.Solo, StartMs = at + 2600, EndMs = at + 9000 });
                foreach (var persp in new[] { true, false })
                {
                    vm.HighwayPerspective = persp;
                    var ctrl = new YargLaneControl { ViewModel = vm, Width = 900, Height = 720 };
                    ctrl.Measure(new Size(900, 720));
                    ctrl.Arrange(new Rect(0, 0, 900, 720));
                    ctrl.UpdateLayout();
                    var rtb = new RenderTargetBitmap(900, 720, 96, 96, PixelFormats.Pbgra32);
                    rtb.Render(ctrl);
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(rtb));
                    using var f = File.Create(Path.Combine(outDir, $"highway_{inst.ToString().ToLowerInvariant()}{(persp ? "" : "_flat")}.png"));
                    enc.Save(f);
                }
            }
                var sp = vm.Tracks.SelectMany(t => t.PhrasesOf(PhraseKind.StarPower).Select(p => (t, p))).FirstOrDefault();
            if (sp.t is not null)
            {
                vm.ActiveTrack = sp.t;
                vm.ScrollOffsetMs = Math.Max(0, sp.p.StartMs - 400);
                vm.HighwayPerspective = true;
                var ctrl = new YargLaneControl { ViewModel = vm, Width = 900, Height = 720 };
                ctrl.Measure(new Size(900, 720)); ctrl.Arrange(new Rect(0, 0, 900, 720)); ctrl.UpdateLayout();
                var rtb = new RenderTargetBitmap(900, 720, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(ctrl);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using var f = File.Create(Path.Combine(outDir, "highway_starpower.png"));
                enc.Save(f);
            }
            // the 3D view of each part
            foreach (var inst in new[] { InstrumentType.Guitar, InstrumentType.Drums })
            {
                var track = vm.Tracks.FirstOrDefault(t => t.Instrument == inst && t.NotesByDifficulty[Difficulty.Expert].Count > 0);
                if (track is null) continue;
                vm.ActiveTrack = track;
                var sp3 = track.PhrasesOf(PhraseKind.StarPower).FirstOrDefault();
                vm.ScrollOffsetMs = inst == InstrumentType.Guitar && sp3 is not null ? Math.Max(0, sp3.StartMs - 400) : at;
                var c3 = new Highway3DControl { ViewModel = vm, Width = 900, Height = 720 };
                c3.Measure(new Size(900, 720)); c3.Arrange(new Rect(0, 0, 900, 720));
                c3.RenderNow(); c3.UpdateLayout();
                var rtb = new RenderTargetBitmap(900, 720, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(c3);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using var f = File.Create(Path.Combine(outDir, $"highway3d_{inst.ToString().ToLowerInvariant()}.png"));
                enc.Save(f);
            }
            return 0;
        });
    }

    /// <summary>
    /// Time per frame of the 3D highway while the song plays (scene update + render), written to
    /// highway3d_timing.txt in MLE_HIGHWAY_OUT. Same env vars as <see cref="Render_highway"/>.
    /// </summary>
    [Fact]
    public void Highway3D_frame_time()
    {
        var mid = Environment.GetEnvironmentVariable("MLE_HIGHWAY_SONG");
        var outDir = Environment.GetEnvironmentVariable("MLE_HIGHWAY_OUT");
        if (string.IsNullOrEmpty(mid) || string.IsNullOrEmpty(outDir)) return;
        double at = double.Parse(Environment.GetEnvironmentVariable("MLE_HIGHWAY_AT") ?? "60", System.Globalization.CultureInfo.InvariantCulture) * 1000;
        ImportIntoSongTests.Sta(() =>
        {
            if (Application.Current is null) { var app = new App(); app.InitializeComponent(); }
            var file = MidiFile.Read(mid, MidiLyricService.ReadingSettings);
            var vm = new InstrumentEditorViewModel { Grid = TempoGrid.FromTempoMap(file.GetTempoMap(), 600_000) };
            InstrumentMidiParser.PopulateTracks(file, vm.Tracks);
            vm.IsHighwayView = true;
            vm.PixelsPerSecond = 420;
            var lines = new List<string>();
            foreach (var inst in new[] { InstrumentType.Guitar, InstrumentType.Drums })
            {
                var track = vm.Tracks.FirstOrDefault(t => t.Instrument == inst && t.NotesByDifficulty[Difficulty.Expert].Count > 0);
                if (track is null) continue;
                vm.ActiveTrack = track;
                vm.ActiveDifficulty = Difficulty.Expert;
                var c3 = new Highway3DControl { ViewModel = vm, Width = 640, Height = 480 };
                c3.Measure(new Size(640, 480)); c3.Arrange(new Rect(0, 0, 640, 480));
                var rtb = new RenderTargetBitmap(640, 480, 96, 96, PixelFormats.Pbgra32);
                const int frames = 240;
                var update = new System.Diagnostics.Stopwatch();
                long bytes = 0;
                var render = new System.Diagnostics.Stopwatch();
                const int renderEvery = 12;                     // RenderTargetBitmap is slow (software): a sample is enough
                int rendered = 0;
                for (int i = 0; i < 60; i++) { vm.ScrollOffsetMs = at + 4000 + i * 1000.0 / 60; c3.RenderNow(); }   // textures, JIT
                for (int i = 0; i < frames; i++)
                {
                    vm.ScrollOffsetMs = at + i * 1000.0 / 60;       // 60 fps through 4 s of the song
                    long b0 = GC.GetAllocatedBytesForCurrentThread();
                    update.Start(); c3.RenderNow(); update.Stop();
                    bytes += GC.GetAllocatedBytesForCurrentThread() - b0;
                    if (i % renderEvery != 0) continue;
                    render.Start(); rtb.Clear(); rtb.Render(c3); render.Stop(); rendered++;
                }
                lines.Add($"{inst}: {track.Notes.Count} notes · update {update.Elapsed.TotalMilliseconds / frames:0.00} ms/frame · allocated {bytes / 1024.0 / frames:0.0} KB/frame · software render {render.Elapsed.TotalMilliseconds / rendered:0.0} ms/frame · models {c3.ModelCount}");
            }
            File.WriteAllLines(Path.Combine(outDir, "highway3d_timing.txt"), lines);
            return 0;
        });
    }
}
