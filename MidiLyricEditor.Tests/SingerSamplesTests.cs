using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>Naming the lines of a duet from a few the user answers for: it helps, or it leaves the split as it was.</summary>
public class SingerSamplesTests
{
    /// <summary>A voice-print between the voice A (0) and the voice B (1).</summary>
    private static float[] Print(double at) => [(float)Math.Cos(at * Math.PI / 2), (float)Math.Sin(at * Math.PI / 2), 0.1f];

    /// <summary>12 lines that A and B really take in turns.</summary>
    private static int Truth(int line) => line % 2 == 0 ? 1 : 2;

    /// <summary>A split that gives A nearly everything.</summary>
    private static int MostlyA(int line) => line == 11 ? 2 : 1;

    private static VocalAiSingers Duet(Func<int, int> detected, Func<int, double>? voice = null) => new()
    {
        TwoSingers = true,
        Lines = Enumerable.Range(0, 12).ToDictionary(l => l.ToString(), detected),
        Prints = Enumerable.Range(0, 12).ToDictionary(l => l.ToString(), l => Print(voice?.Invoke(l) ?? (Truth(l) == 1 ? 0.05 : 0.95))),
    };

    private static void Answer(VocalAiSingers s, params int[] lines)
    {
        foreach (var l in lines) { s.SetSinger(l, Truth(l)); s.Confirmed.Add(l); }
    }

    [Fact]
    public void Three_lines_of_each_name_the_rest()
    {
        var s = Duet(MostlyA);
        Answer(s, 0, 1, 2, 3, 4, 5);
        var r = s.NameTheRest(_ => true, ownStems: false);
        Assert.Equal(SamplesOutcome.Applied, r.Outcome);
        Assert.Equal(2, r.Changed);                                    // 7 and 9
        Assert.All(Enumerable.Range(0, 12), l => Assert.Equal(Truth(l), s.SingerOf(l)));
        Assert.Equal([1, 3, 5, 7, 9], s.Edited.Order());

        s.Reset();
        Assert.All(Enumerable.Range(0, 12), l => Assert.Equal(MostlyA(l), s.SingerOf(l)));
        Assert.Empty(s.Edited);
        Assert.Empty(s.Confirmed);
    }

    [Fact]
    public void Turning_half_of_the_song_over_is_not_believed()
    {
        var s = Duet(_ => 1);
        Answer(s, 0, 1, 2, 3, 4, 5);
        Assert.Equal(SamplesOutcome.TooMany, s.NameTheRest(_ => true, false).Outcome);
        Assert.Equal(1, s.SingerOf(7));
        Assert.Equal(2, s.SingerOf(5));                                // what the user said stays
    }

    [Fact]
    public void Leaving_a_singer_with_nearly_nothing_is_not_believed()
    {
        var s = Duet(l => l is 7 or 9 ? 2 : 1, l => l is 1 or 3 or 5 ? 0.95 : 0.05);
        Answer(s, 0, 1, 2, 3, 4, 5);
        Assert.Equal(SamplesOutcome.TooMany, s.NameTheRest(_ => true, false).Outcome);
        Assert.Equal(2, s.SingerOf(7));
    }

    [Fact]
    public void Too_few_samples_or_short_ones_change_nothing()
    {
        var s = Duet(_ => 1);
        Answer(s, 0, 1, 2, 3);
        Assert.Equal(SamplesOutcome.NeedMore, s.NameTheRest(_ => true, false).Outcome);
        Answer(s, 4, 5);
        Assert.Equal(SamplesOutcome.NeedMore, s.NameTheRest(l => l != 5, false).Outcome);
        Assert.Equal(2, s.SingerOf(5));                                // what the user said stays
        Assert.Equal(1, s.SingerOf(7));
    }

    [Fact]
    public void A_split_that_already_had_the_samples_right_is_left_alone()
    {
        var s = Duet(l => l == 11 ? 1 : Truth(l));
        Answer(s, 0, 1, 2, 3, 4, 5);
        Assert.Equal(SamplesOutcome.AlreadyRight, s.NameTheRest(_ => true, false).Outcome);
        Assert.Equal(1, s.SingerOf(11));
    }

    [Fact]
    public void Voices_that_are_too_alike_change_nothing()
    {
        var s = Duet(_ => 1, l => Truth(l) == 1 ? 0.4 : 0.6);
        Answer(s, 0, 1, 2, 3, 4, 5);
        Assert.Equal(SamplesOutcome.TooAlike, s.NameTheRest(_ => true, false).Outcome);
        Assert.Equal(1, s.SingerOf(7));
    }

    [Fact]
    public void Many_lines_that_sound_like_neither_change_nothing()
    {
        var s = Duet(_ => 1, l => l is 6 or 8 ? 0.5 : Truth(l) == 1 ? 0.05 : 0.95);
        Answer(s, 0, 1, 2, 3, 4, 5);
        Assert.Equal(SamplesOutcome.Unsure, s.NameTheRest(_ => true, false).Outcome);
        Assert.Equal(1, s.SingerOf(7));
    }

    [Fact]
    public void A_few_odd_lines_do_not_overrule_the_split_of_a_man_and_a_woman()
    {
        var s = Duet(l => l is 1 or 11 ? 1 : Truth(l));
        Answer(s, 0, 1, 2, 3, 4, 5);
        Assert.Equal(SamplesOutcome.FewChanges, s.NameTheRest(_ => true, ownStems: true).Outcome);
        Assert.Equal(1, s.SingerOf(11));
        Assert.Equal(SamplesOutcome.Applied, s.NameTheRest(_ => true, ownStems: false).Outcome);
        Assert.Equal(2, s.SingerOf(11));
    }

    [Fact]
    public void Lines_of_both_and_the_users_answers_are_not_touched()
    {
        var s = Duet(l => l == 9 ? 3 : 1);
        Answer(s, 0, 1, 2, 3, 4, 5);
        s.SetSinger(7, 1); s.Confirmed.Add(7);                         // against the voice: the user knows
        s.NameTheRest(l => l != 7, false);
        Assert.Equal(3, s.SingerOf(9));
        Assert.Equal(1, s.SingerOf(7));
        Assert.Equal(2, s.SingerOf(11));
    }

    [Fact]
    public void A_result_of_an_older_version_says_it_has_no_voices()
    {
        var s = Duet(_ => 1);
        s.Prints = [];
        Answer(s, 0, 1, 2, 3, 4, 5);
        Assert.Equal(SamplesOutcome.NoPrints, s.NameTheRest(_ => true, false).Outcome);
    }

    [Fact]
    public void Exchanging_A_and_B_exchanges_the_detected_split_too()
    {
        var s = Duet(Truth);
        s.SetSinger(0, 2);
        s.Swap();
        Assert.Equal(1, s.SingerOf(0));
        s.Reset();
        Assert.Equal(2, s.SingerOf(0));
        Assert.Equal(1, s.SingerOf(1));
        Assert.True(s.Swapped);
    }

    [Fact]
    public void What_was_recognised_comes_back_with_the_song()
    {
        VocalAiResult Make() => new() { Singers = Duet(l => l == 0 ? 1 : 2) };
        var r = Make();
        r.SwapSingers();
        Answer(r.Singers!, 0, 1, 2, 3, 4, 5);
        r.Singers!.NameTheRest(_ => true, false);

        var again = Make();
        again.RestoreSingers(r.Singers.Lines, r.Singers.Swapped, r.Singers.Confirmed);
        Assert.Equal(r.Singers.Lines, again.Singers!.Lines);
        Assert.Equal(r.Singers.Confirmed.Order(), again.Singers.Confirmed.Order());
        Assert.Equal(r.Singers.Detected, again.Singers.Detected);
    }

    /// <summary>The list of the window: what is corrected or ticked is a sample, the button waits for enough of them, and all can be undone.</summary>
    [Fact]
    public void The_list_of_the_window_recognises_and_goes_back()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var vm = Window(out var result);
            Assert.False(vm.NameTheRestCommand.CanExecute(null));
            Assert.Contains("A 0, B 0", vm.SamplesHint);
            foreach (var l in new[] { 1, 3, 5 }) vm.SingerLines[l].IsB = true;                  // corrected
            foreach (var l in new[] { 0, 2, 4 }) vm.SingerLines[l].IsConfirmed = true;          // ticked
            Assert.True(vm.NameTheRestCommand.CanExecute(null));
            vm.NameTheRestCommand.Execute(null);
            Assert.All(vm.SingerLines, l => Assert.Equal(Truth(l.Line), l.Singer));
            Assert.Equal(FontStyles.Italic, vm.SingerLines[7].TextStyle);
            Assert.Equal(FontStyles.Normal, vm.SingerLines[1].TextStyle);
            Assert.Equal(6, result.SingerNotes(2, VoiceId.Harmony2).Count);
            Assert.Contains("cambian 2", vm.SamplesHint);

            vm.ResetSingersCommand.Execute(null);
            Assert.All(vm.SingerLines, l => { Assert.Equal(MostlyA(l.Line), l.Singer); Assert.False(l.IsConfirmed); });
            Assert.Single(result.SingerNotes(2, VoiceId.Harmony2));
            Assert.False(vm.ResetSingersCommand.CanExecute(null));
            return true;
        });
    }

    /// <summary>Pictures of the window (MLE_DUET_SHOTS = folder).</summary>
    [Fact]
    public void Render_window()
    {
        var outDir = Environment.GetEnvironmentVariable("MLE_DUET_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        ImportIntoSongTests.Sta(() =>
        {
            if (Application.Current is null) { var app = new App(); app.InitializeComponent(); }
            var vm = Window(out _);
            var win = new VocalAiWindow(vm) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000, ShowInTaskbar = false };
            win.Show();
            Shoot("antes");
            foreach (var l in new[] { 1, 3, 5 }) vm.SingerLines[l].IsB = true;
            foreach (var l in new[] { 0, 2, 4 }) vm.SingerLines[l].IsConfirmed = true;
            vm.NameTheRestCommand.Execute(null);
            Shoot("despues");
            win.Close();
            return true;

            void Shoot(string name)
            {
                for (int i = 0; i < 20; i++) win.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var rtb = new RenderTargetBitmap((int)win.ActualWidth, (int)win.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(win);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using var f = File.Create(Path.Combine(outDir, name + ".png"));
                enc.Save(f);
            }
        });
    }

    private static VocalAiViewModel Window(out VocalAiResult result)
    {
        result = new VocalAiResult
        {
            Notes = Enumerable.Range(0, 12).Select(l => new VocalAiNote { Start = l * 3, End = l * 3 + 2, Midi = 60, Text = "la", Line = l }).ToList(),
            Phrases = Enumerable.Range(0, 12).Select(l => new VocalAiPhrase { Start = l * 3, End = l * 3 + 2, Line = l, Text = $"línea de prueba {l + 1}" }).ToList(),
            Singers = Duet(MostlyA),
        };
        var vm = new VocalAiViewModel(new MainViewModel(), VoiceId.Main, checkEnvironment: false, workDir: Path.GetTempPath()) { Arrangement = VocalArrangement.DuetAlt };
        vm.UseResult(result);
        return vm;
    }
}
