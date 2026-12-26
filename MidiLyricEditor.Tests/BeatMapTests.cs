using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>New songs on a grid that follows the detected beats (Beat This!) instead of one BPM.</summary>
public class BeatMapTests
{
    [Fact]
    public void Beat_mapped_grid_follows_the_beats_and_starts_bars_on_the_downbeats()
    {
        // a band that speeds up from 100 to 120 BPM, starting 1.3 s in, with one bar of 3 in the middle
        var beats = new List<double>();
        double t = 1300;
        for (int i = 0; i < 64; i++)
        {
            beats.Add(t);
            t += 600 - 100.0 * i / 63;
        }
        var down = new List<double>();
        for (int i = 0; i < 64;)
        {
            down.Add(beats[i]);
            i += i == 16 ? 3 : 4;
        }
        var file = SongProject.BuildBeatMappedMidi(beats, down, 480, 60_000, "x");
        var grid = TempoGrid.FromTempoMap(file.GetTempoMap(), 60_000);

        // every detected beat sits on a quarter of the grid
        foreach (var b in beats)
            Assert.Equal(Math.Round(grid.MsToQuarters(b)), grid.MsToQuarters(b), 3);
        // and every downbeat on a bar line
        var bars = grid.Lines(0, beats[^1] + 1, 4).Where(l => l.IsBar).Select(l => l.Ms).ToList();
        foreach (var d in down)
            Assert.Contains(bars, b => Math.Abs(b - d) < 1);
        // the bar of 3 got its own time signature
        Assert.Contains(file.GetTempoMap().GetTimeSignatureChanges(), c => c.Value.Numerator == 3);
    }

    [Fact]
    public void Beats_from_the_detector_are_read_and_a_typed_bpm_still_means_a_fixed_grid()
    {
        var json = """{"bpm": 120, "first_beat_ms": 500, "beats": 3, "alternatives": [], "engine": "beat_this", "beat_times": [0.5, 1.0, 1.5], "downbeat_times": [0.5]}""";
        var est = System.Text.Json.JsonSerializer.Deserialize<Services.VocalAi.TempoEstimate>(json)!;
        Assert.Equal("beat_this", est.Engine);
        Assert.Equal(3, est.BeatTimes.Count);
        Assert.Single(est.DownbeatTimes);

        var fixedFile = SongProject.BuildEmptyMidi(120, 480, 10_000, "x", 0);
        Assert.Single(fixedFile.GetTempoMap().GetTempoChanges().DefaultIfEmpty());
    }

    [Fact]
    public void Fretformer_notes_keep_their_time_and_our_own_notes_snap_to_the_grid()
    {
        var result = new Services.VocalAi.ChartAiResult
        {
            Guitar = new()
            {
                ["expert"] = [
                    new Services.VocalAi.ChartAiNote { StartMs = 1010, Lane = 0, Exact = true },
                    new Services.VocalAi.ChartAiNote { StartMs = 2010, Lane = 1 },
                ],
            },
        };
        var notes = Services.VocalAi.ChartAiImporter.Build(result, Models.InstrumentType.Guitar, TempoGrid.Fixed(120, 4, 10_000))[Models.Difficulty.Expert];
        Assert.Equal(1010, notes.Single(n => n.Lane == 0).StartMs, 3);     // exactly where Fretformer put it
        Assert.Equal(2000, notes.Single(n => n.Lane == 1).StartMs, 3);     // ours: onto the 1/32 grid
    }

    [Fact]
    public void Karaoke_notes_keep_their_time_on_a_beat_mapped_grid()
    {
        // what the karaoke converter does: an empty chart on the audio's beats, then the voice by time
        var beats = Enumerable.Range(0, 120).Select(i => 800 + i * (500 + 40 * Math.Sin(i / 9.0))).ToList();
        var down = beats.Where((_, i) => i % 4 == 0).ToList();
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mle_beatmap_" + Guid.NewGuid().ToString("N") + ".mid");
        SongProject.BuildBeatMappedMidi(beats, down, 480, 70_000, "x").Write(path, true);
        try
        {
            var times = new[] { 1234.5, 5021.0, 17777.7, 33333.3, 51000.9 };
            var service = new MidiLyricService();
            service.Load(path);
            service.ApplyVocals(times.Select((t, i) => new Models.VocalNote { StartMs = t, EndMs = t + 300, MidiPitch = 60 + i, Text = "la" }).ToList());
            service.Write(path);
            var again = new MidiLyricService();
            again.Load(path);
            var notes = again.GetAllVoiceVocalNotes().OrderBy(n => n.StartMs).ToList();
            Assert.Equal(times.Length, notes.Count);
            for (int i = 0; i < times.Length; i++)
                Assert.InRange(notes[i].StartMs - times[i], -1.1, 1.1);   // within a tick (≈ 1 ms here), as on any grid
        }
        finally { System.IO.File.Delete(path); }
    }
}
