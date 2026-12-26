using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

public class StarPowerTests
{
    [Fact]
    public void Planner_spaces_phrases_20_to_30_s_apart_on_busy_bars_and_avoids_solos()
    {
        var grid = TempoGrid.Fixed(120, 4, 200_000);            // bar = 2 s
        var notes = new List<(double, double)>();
        for (double t = 0; t < 190_000; t += 250) notes.Add((t, t + 100));   // 16ths everywhere
        var solos = new List<StarPowerPlanner.Span> { new(40_000, 48_000) };
        var sp = StarPowerPlanner.PlanStarPower(notes, grid, 200_000, solos);
        Assert.True(sp.Count >= 5 && sp.Count <= 10, $"{sp.Count} phrases");
        Assert.True(sp[0].StartMs >= 8_000);
        for (int i = 1; i < sp.Count; i++)
        {
            double gap = sp[i].StartMs - sp[i - 1].StartMs;
            Assert.InRange(gap, 19_000, 31_000);
            Assert.True(sp[i].StartMs >= sp[i - 1].EndMs);
        }
        Assert.All(sp, s => Assert.True(s.EndMs - s.StartMs <= 8_001));                                   // 4 bars of 2 s at most
        Assert.All(sp.Take(sp.Count - 1), s => Assert.True(s.EndMs - s.StartMs > 4_000));                 // (the last one may hit the end of the notes)
        Assert.All(sp, s => Assert.False(s.StartMs < 48_000 && s.EndMs > 40_000));                        // never over the solo
        Assert.All(sp, s => Assert.Equal(0, s.StartMs % 2000, 3));                                       // on bar lines

        var fills = StarPowerPlanner.PlanDrumFills(notes, grid, 200_000, sp);
        Assert.True(fills.Count > 5, $"{fills.Count} fills");
        Assert.All(fills, f => { Assert.Equal(500, f.EndMs - f.StartMs, 3); Assert.Equal(0, f.EndMs % 8000, 3); });
        Assert.All(fills, f => Assert.False(sp.Any(s => f.StartMs < s.EndMs + 1000 && f.EndMs > s.StartMs - 500)));

        // solos typed by hand: m:ss ranges, snapped to the notes they contain
        var bad = new List<string>();
        var typed = StarPowerPlanner.ParseSpans("0:25-0:47, 2:30-2:40; 1:24 – 2:01.5\n hola", bad);
        Assert.Equal(3, typed.Count);
        Assert.Equal(25_000, typed[0].StartMs); Assert.Equal(47_000, typed[0].EndMs);
        Assert.Equal(84_000, typed[1].StartMs); Assert.Equal(121_500, typed[1].EndMs);
        Assert.Equal(150_000, typed[2].StartMs); Assert.Equal(160_000, typed[2].EndMs);
        Assert.Equal(new[] { "hola" }, bad);
        Assert.Empty(StarPowerPlanner.ParseSpans("2:01-1:24"));
        Assert.Equal("1:24", StarPowerPlanner.FormatTime(84_400));
        var fitted = StarPowerPlanner.FitToNotes([new(25_100, 47_000), new(150_000, 151_000)], [(24_900, 25_000), (25_200, 25_400), (46_950, 47_500)]);
        Assert.Equal(24_900, fitted[0].StartMs); Assert.Equal(47_500, fitted[0].EndMs);
        Assert.Equal(150_000, fitted[1].StartMs);                                              // nothing inside: kept as typed

        // a part that only starts after a long intro still gets its phrases
        var late = new List<(double, double)>();
        for (double t = 60_000; t < 190_000; t += 250) late.Add((t, t + 100));
        var spLate = StarPowerPlanner.PlanStarPower(late, grid, 200_000);
        Assert.True(spLate.Count >= 4, $"{spLate.Count} late phrases");
        Assert.True(spLate[0].StartMs >= 60_000, $"first at {spLate[0].StartMs}");
    }

    [Fact]
    public void Phrases_round_trip_through_the_midi_and_the_vocals_get_overdrive()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_sp_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        try
        {
            ImportIntoSongTests.Sta(() =>
            {
                var vm = new MainViewModel();
                Assert.True(vm.LoadMidiFile(work));
                // a generated guitar part so there is something to plan on
                var grid = vm.BuildTempoGrid();
                var expert = new List<InstrumentNote>();
                for (double t = 0; t < Math.Min(grid.TotalMs, 120_000); t += 400)
                    expert.Add(new InstrumentNote { StartMs = t, DurationMs = 0, Lane = (int)(t / 400) % 5 });
                vm.ImportInstrumentNotes(InstrumentType.Guitar, new Dictionary<Difficulty, List<InstrumentNote>> { [Difficulty.Expert] = expert });
                var guitar = vm.InstrumentTracks.First(t => t.Instrument == InstrumentType.Guitar);
                var before = guitar.Phrases.Count(p => p.Kind == PhraseKind.StarPower);

                var msg = vm.AutoStarPower();
                Assert.Contains("Star Power", msg);
                var sp = guitar.PhrasesOf(PhraseKind.StarPower).ToList();
                Assert.NotEmpty(sp);
                bool hasVocals = vm.Notes.Any(n => n.Voice == VoiceId.Main);
                if (hasVocals) Assert.NotEmpty(vm.Overdrive);

                vm.SaveTo(null);

                var again = new MainViewModel();
                Assert.True(again.LoadMidiFile(work));
                var g2 = again.InstrumentTracks.First(t => t.Instrument == InstrumentType.Guitar);
                var sp2 = g2.PhrasesOf(PhraseKind.StarPower).OrderBy(p => p.StartMs).ToList();
                Assert.Equal(sp.Count, sp2.Count);
                for (int i = 0; i < sp.Count; i++)
                {
                    Assert.InRange(sp2[i].StartMs, sp[i].StartMs - 5, sp[i].StartMs + 5);
                    Assert.InRange(sp2[i].EndMs, sp[i].EndMs - 5, sp[i].EndMs + 5);
                }
                if (hasVocals)
                {
                    Assert.Equal(vm.Overdrive.Count, again.Overdrive.Count);
                    Assert.All(again.Overdrive, o => Assert.Contains(again.Phrases, p => p.Voice == VoiceId.Main && Math.Abs(p.StartMs - o.StartMs) < 2));
                }

                // removing a phrase and saving removes the marker
                g2.Phrases.Remove(sp2[0]);
                again.SaveTo(null);
                var third = new MainViewModel();
                Assert.True(third.LoadMidiFile(work));
                Assert.Equal(sp.Count - 1, third.InstrumentTracks.First(t => t.Instrument == InstrumentType.Guitar).PhrasesOf(PhraseKind.StarPower).Count());
                return 0;
            });
        }
        finally
        {
            File.Delete(work);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }
}
