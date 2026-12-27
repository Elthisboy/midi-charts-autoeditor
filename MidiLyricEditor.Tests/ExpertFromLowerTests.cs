using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>The Expert of a track that came without one: the difficulties it has go in whole and stay as they were.</summary>
public class ExpertFromLowerTests
{
    private static readonly TempoGrid Grid = TempoGrid.Fixed(120, 4, 60_000);     // a beat = 500 ms

    private static InstrumentNote N(double ms, int lane, double len = 0, bool hopo = false, bool tom = false) =>
        new() { StartMs = ms, Lane = lane, DurationMs = len, IsHopo = hopo, IsTom = tom };

    private static InstrumentTrack Track(InstrumentType inst, params (Difficulty D, InstrumentNote[] Notes)[] parts)
    {
        var t = new InstrumentTrack(inst);
        foreach (var (d, notes) in parts) foreach (var n in notes) t.NotesByDifficulty[d].Add(n);
        return t;
    }

    private static string Text(IEnumerable<InstrumentNote> notes) => string.Join(" ", notes.Select(n => $"{n.StartMs:0}:{n.Lane}"));

    [Fact]
    public void Guide_is_the_hardest_difficulty_and_only_without_Expert()
    {
        Assert.Null(ExpertFromLower.GuideOf(Track(InstrumentType.Bass)));
        Assert.Null(ExpertFromLower.GuideOf(Track(InstrumentType.Bass, (Difficulty.Expert, [N(0, 0)]), (Difficulty.Hard, [N(0, 0)]))));
        Assert.Equal(Difficulty.Medium, ExpertFromLower.GuideOf(Track(InstrumentType.Bass, (Difficulty.Easy, [N(0, 0)]), (Difficulty.Medium, [N(0, 0)]))));
    }

    [Fact]
    public void Guide_notes_stay_and_the_AI_fills_between_them_in_their_colours()
    {
        InstrumentNote[] hard = [N(1000, 1), N(1500, 1), N(2000, 3)];
        // heard 20 ms late, in other colours, with the eighths in between; 2040 is the note at 2000 heard twice
        InstrumentNote[] ai = [N(1020, 0), N(1270, 0), N(1520, 0), N(1770, 0), N(2005, 2), N(2040, 2), N(2250, 4)];
        var x = ExpertFromLower.Merge(InstrumentType.Bass, Difficulty.Hard, hard, ai, Grid);
        Assert.Equal("1000:1 1270:1 1500:1 1770:1 2000:3 2250:4", Text(x));
    }

    [Fact]
    public void Nothing_is_added_inside_a_held_note_nor_far_from_the_guitar_guide()
    {
        InstrumentNote[] hard = [N(1000, 1, 900), N(2000, 2)];
        InstrumentNote[] ai = [N(1000, 1), N(1500, 1), N(2000, 2), N(2250, 2), N(4000, 0)];
        Assert.Equal("1000:1 2000:2 2250:2", Text(ExpertFromLower.Merge(InstrumentType.Guitar, Difficulty.Hard, hard, ai, Grid)));
        Assert.Equal("1000:1 2000:2 2250:2 4000:0", Text(ExpertFromLower.Merge(InstrumentType.Bass, Difficulty.Hard, hard, ai, Grid)));
    }

    [Fact]
    public void Drums_get_the_kick_back_and_keep_the_pads_of_the_guide()
    {
        InstrumentNote[] medium = [N(1000, 1), N(1500, 3, tom: true)];
        InstrumentNote[] ai = [N(1000, 0), N(1000, 2), N(1250, 2), N(1500, 2)];
        var x = ExpertFromLower.Merge(InstrumentType.Drums, Difficulty.Medium, medium, ai, Grid);
        Assert.Equal("1000:0 1000:1 1250:2 1500:3", Text(x));
        Assert.True(x[^1].IsTom);
    }

    [Fact]
    public void A_tail_never_reaches_the_next_note_and_a_repeated_note_is_no_hopo()
    {
        var x = ExpertFromLower.Merge(InstrumentType.Bass, Difficulty.Hard, [N(1000, 1, 250), N(1500, 1, hopo: true)], [N(1000, 1), N(1125, 2, hopo: true), N(1375, 1)], Grid);
        Assert.All(x.Zip(x.Skip(1)), p => Assert.True(p.First.EndMs < p.Second.StartMs));
        Assert.Equal([false, true, false, false], x.Select(n => n.IsHopo));
    }

    [Fact]
    public void Only_the_missing_difficulties_are_written()
    {
        var hard = Enumerable.Range(0, 60).Select(i => N(1000 + 500 * i, i % 4)).ToArray();
        var easy = hard.Where((_, i) => i % 4 == 0).Select(n => N(n.StartMs, 0)).ToArray();
        var track = Track(InstrumentType.Guitar, (Difficulty.Hard, hard), (Difficulty.Easy, easy));
        var ai = Enumerable.Range(0, 120).Select(i => N(1000 + 250 * i, i % 5));
        var made = ExpertFromLower.Complete(track, ai, Grid);
        Assert.Equal([Difficulty.Medium, Difficulty.Expert], made.Keys.Order());
        Assert.Equal(120, made[Difficulty.Expert].Count);
        Assert.NotEmpty(made[Difficulty.Medium]);
        Assert.Subset(made[Difficulty.Expert].Select(n => (n.StartMs, n.Lane)).ToHashSet(), hard.Select(n => (n.StartMs, n.Lane)).ToHashSet());
        Assert.Equal(hard, track.NotesByDifficulty[Difficulty.Hard]);
        Assert.Empty(track.NotesByDifficulty[Difficulty.Expert]);
        // the notes made are new objects: editing Expert does not move Hard
        Assert.DoesNotContain(made[Difficulty.Expert], n => hard.Contains(n));
    }

    [Fact]
    public void Without_anything_heard_the_guide_alone_is_the_Expert() =>
        Assert.Equal("1000:1 1500:2", Text(ExpertFromLower.Merge(InstrumentType.Guitar, Difficulty.Hard, [N(1000, 1), N(1500, 2)], [], Grid)));
}
