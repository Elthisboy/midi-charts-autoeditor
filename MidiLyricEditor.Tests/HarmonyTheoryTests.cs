using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

public class HarmonyTheoryTests
{
    private static readonly MusicKey C = new(0, false), Am = new(9, true), Eb = new(3, false);

    [Theory]
    [InlineData(60, 2, 64)]   // C → E: major third
    [InlineData(62, 2, 65)]   // D → F: minor third
    [InlineData(64, 2, 67)]   // E → G
    [InlineData(71, 2, 74)]   // B → D (across the octave)
    [InlineData(60, -2, 57)]  // C → A below
    [InlineData(64, -5, 55)]  // E → G a sixth below
    [InlineData(67, 4, 74)]   // G → D a fifth up
    [InlineData(60, 7, 72)]   // octave
    [InlineData(61, 2, 65)]   // C♯ (out of the key) moves like C and keeps its sharp: E♯ = F
    public void Steps_of_C_major(int midi, int steps, int expected) =>
        Assert.Equal(expected, HarmonyTheory.ShiftByDegrees(midi, steps, C));

    [Fact]
    public void Steps_follow_the_key()
    {
        Assert.Equal(72, HarmonyTheory.ShiftByDegrees(69, 2, Am));   // A → C (minor third)
        Assert.Equal(67, HarmonyTheory.ShiftByDegrees(63, 2, Eb));   // E♭ → G
        Assert.Equal(70, HarmonyTheory.ShiftByDegrees(67, 2, Eb));   // G → B♭
        // a round trip comes back
        for (int m = 40; m < 80; m++)
            if (Eb.Contains(m)) Assert.Equal(m, HarmonyTheory.ShiftByDegrees(HarmonyTheory.ShiftByDegrees(m, 3, Eb), -3, Eb));
    }

    private static List<TheoryNote> Melody(int[] pcs, int tonicMidi, double start = 0, int reps = 6)
    {
        var l = new List<TheoryNote>();
        double t = start;
        for (int r = 0; r < reps; r++)
            foreach (var p in pcs) { l.Add(new(t, 400, tonicMidi + p)); t += 500; }
        return l;
    }

    [Fact]
    public void The_key_is_found_and_a_key_change_too()
    {
        int[] tune = [0, 2, 4, 5, 7, 4, 0, 7, 9, 7, 5, 4, 2, 0, 11, 0];   // a do-re-mi tune ending on the tonic
        Assert.Equal(new MusicKey(7, false), HarmonyTheory.DetectKey(Melody(tune, 67)));      // G major
        int[] minor = [0, 3, 7, 3, 5, 7, 8, 7, 5, 3, 2, 0, 7, 0, 3, 0];
        Assert.Equal(Am, HarmonyTheory.DetectKey(Melody(minor, 57)));

        // 60 s in C, then the same a tone up (D) for 50 s: the last chorus modulates
        var song = Melody(tune, 60, 0, 8).Concat(Melody(tune, 62, 64_000, 7)).ToList();
        var keys = HarmonyTheory.DetectKeys(song);
        Assert.Equal(2, keys.Count);
        Assert.Equal(C, keys[0].Key);
        Assert.Equal(new MusicKey(2, false), keys[1].Key);
        Assert.InRange(keys[1].StartMs, 50_000, 75_000);
        Assert.Equal(C, HarmonyTheory.KeyAt(keys, 10_000));
    }

    [Fact]
    public void Harmonies_stay_in_the_game_range()
    {
        var keys = new List<KeySpan> { new(0, C, 1) };
        var h = HarmonyTheory.Harmonize([new(0, 100, 83), new(100, 100, 37)], +2, keys);
        Assert.All(h, p => Assert.InRange(p, 36, 84));
        Assert.Equal(74, h[0]);    // B5 + third = D6 (86) → an octave down
    }

    [Fact]
    public void The_editor_fills_a_harmony_in_the_key_and_only_the_selection_when_there_is_one()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var vm = new PianoRollViewModel { Grid = TempoGrid.Fixed(120, 4, 60_000) };
            vm.PushUndo();
            int[] tune = [0, 2, 4, 5, 7, 4, 0, 7, 9, 7, 5, 4, 2, 0, 11, 0];
            double t = 0;
            for (int r = 0; r < 3; r++)
                foreach (var p in tune) { var n = vm.CreateNote(t, 60 + p, 400); n.Lyric = "la"; t += 500; }
            Assert.StartsWith("Tonalidad (de V0): Do mayor", vm.KeyInfo);

            vm.ActiveVoice = VoiceId.Harmony2;
            vm.ClearSelection();
            vm.HarmonizeInKey(+2);
            var v2 = vm.Notes.Where(n => n.Voice == VoiceId.Harmony2).OrderBy(n => n.StartMs).ToList();
            Assert.Equal(48, v2.Count);
            Assert.Equal([64, 65, 67, 69, 71], v2.Take(5).Select(n => n.Pitch));   // C D E F G → E F G A B
            Assert.All(v2, n => Assert.Equal("la", n.Lyric));

            // only the selected stretch of V0 is redone: the rest of V2 stays
            foreach (var n in vm.Notes) n.IsSelected = n.Voice == VoiceId.Main && n.StartMs < 2000;
            vm.HarmonizeInKey(-2);
            v2 = vm.Notes.Where(n => n.Voice == VoiceId.Harmony2).OrderBy(n => n.StartMs).ToList();
            Assert.Equal(48, v2.Count);
            Assert.Equal([57, 59, 60, 62, 71], v2.Take(5).Select(n => n.Pitch));   // first four a third below, then still the third above (G → B)

            // the trio and one step of the scale
            vm.ClearSelection();
            vm.HarmonizeTrio();
            Assert.Equal(48, vm.Notes.Count(n => n.Voice == VoiceId.Harmony3));
            var e = vm.Notes.First(n => n.Voice == VoiceId.Main && n.Pitch == 64);
            vm.ClearSelection(); e.IsSelected = true;
            vm.TransposeSelectedDegrees(+1);
            Assert.Equal(65, e.Pitch);   // E → F (a half step: still in C)
            vm.TransposeSelectedDegrees(+1);
            Assert.Equal(67, e.Pitch);

            // copy a stretch of V0 into V1: replaces what V1 had there, the copies stay selected
            vm.CreateNote(0, 50, 3000).Voice = VoiceId.Harmony1;
            foreach (var n in vm.Notes) n.IsSelected = n.Voice == VoiceId.Main && n.StartMs < 1000;
            vm.CopySelectedToVoice(VoiceId.Harmony1);
            var v1 = vm.Notes.Where(n => n.Voice == VoiceId.Harmony1).OrderBy(n => n.StartMs).ToList();
            Assert.Equal([60, 62], v1.Select(n => n.Pitch));
            Assert.All(v1, n => Assert.True(n.IsSelected));
            Assert.Equal(2, vm.Notes.Count(n => n.IsSelected));
            return 0;
        });
    }
}
