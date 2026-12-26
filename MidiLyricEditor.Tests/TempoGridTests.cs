using System.IO;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

public class TempoGridTests
{
    [Fact]
    public void Fixed_grid_snaps_to_sixteenths()
    {
        var g = TempoGrid.Fixed(120, 4, 60_000);       // quarter = 500 ms, 1/16 = 125 ms
        Assert.Equal(125, g.Snap(130, 16), 3);
        Assert.Equal(250, g.Snap(190, 16), 3);
        Assert.Equal(500, g.Step(400, 4, +1), 3);
        Assert.Equal(0,   g.Step(400, 4, -1), 3);
        Assert.Equal("2.1", g.Label(2000));
        var lines = g.Lines(0, 2000, 4).ToList();
        Assert.Equal(2, lines.Count(l => l.IsBar));      // bars at 0 and 2000
        Assert.Equal(5, lines.Count(l => l.IsBeat));
    }

    [Fact]
    public void Real_song_grid_matches_tempo_map()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var midi = MidiFile.Read(mid);
        var map = midi.GetTempoMap();
        var g = TempoGrid.FromTempoMap(map, 300_000);

        // Every bar line reported by the grid must sit on a bar boundary of the tempo map.
        foreach (var line in g.Lines(0, 120_000, 4).Where(l => l.IsBar).Take(40))
        {
            var bb = TimeConverter.ConvertTo<BarBeatTicksTimeSpan>(
                TimeConverter.ConvertFrom(new MetricTimeSpan((long)Math.Round(line.Ms * 1000)), map), map);
            Assert.True(bb.Beats == 0 && bb.Ticks <= 2, $"bar {line.BarNumber} at {line.Ms:F1} ms → {bb}");
        }
        // Round trip
        Assert.Equal(12345.0, g.QuartersToMs(g.MsToQuarters(12345.0)), 3);
    }
}
