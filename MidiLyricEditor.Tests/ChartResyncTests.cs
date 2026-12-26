using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>Putting a chart back in time with its audio (Audio → «Re-sincronizar el chart…»).</summary>
public class ChartResyncTests
{
    /// <summary>A beat-mapped chart (a tempo change every beat) with drums and vocals.</summary>
    private static MidiFile Chart()
    {
        var file = SongProject.BuildEmptyMidi(120, 480, 60_000, "x");
        var tempo = file.GetTrackChunks().First(t => t.Events.Any(e => e is SetTempoEvent));
        var timed = tempo.GetTimedEvents().Where(e => e.Event is not SetTempoEvent).Select(e => (e.Time, e.Event)).ToList();
        for (int beat = 0; beat < 120; beat++)
            timed.Add((beat * 480L, new SetTempoEvent(480_000 + beat % 5 * 10_000)));
        tempo.Events.Clear();
        long prev = 0;
        foreach (var (t, e) in timed.OrderBy(x => x.Time)) { e.DeltaTime = t - prev; prev = t; tempo.Events.Add(e); }

        var drums = new InstrumentTrack(InstrumentType.Drums);
        for (int i = 0; i < 80; i++)
            drums.NotesByDifficulty[Difficulty.Expert].Add(new InstrumentNote { StartMs = 2000 + i * 600, DurationMs = 50, Lane = i % 4 });
        InstrumentMidiParser.ApplyTracks(file, [drums]);
        return file;
    }

    private static List<(long Tick, double Ms)> Notes(MidiFile file)
    {
        var map = file.GetTempoMap();
        return file.GetTrackChunks().SelectMany(t => t.GetTimedEvents())
            .Where(e => e.Event is NoteOnEvent on && on.Velocity > 0)
            .Select(e => (e.Time, MidiTime.TicksToMs(map, e.Time))).OrderBy(n => n.Time).ToList();
    }

    [Fact]
    public void A_constant_shift_moves_every_note_and_keeps_every_tick()
    {
        var file = Chart();
        var before = Notes(file);

        ChartResync.Apply(file, _ => -381, []);

        var after = Notes(file);
        Assert.Equal(before.Select(n => n.Tick), after.Select(n => n.Tick));        // still on the grid
        for (int i = 0; i < before.Count; i++)
            Assert.InRange(after[i].Ms - before[i].Ms, -381.6, -380.4);
    }

    [Fact]
    public void A_drift_or_a_curve_moves_each_note_by_its_own_amount()
    {
        foreach (var (lag, bends) in new (Func<double, double>, double[])[]
        {
            (ms => 20 + ms * 0.002, []),                                            // the new recording drags 0.2 %
            (ms => ms < 20_000 ? 50 : ms < 30_000 ? 50 + (ms - 20_000) * 0.003 : 80, [20_000, 30_000]),
        })
        {
            var file = Chart();
            var before = Notes(file);
            ChartResync.Apply(file, lag, bends);
            var after = Notes(file);
            for (int i = 0; i < before.Count; i++)
                Assert.InRange(after[i].Ms - before[i].Ms - lag(before[i].Ms), -1.0, 1.0);
        }
    }

    [Fact]
    public void The_silence_before_the_first_note_can_shrink_to_almost_nothing()
    {
        var file = Chart();                                   // first note at 2 s
        var before = Notes(file);
        ChartResync.Apply(file, _ => -1950, []);
        var after = Notes(file);
        for (int i = 0; i < before.Count; i++)
            Assert.InRange(after[i].Ms - before[i].Ms, -1950.6, -1949.4);
    }

    [Fact]
    public void A_shift_that_would_put_notes_before_the_audio_is_refused()
    {
        var file = Chart();
        Assert.Throws<InvalidOperationException>(() => ChartResync.Apply(file, _ => -2500, []));
    }

    /// <summary>A loudness curve that never repeats (5 ms steps).</summary>
    private static float[] Envelope(int seconds, int seed)
    {
        var rnd = new Random(seed);
        var env = new float[seconds * 200];
        for (int i = 0; i < env.Length; i += 20)
        {
            float v = (float)rnd.NextDouble();
            for (int k = 0; k < 20 && i + k < env.Length; k++) env[i + k] = v * (1 - k / 25f);
        }
        return env;
    }

    [Fact]
    public void Two_recordings_show_how_much_the_chart_has_to_move()
    {
        var old = Envelope(180, 3);
        // the new one starts 0.9 s earlier; the chart was already moved 0.53 s earlier
        var current = old.Skip(180).ToArray();

        var a = ChartResync.FromEnvelopes(old, current, chartShiftMs: -532);

        Assert.True(a.Reliable);
        Assert.Equal(ResyncMode.Constant, a.Recommended);
        Assert.InRange(a.ConstantMs, -370, -366);                                  // −900 − (−532)
    }

    [Fact]
    public void A_recording_that_runs_slower_is_followed_with_a_drift()
    {
        var old = Envelope(240, 5);
        // the new one is 0.3 % slower: what was at t is now at t · 1.003
        var current = new float[(int)(old.Length * 1.003)];
        for (int i = 0; i < current.Length; i++) current[i] = old[Math.Min(old.Length - 1, (int)(i / 1.003))];

        var a = ChartResync.FromEnvelopes(old, current, chartShiftMs: 0);

        Assert.True(a.Reliable);
        Assert.Equal(ResyncMode.Drift, a.Recommended);
        Assert.InRange(a.LagAt(ResyncMode.Drift, 100_000), 290, 310);              // 0.3 % of 100 s
    }

    [Fact]
    public void The_shift_between_two_versions_of_a_chart_is_what_most_notes_agree_on()
    {
        var a = Chart();
        var b = Chart();
        ChartResync.Apply(b, _ => 240, []);
        Assert.InRange(ChartResync.ChartShift(a, b), 239, 241);
    }
}
