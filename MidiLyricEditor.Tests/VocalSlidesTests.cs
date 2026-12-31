using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

public class VocalSlidesTests
{
    private static void Sta(Action f)
    {
        Exception? err = null;
        var th = new Thread(() => { try { f(); } catch (Exception e) { err = e; } });
        th.SetApartmentState(ApartmentState.STA); th.Start(); th.Join();
        if (err != null) throw new Exception(err.ToString(), err);
    }

    private static VocalNote Note(double a, double b, int pitch, string text) => new() { StartMs = a, EndMs = b, MidiPitch = pitch, Text = text };

    [Fact]
    public void A_slide_gets_a_slope_and_other_syllables_do_not()
    {
        List<VocalNote> v = [Note(0, 500, 60, "a-"), Note(500, 1000, 62, "mor"), Note(1000, 1500, 60, "+"), Note(1500, 2000, 60, "+")];
        Assert.Equal(1, VocalSlides.Ease(v));
        Assert.Equal(500, v[0].EndMs);                    // another syllable: its own note, jump or not
        Assert.Equal(955, v[1].EndMs, 3);
        Assert.Equal(1015, v[2].StartMs, 3);
        Assert.Equal(1500, v[2].EndMs, 3);                // the same pitch: nothing to slide
        Assert.Equal(0, VocalSlides.Ease(v));             // and once is enough
    }

    [Fact]
    public void The_slope_goes_where_the_voice_moves()
    {
        string path = Path.Combine(Path.GetTempPath(), $"f0_{Guid.NewGuid():N}.json");
        // 60 until 1.00 s, a straight line to 62 at 1.08 s
        var hz = Enumerable.Range(0, 300).Select(i => 440 * Math.Pow(2, (60 + 2 * Math.Clamp((i * 0.01 - 1.0) / 0.08, 0, 1) - 69) / 12));
        try
        {
            File.WriteAllText(path, $"{{\"hop_ms\":10,\"hz\":[{string.Join(",", hz.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture)))}]}}");
            var s = VocalSlides.Slope(500, 1000, 72, 1000, 2000, 74, PitchTrack.Load(path, ""))!.Value;     // an octave up is the same
            Assert.InRange(s.From, 990, 1030);
            Assert.InRange(s.To, 1050, 1090);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void An_octave_only_slides_when_the_voice_goes_there()
    {
        PitchTrack Sung(double from, double to)
        {
            string path = Path.Combine(Path.GetTempPath(), $"f0_{Guid.NewGuid():N}.json");
            var hz = Enumerable.Range(0, 300).Select(i => 440 * Math.Pow(2, (from + (to - from) * Math.Clamp((i * 0.01 - 1.0) / 0.08, 0, 1) - 69) / 12));
            try
            {
                File.WriteAllText(path, $"{{\"hop_ms\":10,\"hz\":[{string.Join(",", hz.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture)))}]}}");
                return PitchTrack.Load(path, "")!;
            }
            finally { File.Delete(path); }
        }
        Assert.Null(VocalSlides.Slope(500, 1000, 59, 1000, 2000, 71, Sung(59, 59)));            // one held note: the chart is wrong
        Assert.NotNull(VocalSlides.Slope(500, 1000, 59, 1000, 2000, 71, Sung(59, 71)));
        Assert.NotNull(VocalSlides.Slope(500, 1000, 59, 1000, 2000, 71));                        // drawn by hand, nothing to compare with
        Assert.NotNull(VocalSlides.Slope(500, 1000, 59, 1000, 2000, 61, Sung(59, 59)));          // small ones as always
    }

    [Fact]
    public void Short_notes_keep_a_piece_of_their_own()
    {
        List<VocalNote> v = [Note(0, 40, 60, "oh"), Note(40, 80, 61, "+"), Note(80, 120, 60, "+")];
        Assert.Equal(2, VocalSlides.Ease(v));
        Assert.All(v, n => Assert.True(n.DurationMs >= 9));
        Assert.True(v[0].EndMs < v[1].StartMs && v[1].EndMs < v[2].StartMs);
    }

    [Fact]
    public void Joined_words_are_not_lost()
    {
        Assert.Equal("amor", VocalSlides.JoinLyrics("a-", "mor"));
        Assert.Equal("te§a-", VocalSlides.JoinLyrics("te", "a-"));
        Assert.Equal("oh", VocalSlides.JoinLyrics("oh", ""));
        Assert.Equal("oh", VocalSlides.JoinLyrics("oh", "+"));
    }

    [Fact]
    public void Selected_notes_become_a_slide_and_back()
    {
        Sta(() =>
        {
            var vm = new PianoRollViewModel { Grid = TempoGrid.Fixed(120, 4, 60_000) };
            vm.PushUndo();
            var a = vm.CreateNote(1000, 60, 500); a.Lyric = "a-";
            var b = vm.CreateNote(1500, 62, 500); b.Lyric = "mor";
            var c = vm.CreateNote(4000, 64, 500); c.Lyric = "mío";
            vm.ClearSelection(); a.IsSelected = b.IsSelected = true;
            vm.MakeSlide();
            Assert.Equal(("amor", "+"), (a.Lyric, b.Lyric));
            Assert.Equal((1455.0, 1515.0, 2000.0), (Math.Round(a.EndMs, 3), Math.Round(b.StartMs, 3), Math.Round(b.EndMs, 3)));

            vm.ExtendToNext();                              // does not flatten the slope
            Assert.Equal(1515, b.StartMs, 3);
            Assert.Equal(1455, a.EndMs, 3);

            vm.ClearSelection(); b.IsSelected = true;
            vm.RemoveSlide();
            Assert.Equal(2, vm.Notes.Count);
            Assert.Equal((1000.0, 2000.0, 60), (a.StartMs, Math.Round(a.EndMs, 3), a.Pitch));

            // split, then move the second half to another pitch: the slope comes by itself
            vm.ClearSelection(); a.IsSelected = true;
            vm.Seek(1500);
            vm.SplitAtCursor();
            vm.TransposeSelected(-1);
            var half = vm.Notes.Single(n => n.Lyric == "+");
            Assert.True(half.StartMs - a.EndMs >= 40);
            Assert.Equal("mío", vm.Notes.Single(n => n.Pitch == 64).Lyric);

            // far apart is not one breath
            vm.ClearSelection(); c.IsSelected = true;
            vm.MakeSlide();
            Assert.Equal("mío", vm.Notes.Single(n => n.Pitch == 64).Lyric);
        });
    }

    [Fact]
    public void The_guide_note_glides_without_a_break()
    {
        var v = SynthNote.Voice([(0, 500, 60, "oh"), (560, 1000, 62, "+"), (1000, 1500, 62, "sí")]);
        Assert.Equal((62, 560.0), (v[0].GlideTo, v[0].GlideEndMs));
        Assert.True(v[1].Tied && !v[2].Tied);
        double twoPi = 2 * Math.PI, end = v[0].PhaseAt(0.56) % twoPi;
        Assert.Equal(end, v[1].PhaseAt(0.56) % twoPi, 6);
        double Hz(SynthNote n, double t) => (n.PhaseAt(t + 1e-5) - n.PhaseAt(t - 1e-5)) / 2e-5 / twoPi;
        double c4 = 440 * Math.Pow(2, -9 / 12.0);
        Assert.Equal(c4, Hz(v[0], 0.3), 2);
        Assert.Equal(c4 * Math.Pow(2, 1 / 12.0), Hz(v[0], 0.53), 1);      // half way, one semitone up
        Assert.Equal(c4 * Math.Pow(2, 2 / 12.0), Hz(v[1], 0.7), 2);
    }

    [Fact]
    public void The_slope_is_still_there_after_saving()
    {
        string path = Path.Combine(Path.GetTempPath(), $"slides_{Guid.NewGuid():N}.mid");
        try
        {
            SongProject.BuildBeatMappedMidi([0, 500, 1000, 1500, 2000, 2500, 3000, 3500, 4000], [0, 4, 8], 480, 5_000, "x").Write(path, true);
            var service = new MidiLyricService();
            service.Load(path);
            List<VocalNote> v = [Note(1000, 1500, 60, "oh"), Note(1500, 2000, 62, "+")];
            VocalSlides.Ease(v);
            service.ApplyVocals(v, VocalPhrase.Generate(v, VoiceId.Main));
            service.Write(path);
            var again = new MidiLyricService();
            again.Load(path);
            var read = again.GetAllVoiceVocalNotes().OrderBy(n => n.StartMs).ToList();
            Assert.Equal(["oh", "+"], read.Select(n => n.Text));
            Assert.InRange(read[1].StartMs - read[0].EndMs, 58, 62);
        }
        finally { File.Delete(path); }
    }

    /// <summary>Only with MLE_RENDER_DIR: the piano roll with a stair, a slope and a harmony, to look at.</summary>
    [Fact]
    public void Render_the_piano_roll()
    {
        if (Environment.GetEnvironmentVariable("MLE_RENDER_DIR") is not { Length: > 0 } dir) return;
        Sta(() =>
        {
            var vm = new PianoRollViewModel { Grid = TempoGrid.Fixed(120, 4, 60_000), HorizontalZoom = 260, VerticalZoom = 18, ScrollOffsetPitch = 32 };
            void Add(double a, double b, int p, string t) { var n = vm.CreateNote(a, p, b - a); n.Lyric = t; }
            Add(200, 700, 64, "oh"); Add(700, 1200, 66, "+"); Add(1200, 1800, 64, "+");              // as today
            Add(2300, 2760, 64, "oh"); Add(2820, 3260, 65, "+"); Add(3320, 3900, 62, "+");
            Add(4100, 4500, 67, "ah");
            vm.ClearSelection();
            var c = new MidiLyricEditor.Controls.PianoRollControl { ViewModel = vm, Width = 1300, Height = 420 };
            c.Measure(new System.Windows.Size(1300, 420)); c.Arrange(new System.Windows.Rect(0, 0, 1300, 420)); c.UpdateLayout();
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(1300, 420, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(c);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var f = File.Create(Path.Combine(dir, "roll_slides.png"));
            enc.Save(f);
        });
    }
}
