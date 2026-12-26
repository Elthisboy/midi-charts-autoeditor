using System.IO;
using Melanchall.DryWetMidi.Core;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>Hard / Medium / Easy from Expert, and the instrument chart check with its fixes.</summary>
public class InstrumentCheckTests
{
    // 120 BPM: a beat is 500 ms, a 16th 125 ms
    private static readonly TempoGrid Grid = TempoGrid.Fixed(120, 4, 120_000);
    private const double Beat = 500;

    private static InstrumentNote N(double beat, int lane, double durMs = 100, bool hopo = false) =>
        new() { StartMs = beat * Beat, DurationMs = durMs, Lane = lane, IsHopo = hopo };

    private static List<double> Beats(IEnumerable<InstrumentNote> notes) =>
        notes.Select(n => n.StartMs / Beat).Distinct().OrderBy(b => b).ToList();

    private static List<int> LanesAt(IEnumerable<InstrumentNote> notes, double beat) =>
        notes.Where(n => Math.Abs(n.StartMs - beat * Beat) < 1).Select(n => n.Lane).OrderBy(l => l).ToList();

    private static T Sta<T>(Func<T> f)
    {
        T result = default!; Exception? err = null;
        var th = new Thread(() => { try { result = f(); } catch (Exception e) { err = e; } });
        th.SetApartmentState(ApartmentState.STA); th.Start(); th.Join();
        if (err != null) throw new Exception(err.ToString(), err);
        return result;
    }

    // ── the reducer ───────────────────────────────────────────────────

    [Fact]
    public void Lower_difficulties_drop_16ths_then_8ths_then_weak_beats()
    {
        var expert = Enumerable.Range(0, 32).Select(i => N(i * 0.25, i % 2)).ToList();   // two bars of 16ths, then a rest

        var hard = DifficultyReducer.Reduce(InstrumentType.Guitar, expert, Difficulty.Hard, Grid);
        Assert.Equal(Enumerable.Range(0, 16).Select(i => i * 0.5), Beats(hard));            // beats and 8ths

        var medium = DifficultyReducer.Reduce(InstrumentType.Guitar, expert, Difficulty.Medium, Grid);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 7.75], Beats(medium));                       // beats + the note before the rest

        var easy = DifficultyReducer.Reduce(InstrumentType.Guitar, expert, Difficulty.Easy, Grid);
        Assert.Equal([0, 2, 4, 6, 7.75], Beats(easy));                                      // beats 1 and 3 + the last one
        Assert.All(expert, n => Assert.True(n.StartMs % 125 == 0));                          // Expert untouched
    }

    [Fact]
    public void Lower_difficulties_squeeze_colours_and_keep_only_playable_chords()
    {
        var expert = new List<InstrumentNote>
        {
            N(0, 4),                       // orange
            N(2, 3),                       // blue
            N(4, 0), N(4, 4),              // G+O
            N(6, 0), N(6, 2), N(6, 4),     // G+Y+O
        };
        var hard = DifficultyReducer.Reduce(InstrumentType.Guitar, expert, Difficulty.Hard, Grid);
        Assert.Equal([4], LanesAt(hard, 0));
        Assert.Equal([0, 3], LanesAt(hard, 4));         // Hard has no G+O: it becomes G+B
        Assert.Equal([0, 2], LanesAt(hard, 6));         // two notes at most, the root first

        var medium = DifficultyReducer.Reduce(InstrumentType.Guitar, expert, Difficulty.Medium, Grid);
        Assert.Equal([3], LanesAt(medium, 0));          // four lanes: orange folds onto blue
        Assert.Equal([0], LanesAt(medium, 4));          // G+B is not a Medium shape

        var easy = DifficultyReducer.Reduce(InstrumentType.Guitar, expert, Difficulty.Easy, Grid);
        Assert.Equal([2], LanesAt(easy, 0));            // three lanes: blue and orange fold onto yellow
        Assert.Equal([2], LanesAt(easy, 2));
        Assert.Equal([0], LanesAt(easy, 4));            // single notes

        // keys keep all five lanes and the top of the chord
        var keys = DifficultyReducer.Reduce(InstrumentType.Keys, [N(0, 4), N(2, 0), N(2, 1), N(2, 2), N(2, 3)], Difficulty.Easy, Grid);
        Assert.Equal([4], LanesAt(keys, 0));
        Assert.Equal([3], LanesAt(keys, 2));
    }

    [Fact]
    public void Drums_keep_their_pads_two_hands_and_the_pulse_on_easy()
    {
        var expert = new List<InstrumentNote>();
        for (int i = 0; i < 16; i++)                     // two bars of 8th hi-hats, kick on every beat
        {
            expert.Add(N(i * 0.5, 2));
            if (i % 2 == 0) expert.Add(N(i * 0.5, 0));
        }
        expert.Add(N(1, 1)); expert.Add(N(1, 5));        // beat 1: kick + hi-hat + snare + crash = three hands
        expert.Add(N(8, 3)); expert.Add(N(9, 4));        // toms after a rest
        expert.Add(N(9.5, 0)); expert.Add(N(9.5, 1));    // last hit: kick + snare off the beat

        var hard = DifficultyReducer.Reduce(InstrumentType.Drums, expert, Difficulty.Hard, Grid);
        Assert.Equal([0, 1, 2], LanesAt(hard, 1));       // kick + two pads

        var easy = DifficultyReducer.Reduce(InstrumentType.Drums, expert, Difficulty.Easy, Grid);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9.5], Beats(easy));   // every beat, no 8ths, the last hit
        Assert.Equal([0, 2], LanesAt(easy, 2));          // kick + hi-hat on the beat stay
        Assert.Equal([3], LanesAt(easy, 8));             // toms keep their colour
        Assert.Equal([4], LanesAt(easy, 9));
        Assert.Equal([1], LanesAt(easy, 9.5));           // a kick off the beat under a pad goes
    }

    [Fact]
    public void Lower_difficulties_keep_long_sustains_and_hopos_only_where_they_still_make_sense()
    {
        var expert = new List<InstrumentNote>
        {
            N(0, 0, 375),                  // ¾ of a beat: a sustain on Expert, too short for Hard
            N(2, 1, 1000),                 // two beats: kept everywhere
            N(4, 0, 100),                  // a tap stays a tap
            N(4.5, 1, hopo: true),         // HOPO right after its note: survives on Hard
            N(4.75, 2, hopo: true),        // a 16th: gone on Hard
            N(5, 3, hopo: true),           // its note was dropped: a HOPO after a gap makes no sense
        };
        var hard = DifficultyReducer.Reduce(InstrumentType.Guitar, expert, Difficulty.Hard, Grid);
        Assert.Equal(125, hard.Single(n => n.StartMs == 0).DurationMs, 3);
        Assert.Equal(1000, hard.Single(n => n.StartMs == 2 * Beat).DurationMs, 3);
        Assert.Equal(100, hard.Single(n => n.StartMs == 4 * Beat).DurationMs, 3);
        Assert.True(hard.Single(n => n.StartMs == 4.5 * Beat).IsHopo);
        Assert.False(hard.Single(n => n.StartMs == 5 * Beat).IsHopo);
        Assert.DoesNotContain(hard, n => n.StartMs == 4.75 * Beat);

        var medium = DifficultyReducer.Reduce(InstrumentType.Guitar, expert, Difficulty.Medium, Grid);
        Assert.Equal(1000, medium.Single(n => n.StartMs == 2 * Beat).DurationMs, 3);
        Assert.DoesNotContain(medium, n => n.IsHopo);
    }

    [Fact]
    public void Apply_replaces_only_the_lower_difficulties_and_round_trips_through_the_midi()
    {
        var track = new InstrumentTrack(InstrumentType.Guitar);
        for (int i = 0; i < 32; i++) track.NotesByDifficulty[Difficulty.Expert].Add(N(i * 0.5, i % 3, hopo: i % 2 == 1));
        track.NotesByDifficulty[Difficulty.Hard].Add(N(100, 4));         // stale hand-made note
        var expertBefore = track.NotesByDifficulty[Difficulty.Expert].ToList();

        var done = DifficultyReducer.Apply(track, Grid, null, learned: false);          // the rules: known counts
        Assert.Equal(expertBefore, track.NotesByDifficulty[Difficulty.Expert]);
        Assert.Equal(32, done[Difficulty.Hard]);
        Assert.DoesNotContain(track.NotesByDifficulty[Difficulty.Hard], n => n.StartMs == 100 * Beat);
        Assert.True(done[Difficulty.Medium] < 32 && done[Difficulty.Easy] < done[Difficulty.Medium]);

        var file = new MidiFile(new TrackChunk(new SetTempoEvent(500_000))) { TimeDivision = new TicksPerQuarterNoteTimeDivision(480) };
        InstrumentMidiParser.ApplyTracks(file, [track]);
        var path = Path.Combine(Path.GetTempPath(), "mle_reduce_" + Guid.NewGuid().ToString("N") + ".mid");
        file.Write(path);
        var again = new InstrumentTrack(InstrumentType.Guitar);
        InstrumentMidiParser.PopulateTracks(path, [again]);
        File.Delete(path);
        foreach (var d in DifficultyReducer.Lower)
        {
            var a = track.NotesByDifficulty[d].OrderBy(n => n.StartMs).ToList();
            var b = again.NotesByDifficulty[d].OrderBy(n => n.StartMs).ToList();
            Assert.Equal(a.Count, b.Count);
            for (int i = 0; i < a.Count; i++)
            {
                Assert.Equal(a[i].StartMs, b[i].StartMs, 1);
                Assert.Equal(a[i].Lane, b[i].Lane);
                Assert.Equal(a[i].IsHopo, b[i].IsHopo);
            }
        }
        Assert.Contains(again.NotesByDifficulty[Difficulty.Hard], n => n.IsHopo);

        var empty = new InstrumentTrack(InstrumentType.Bass);
        empty.NotesByDifficulty[Difficulty.Easy].Add(N(0, 0));
        Assert.Empty(DifficultyReducer.Apply(empty, Grid));               // no Expert: nothing to start from
        Assert.Single(empty.NotesByDifficulty[Difficulty.Easy]);
    }

    // ── the check ─────────────────────────────────────────────────────

    /// <summary>A song with one of each problem.</summary>
    private static List<InstrumentTrack> BrokenSong()
    {
        var guitar = new InstrumentTrack(InstrumentType.Guitar);
        var gx = guitar.NotesByDifficulty[Difficulty.Expert];
        for (int i = 0; i < 64; i++) gx.Add(N(8 + i * 0.5, i % 4));       // 64 notes from 4 s, no star power
        gx.Add(N(8, 0));                                                  // the same note twice
        gx.Add(N(20, 1, 600));                                            // a red held 600 ms: the next red comes at beat 20.5
        gx.Add(N(40, 0)); gx.Add(N(40, 1)); gx.Add(N(40, 2)); gx.Add(N(40, 3));   // four-note chord on Expert
        gx.Add(N(300, 2));                                                // after the end of the audio
        // Hard missing; Medium made from another Expert; Easy with a three-note chord
        var gm = guitar.NotesByDifficulty[Difficulty.Medium];
        for (int i = 0; i < 10; i++) gm.Add(N(8.25 + i * 2, 1));
        var ge = guitar.NotesByDifficulty[Difficulty.Easy];
        ge.Add(N(8, 0)); ge.Add(N(10, 0)); ge.Add(N(10, 1)); ge.Add(N(10, 2));

        var bass = new InstrumentTrack(InstrumentType.Bass);
        for (int i = 0; i < 20; i++)
            foreach (var d in Enum.GetValues<Difficulty>()) bass.NotesByDifficulty[d].Add(N(8 + i, 0));
        bass.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = 100 * Beat, EndMs = 104 * Beat });   // no notes inside
        bass.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = 8 * Beat, EndMs = 12 * Beat });
        bass.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = 11 * Beat, EndMs = 14 * Beat });    // overlaps the previous
        bass.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.Solo, StartMs = 60 * Beat, EndMs = 64 * Beat });         // empty solo

        var drums = new InstrumentTrack(InstrumentType.Drums);
        foreach (var d in Enum.GetValues<Difficulty>())
        {
            drums.NotesByDifficulty[d].Add(N(8, 0));
            drums.NotesByDifficulty[d].Add(N(8, 1)); drums.NotesByDifficulty[d].Add(N(8, 2)); drums.NotesByDifficulty[d].Add(N(8, 5));   // three hands
        }
        return [guitar, bass, drums];
    }

    [Fact]
    public void Check_finds_each_problem_and_fix_all_leaves_only_what_needs_a_person()
    {
        var song = BrokenSong();
        double end = 120 * Beat;
        var issues = InstrumentCheck.Run(song, Grid, end);
        var kinds = issues.Select(i => (i.Kind, i.Instrument, i.Difficulty)).ToHashSet();

        Assert.Contains((InstrumentCheck.Duplicate, InstrumentType.Guitar, Difficulty.Expert), kinds);
        Assert.Contains((InstrumentCheck.Overlap, InstrumentType.Guitar, Difficulty.Expert), kinds);
        Assert.Contains((InstrumentCheck.Chord, InstrumentType.Guitar, Difficulty.Expert), kinds);
        Assert.Contains((InstrumentCheck.AfterEnd, InstrumentType.Guitar, Difficulty.Expert), kinds);
        Assert.Contains((InstrumentCheck.Empty, InstrumentType.Guitar, Difficulty.Hard), kinds);
        Assert.Contains((InstrumentCheck.Stale, InstrumentType.Guitar, Difficulty.Medium), kinds);
        Assert.Contains((InstrumentCheck.Chord, InstrumentType.Guitar, Difficulty.Easy), kinds);
        Assert.Contains((InstrumentCheck.NoStarPower, InstrumentType.Guitar, Difficulty.Expert), kinds);
        Assert.Contains((InstrumentCheck.SpEmpty, InstrumentType.Bass, Difficulty.Expert), kinds);
        Assert.Contains((InstrumentCheck.SpOverlap, InstrumentType.Bass, Difficulty.Expert), kinds);
        Assert.Contains((InstrumentCheck.SoloEmpty, InstrumentType.Bass, Difficulty.Expert), kinds);
        Assert.Contains((InstrumentCheck.Hands, InstrumentType.Drums, Difficulty.Expert), kinds);
        Assert.False(issues.Single(i => i.Kind == InstrumentCheck.Chord && i.Difficulty == Difficulty.Expert).CanFix);   // a choice, not a mistake
        Assert.DoesNotContain(issues, i => i.Kind == InstrumentCheck.Early);    // the first note is at 4 s

        var msg = InstrumentCheck.Fix(song, Grid, end);
        Assert.StartsWith("Arreglado:", msg);
        Assert.Contains("dificultades creadas desde Expert", msg);

        var after = InstrumentCheck.Run(song, Grid, end);
        Assert.All(after, i => Assert.False(i.CanFix, $"{i.Kind} {i.PartLabel}: {i.Message}"));
        Assert.Contains(after, i => i.Kind == InstrumentCheck.Chord && i.Difficulty == Difficulty.Expert);

        var guitar = song[0];
        Assert.NotEmpty(guitar.NotesByDifficulty[Difficulty.Hard]);
        Assert.NotEmpty(guitar.PhrasesOf(PhraseKind.StarPower));
        Assert.DoesNotContain(guitar.NotesByDifficulty[Difficulty.Expert], n => n.StartMs > end);
        var bass = song[1];
        Assert.Single(bass.PhrasesOf(PhraseKind.StarPower));
        Assert.Equal(14 * Beat, bass.PhrasesOf(PhraseKind.StarPower).Single().EndMs, 3);   // the two overlapping ones merged
        Assert.Empty(bass.PhrasesOf(PhraseKind.Solo));
        Assert.Equal([0, 1, 2], LanesAt(song[2].NotesByDifficulty[Difficulty.Expert], 8));
        Assert.Equal("No había nada que se pudiera arreglar solo.", InstrumentCheck.Fix(song, Grid, end));
    }

    [Fact]
    public void Fixing_one_kind_leaves_the_others_and_overlaps_end_before_the_next_note()
    {
        var song = BrokenSong();
        InstrumentCheck.Fix(song, Grid, 0, [InstrumentCheck.Duplicate]);
        var left = InstrumentCheck.Run(song, Grid);
        Assert.DoesNotContain(left, i => i.Kind == InstrumentCheck.Duplicate);
        Assert.Contains(left, i => i.Kind == InstrumentCheck.Overlap);
        Assert.Contains(left, i => i.Kind == InstrumentCheck.Empty);

        InstrumentCheck.Fix(song, Grid, 0, [InstrumentCheck.Overlap]);
        var held = song[0].NotesByDifficulty[Difficulty.Expert].Single(n => n.StartMs == 20 * Beat && n.DurationMs != 100);
        Assert.True(held.EndMs < 20.5 * Beat, $"ends at {held.EndMs}");
        Assert.DoesNotContain(InstrumentCheck.Run(song, Grid), i => i.Kind == InstrumentCheck.Overlap);
    }

    [Fact]
    public void A_clean_chart_has_nothing_to_report()
    {
        var track = new InstrumentTrack(InstrumentType.Guitar);
        for (int i = 0; i < 80; i++) track.NotesByDifficulty[Difficulty.Expert].Add(N(8 + i * 0.5, i % 5));
        DifficultyReducer.Apply(track, Grid);
        var notes = track.NotesByDifficulty[Difficulty.Expert].Select(n => (n.StartMs, n.EndMs)).ToList();
        StarPowerPlanner.Apply(track, PhraseKind.StarPower, StarPowerPlanner.PlanStarPower(notes, Grid, 60_000));
        Assert.Empty(InstrumentCheck.Run([track], Grid, 60_000));
    }

    // ── in the editor ─────────────────────────────────────────────────

    [Fact]
    public void Editor_reduces_and_fixes_as_one_undo_step_each()
    {
        Sta(() =>
        {
            var vm = new InstrumentEditorViewModel { Grid = Grid };
            var guitar = vm.Tracks.First(t => t.Instrument == InstrumentType.Guitar);
            vm.ActiveTrack = guitar;
            for (int i = 0; i < 32; i++) guitar.NotesByDifficulty[Difficulty.Expert].Add(N(8 + i * 0.25, i % 2));
            Assert.Null(vm.ReduceQuestion(all: false));                       // nothing below Expert yet: no need to ask
            Assert.True(vm.ReduceTrackCommand.CanExecute(null));

            vm.ReduceDifficulties(all: false);
            int hard = guitar.NotesByDifficulty[Difficulty.Hard].Count;
            Assert.True(hard > 0);
            Assert.NotNull(vm.ReduceQuestion(all: true));                     // now there is something to replace
            vm.UndoCommand.Execute(null);
            Assert.Empty(guitar.NotesByDifficulty[Difficulty.Hard]);

            guitar.NotesByDifficulty[Difficulty.Expert].Add(N(8, 0));          // a duplicate
            Assert.Contains(vm.RunCheck(), i => i.Kind == InstrumentCheck.Duplicate);
            var msg = vm.FixCheck(InstrumentType.Guitar, [InstrumentCheck.Duplicate]);
            Assert.Contains("notas repetidas", msg);
            Assert.DoesNotContain(vm.RunCheck(), i => i.Kind == InstrumentCheck.Duplicate);
            vm.UndoCommand.Execute(null);
            Assert.Contains(vm.RunCheck(), i => i.Kind == InstrumentCheck.Duplicate);

            var issue = vm.RunCheck().First(i => i.Difficulty == Difficulty.Hard);
            vm.GoTo(issue);
            Assert.Equal(Difficulty.Hard, vm.ActiveDifficulty);
            Assert.Same(guitar, vm.ActiveTrack);

            var check = new InstrumentCheckViewModel(vm);
            Assert.Contains(check.Filters, f => f.Instrument == InstrumentType.Guitar);
            Assert.True(check.FixAllCommand.CanExecute(null));
            check.FixAllCommand.Execute(null);
            Assert.True(check.HasLastFix);
            Assert.DoesNotContain(check.Issues, i => i.CanFix);
            check.Detach();
            return 0;
        });
    }
}
