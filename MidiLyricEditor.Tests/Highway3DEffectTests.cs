using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MidiLyricEditor.Controls;
using MidiLyricEditor.Models;
using MidiLyricEditor.ViewModels;
using Xunit;
using static MidiLyricEditor.Controls.Highway3DControl;

namespace MidiLyricEditor.Tests;

public partial class Highway3DTests
{
    private static void Play(InstrumentEditorViewModel vm, Highway3DControl c, double from, double to, double step = 10)
    {
        for (double t = from; t <= to + 1e-6; t += step) Go(vm, c, t);
    }

    private static byte[] Pixels(BitmapSource b)
    {
        var px = new byte[b.PixelWidth * b.PixelHeight * 4];
        b.CopyPixels(px, b.PixelWidth * 4, 0);
        return px;
    }

    // ── notes on top of each other ────────────────────────────────────

    /// <summary>
    /// A picture of a note alone and one with two star power notes (cyan) right behind it: the pixels of the
    /// near note must be the same in both, or the far ones show through it.
    /// </summary>
    [Theory]
    [InlineData(InstrumentType.Guitar, 120, false)]
    [InlineData(InstrumentType.Guitar, 420, false)]
    [InlineData(InstrumentType.Guitar, 900, false)]
    [InlineData(InstrumentType.Drums, 120, true)]     // pads
    [InlineData(InstrumentType.Drums, 420, true)]
    [InlineData(InstrumentType.Drums, 120, false)]    // cymbals
    [InlineData(InstrumentType.Drums, 420, false)]
    public void The_nearer_note_covers_the_next_one(InstrumentType inst, double pps, bool tom)
    {
        ImportIntoSongTests.Sta(() =>
        {
            const double gap = 1000.0 / 16;
            var (vmAlone, alone) = Scene(inst, pps, Note(2000, 2, tom: tom));
            var (vmEmpty, empty) = Scene(inst, pps, Note(60_000, 2, tom: tom));
            var (vmBoth, both) = Scene(inst, pps, Note(2000, 2, tom: tom), Note(2000 + gap, 2, tom: tom), Note(2000 + 2 * gap, 2, tom: tom));
            vmBoth.ActiveTrack!.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = 2000 + gap / 2, EndMs = 3000 });
            for (double ms = 1000; ms < 1950; ms += 137)          // near and far from the player, at uneven places
            {
                Go(vmAlone, alone, ms); Go(vmEmpty, empty, ms); Go(vmBoth, both, ms);
                byte[] a = Pixels(Shot(alone)), e = Pixels(Shot(empty)), b = Pixels(Shot(both));
                int covered = 0, wrong = 0;
                for (int i = 0; i < a.Length; i += 4)
                {
                    if (Far(a, e, i) < 12) continue;                // not a pixel of the near note
                    covered++;
                    if (Far(a, b, i) > 60) wrong++;
                }
                Assert.True(covered > 20, $"the note is not seen at {ms}");
                Assert.True(wrong <= covered * 0.12, $"{wrong} of {covered} pixels show the next note at {ms}");  // only its blurred outline
            }
            return 0;
        });
        static int Far(byte[] x, byte[] y, int i) => Math.Abs(x[i] - y[i]) + Math.Abs(x[i + 1] - y[i + 1]) + Math.Abs(x[i + 2] - y[i + 2]);
    }

    // ── effects ───────────────────────────────────────────────────────

    [Fact]
    public void A_hit_appears_with_the_note_and_ends_by_itself()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var (vm, c) = Scene(InstrumentType.Guitar, 420, Note(1000, 2), Note(1000, 4));
            c.IsPlaying = true;
            Play(vm, c, 800, 990);
            Assert.Empty(c.Effects);
            Go(vm, c, 1000);
            Assert.Equal([2, 4], c.Effects.Select(e => e.Road).Order());
            Assert.All(c.Effects, e => Assert.Equal(EffectKind.Hit, e.Kind));
            Assert.True(c.EffectModels > 0);
            Go(vm, c, 1100);
            Assert.All(c.Effects, e => Assert.Equal(100, e.Age, 3));     // song time, whatever the playback speed
            Go(vm, c, 1000 + RingMs + 1);
            Assert.Empty(c.Effects);
            Assert.Equal(0, c.EffectModels);
            return 0;
        });
    }

    [Fact]
    public void A_long_note_glows_until_it_ends()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var (vm, c) = Scene(InstrumentType.Guitar, 420, Note(1000, 1, 1000));
            c.IsPlaying = true;
            Play(vm, c, 900, 1500);
            Assert.Equal(EffectKind.Held, Assert.Single(c.Effects).Kind);
            Play(vm, c, 1510, 1990);
            Assert.Single(c.Effects);
            Go(vm, c, 2000);
            Assert.Empty(c.Effects);
            Assert.Equal(0, c.EffectModels);
            return 0;
        });
    }

    [Fact]
    public void Drums_light_pads_cymbals_and_the_kick_and_star_power_is_cyan()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var (vm, c) = Scene(InstrumentType.Drums, 420, Note(1000, 0), Note(1000, 1), Note(1000, 3), Note(1500, 0), Note(1500, 4, tom: true));
            vm.ActiveTrack!.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = 1400, EndMs = 1600 });
            c.IsPlaying = true;
            Play(vm, c, 900, 1010);
            Assert.Equal([-1, 0, 2], c.Effects.Select(e => e.Road).Order());
            Assert.Equal(EffectKind.Kick, c.Effects.Single(e => e.Road < 0).Kind);
            Assert.Equal(3, c.Effects.Select(e => e.Color).Distinct().Count());
            Play(vm, c, 1020, 1510);
            Assert.Equal(2, c.Effects.Count);
            Assert.All(c.Effects, e => Assert.Equal(Color.FromRgb(120, 230, 255), e.Color));
            return 0;
        });
    }

    [Fact]
    public void Pausing_jumping_and_looping_leave_nothing_behind()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var notes = Enumerable.Range(0, 200).Select(i => Note(1000 + i * 50, i % 5)).ToArray();
            var (vm, c) = Scene(InstrumentType.Guitar, 420, notes);
            Go(vm, c, 1500);                                        // paused
            Assert.Empty(c.Effects);
            c.IsPlaying = true;
            Go(vm, c, 1500);                                        // starts here: only the note that is here
            Assert.Single(c.Effects);
            Play(vm, c, 1510, 1700);
            Assert.InRange(c.Effects.Count, 2, 5);
            c.IsPlaying = false;
            Go(vm, c, 1705);
            Assert.Empty(c.Effects); Assert.Equal(0, c.EffectModels);
            c.IsPlaying = true;
            Go(vm, c, 1710);                                        // the notes from before the pause do not come back
            Assert.Empty(c.Effects);
            Play(vm, c, 1720, 1900);

            Go(vm, c, 5025);                                        // forward
            Assert.Empty(c.Effects);
            Go(vm, c, 5055);
            Assert.Equal(5, c.Effects.Single().Age, 3);
            Play(vm, c, 5065, 5400);
            Go(vm, c, 2025);                                        // back, as a loop does
            Assert.Empty(c.Effects); Assert.Equal(0, c.EffectModels);
            Go(vm, c, 2055);
            Assert.Single(c.Effects);
            return 0;
        });
    }

    [Fact]
    public void Changing_track_or_difficulty_starts_clean()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var notes = Enumerable.Range(0, 100).Select(i => Note(1000 + i * 50, i % 4)).ToArray();
            var (vm, c) = Scene(InstrumentType.Guitar, 420, notes);
            var bass = vm.Tracks.First(t => t.Instrument == InstrumentType.Bass);
            foreach (var n in notes) { bass.Notes.Add(n.Clone()); vm.ActiveTrack!.NotesByDifficulty[Difficulty.Hard].Add(n.Clone()); }
            c.IsPlaying = true;
            Play(vm, c, 1500, 1720);
            Assert.NotEmpty(c.Effects);
            vm.ActiveDifficulty = Difficulty.Hard;
            Go(vm, c, 1730);
            Assert.Empty(c.Effects); Assert.Equal(0, c.EffectModels);
            Play(vm, c, 1740, 1920);
            Assert.NotEmpty(c.Effects);
            vm.ActiveTrack = bass;
            Go(vm, c, 1930);
            Assert.Empty(c.Effects); Assert.Equal(0, c.EffectModels);
            vm.ActiveTrack = null;
            c.RenderNow();
            Assert.Equal(0, c.EffectModels);
            return 0;
        });
    }

    [Fact]
    public void The_pools_do_not_grow()
    {
        ImportIntoSongTests.Sta(() =>
        {
            // more at once than any real chart: five lanes, 40 chords a second, long notes on top
            var notes = Enumerable.Range(0, 400).SelectMany(i => Enumerable.Range(0, 5).Select(l => Note(1000 + i * 25, l, i % 10 == 0 ? 400 : 20))).ToArray();
            var (vm, c) = Scene(InstrumentType.Guitar, 420, notes);
            c.IsPlaying = true;
            Play(vm, c, 900, 6000);
            int before = c.PooledVisuals, most = 0;
            for (double t = 6010; t < 9000; t += 10) { Go(vm, c, t); most = Math.Max(most, c.EffectModels); }
            Assert.Equal(before, c.PooledVisuals);
            Assert.InRange(most, 1, MaxEffects);
            return 0;
        });
    }

    /// <summary>The effect frame by frame, for looking at it: MLE_HIGHWAY3D_OUT/fx_*.</summary>
    [Fact]
    public void Effect_pictures()
    {
        var dir = Environment.GetEnvironmentVariable("MLE_HIGHWAY3D_OUT");
        if (string.IsNullOrEmpty(dir)) return;
        ImportIntoSongTests.Sta(() =>
        {
            var guitar = new List<InstrumentNote>();
            for (int i = 0; i < 8; i++) { guitar.Add(Note(500 + i * 250, i % 5)); if (i % 4 == 3) guitar.Add(Note(500 + i * 250, 0)); }
            for (int i = 0; i < 16; i++) guitar.Add(Note(2500 + i * 1000.0 / 14, i < 8 ? 1 : 3, hopo: true));
            var held = new[] { Note(500, 0, 1100), Note(500, 2, 1100), Note(1800, 3, 900), Note(2900, 1, 500), Note(2900, 4, 500) };
            var drums = new List<InstrumentNote>();
            for (int i = 0; i < 26; i++)
            {
                double ms = 500 + i * 125;
                if (i % 4 == 0) drums.Add(Note(ms, 0));
                if (i % 8 == 4) drums.Add(Note(ms, 1));
                if (i < 16) { if (i % 2 == 0) drums.Add(Note(ms, 2)); } else drums.Add(Note(ms, i / 3 % 4 + 1, tom: true));
                if (i == 16) drums.Add(Note(ms, 4));
            }
            foreach (var (name, inst, notes, star) in new[] { ("guitar", InstrumentType.Guitar, guitar.ToArray(), 1450.0), ("held", InstrumentType.Guitar, held, 1750.0), ("drums", InstrumentType.Drums, drums.ToArray(), 2450.0) })
            {
                var (vm, c) = Scene(inst, 420, notes);
                vm.ActiveTrack!.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = star, EndMs = star + 900 });
                c.IsPlaying = true;
                Directory.CreateDirectory(Path.Combine(dir, "fx_" + name));
                int f = 0;
                for (double t = 200; t < 3700; t += 1000.0 / 30) { Go(vm, c, t); Save(Shot(c), Path.Combine(dir, "fx_" + name, $"{f++:000}.png")); }
            }
            return 0;
        });
    }
}
