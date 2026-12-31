using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MidiLyricEditor.Controls;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// The 3D highway with invented charts: overlapping notes stay in order and the hit effects follow the
/// song time. With MLE_HIGHWAY3D_OUT (a folder) it also writes pictures and the time per frame.
/// </summary>
public partial class Highway3DTests
{
    private const int W = 640, H = 480;

    private static (InstrumentEditorViewModel vm, Highway3DControl c) Scene(InstrumentType inst, double pps, params InstrumentNote[] notes)
    {
        // enough for the pack:// pictures; a whole App would stay behind for the other tests
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
        var vm = new InstrumentEditorViewModel { Grid = TempoGrid.Fixed(120, 4, 120_000), IsHighwayView = true };
        vm.PixelsPerSecond = pps;
        var track = vm.Tracks.First(t => t.Instrument == inst);
        foreach (var n in notes) track.Notes.Add(n);
        vm.ActiveTrack = track;
        var c = new Highway3DControl { ViewModel = vm, IsPreview = true, Width = W, Height = H };
        c.Measure(new Size(W, H)); c.Arrange(new Rect(0, 0, W, H));
        return (vm, c);
    }

    private static InstrumentNote Note(double ms, int lane, double dur = 50, bool hopo = false, bool tom = false) =>
        new() { StartMs = ms, Lane = lane, DurationMs = dur, IsHopo = hopo, IsTom = tom };

    private static void Go(InstrumentEditorViewModel vm, Highway3DControl c, double ms)
    {
        vm.CurrentTimeMs = ms;
        vm.ScrollOffsetMs = ms;
        c.RenderNow();
    }

    private static RenderTargetBitmap Shot(Highway3DControl c)
    {
        c.UpdateLayout();
        var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(c);
        return rtb;
    }

    private static void Save(BitmapSource b, string file)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(b));
        using var f = File.Create(file);
        enc.Save(f);
    }

    /// <summary>Fast runs, chords, long notes and a star power phrase on five lanes.</summary>
    private static InstrumentNote[] FastGuitar()
    {
        var l = new List<InstrumentNote>();
        for (int i = 0; i < 48; i++) l.Add(Note(1000 + i * 1000.0 / 16, i / 8 % 5, hopo: i / 8 % 2 == 1));   // 16 a second
        for (int i = 0; i < 36; i++) { l.Add(Note(4000 + i * 1000.0 / 12, 1)); l.Add(Note(4000 + i * 1000.0 / 12, 3)); }
        for (int i = 0; i < 6; i++) { l.Add(Note(7200 + i * 900, i % 5, 700)); l.Add(Note(7200 + i * 900, (i + 2) % 5, 700)); }
        return [.. l];
    }

    private static InstrumentNote[] FastDrums()
    {
        var l = new List<InstrumentNote>();
        for (int i = 0; i < 96; i++)
        {
            double ms = 1000 + i * 1000.0 / 14;
            l.Add(Note(ms, i / 12 % 4 + 1, tom: i / 12 % 2 == 0));
            if (i % 4 == 0) l.Add(Note(ms, 0));
            if (i % 8 == 0) l.Add(Note(ms, 4));
        }
        return [.. l];
    }

    [Fact]
    public void Pictures_and_frame_time()
    {
        var dir = Environment.GetEnvironmentVariable("MLE_HIGHWAY3D_OUT");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ImportIntoSongTests.Sta(() =>
        {
            var timing = new List<string>();
            foreach (var (inst, notes) in new[] { (InstrumentType.Guitar, FastGuitar()), (InstrumentType.Drums, FastDrums()) })
            {
                foreach (double pps in new[] { 120.0, 240, 420, 900 })
                {
                    var (vm, c) = Scene(inst, pps, notes);
                    vm.ActiveTrack!.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = 1490, EndMs = 1990 });
                    c.IsPlaying = true;
                    for (int i = 0; i < 3; i++) { Go(vm, c, 960 + i * 7); Save(Shot(c), Path.Combine(dir, $"{inst}_{pps}_{i}.png")); }
                }
                foreach (double pps in new[] { 120.0, 420 })
                {
                    var (vm, c) = Scene(inst, pps, notes);
                    c.IsPlaying = true;
                    for (double t = 0; t < 900; t += 16) Go(vm, c, t);
                    var up = new List<double>(); var draw = new List<double>(); long bytes = 0;
                    int frame = 0;
                    for (double t = 900; t < 8000; t += 1000.0 / 60)
                    {
                        long b0 = GC.GetAllocatedBytesForCurrentThread(), s = Stopwatch.GetTimestamp();
                        Go(vm, c, t);
                        up.Add(Stopwatch.GetElapsedTime(s).TotalMilliseconds);
                        bytes += GC.GetAllocatedBytesForCurrentThread() - b0;
                        if (frame++ % 8 != 0) continue;
                        s = Stopwatch.GetTimestamp(); Shot(c); draw.Add(Stopwatch.GetElapsedTime(s).TotalMilliseconds);
                    }
                    up.Sort(); draw.Sort();
                    timing.Add($"{inst} {pps}: update median {up[up.Count / 2]:0.000} p95 {up[up.Count * 95 / 100]:0.000} ms · {bytes / 1024.0 / up.Count:0.0} KB/frame · software render median {draw[draw.Count / 2]:0.0} p95 {draw[draw.Count * 95 / 100]:0.0} ms");
                }
            }
            File.WriteAllLines(Path.Combine(dir, "timing.txt"), timing);
            return 0;
        });
    }
}
