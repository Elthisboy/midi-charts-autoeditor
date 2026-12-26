using System.IO;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;
using Note = Melanchall.DryWetMidi.Interaction.Note;

namespace MidiLyricEditor.Tests;

public class ChartToMidiTests
{
    private const string Sample = """
        [Song]
        {
          Name = "Test"
          Offset = 0
          Resolution = 192
        }
        [SyncTrack]
        {
          0 = TS 4
          0 = B 120000
          768 = B 100000
          1536 = TS 3 3
        }
        [Events]
        {
          0 = E "section intro"
          192 = E "phrase_start"
          192 = E "lyric Ho-"
          288 = E "lyric la"
          384 = E "phrase_end"
          480 = E "phrase_start"
          480 = E "lyric mun-"
          576 = E "lyric do"
          672 = E "phrase_end"
        }
        [ExpertSingle]
        {
          0 = N 0 0
          48 = N 1 0
          96 = N 1 0
          96 = N 5 0
          192 = N 2 96
          192 = N 3 96
          384 = N 7 0
          480 = N 4 0
          480 = N 6 0
          480 = S 2 192
          480 = E solo
          768 = E soloend
        }
        [HardSingle]
        {
          0 = N 0 0
          192 = N 2 0
        }
        [ExpertDrums]
        {
          0 = N 0 0
          0 = N 32 0
          96 = N 2 0
          96 = N 66 0
          192 = N 3 0
          288 = N 4 0
          288 = N 37 0
          384 = S 64 96
        }
        [ExpertGHLGuitar]
        {
          0 = N 0 0
        }
        """;

    private static (MidiFile File, ChartToMidi.Report Report) Build()
    {
        var chart = ChartFile.Parse(Sample);
        var report = new ChartToMidi.Report();
        return (ChartToMidi.Build(chart, report), report);
    }

    private static TrackChunk Chunk(MidiFile f, string track) =>
        f.GetTrackChunks().First(c => c.Events.OfType<SequenceTrackNameEvent>().Any(e => e.Text == track));

    private static List<Note> Notes(MidiFile f, string track) => Chunk(f, track).GetNotes().ToList();

    [Fact]
    public void Chart_is_parsed()
    {
        var chart = ChartFile.Parse(Sample);
        Assert.Equal(192, chart.Resolution);
        Assert.Equal(2, chart.Tempos.Count);
        Assert.Equal(2, chart.TimeSignatures.Count);
        Assert.Equal(4, chart.LyricSyllables.Count);
        Assert.Equal(["Hola", "mundo"], chart.LyricLines);
        Assert.Equal(0.5, chart.TickToSeconds(192), 6);               // 120 BPM: 192 ticks = 0.5 s
        Assert.Equal(2.0 + 0.6, chart.TickToSeconds(768 + 192), 6);   // then 100 BPM
        Assert.Equal(4, chart.Tracks.Count);
    }

    [Fact]
    public void Tempo_map_events_and_lyrics_are_written()
    {
        var (f, report) = Build();
        Assert.Equal(192, ((TicksPerQuarterNoteTimeDivision)f.TimeDivision).TicksPerQuarterNote);
        var map = f.GetTempoMap();
        Assert.Equal(120, map.GetTempoAtTime(new MidiTimeSpan(0)).BeatsPerMinute, 3);
        Assert.Equal(100, map.GetTempoAtTime(new MidiTimeSpan(768)).BeatsPerMinute, 3);
        var ts = f.GetTempoMap().GetTimeSignatureChanges().ToList();
        Assert.Contains(ts, t => t.Value.Numerator == 3 && t.Value.Denominator == 8);

        var texts = Chunk(f, "EVENTS").Events.OfType<TextEvent>().Select(e => e.Text).ToList();
        Assert.Contains("[section intro]", texts);
        Assert.Contains("[lyric Ho-]", texts);
        Assert.Contains("[phrase_start]", texts);
        Assert.Equal(4, report.LyricCount);
        Assert.Contains("GHLGuitar", report.Skipped);
        Assert.Equal(["PART GUITAR", "PART DRUMS"], report.Tracks);
    }

    [Fact]
    public void Guitar_notes_markers_and_specials_follow_rock_band_conventions()
    {
        var (f, _) = Build();
        var g = Notes(f, "PART GUITAR");
        Assert.Contains(g, n => n.NoteNumber == 96 && n.Time == 0);
        Assert.Contains(g, n => n.NoteNumber == 97 && n.Time == 48);
        Assert.Contains(g, n => n.NoteNumber == 101 && n.Time == 48);        // natural HOPO made explicit
        Assert.Contains(g, n => n.NoteNumber == 101 && n.Time == 96);        // same fret = strum by nature, flipped by N 5
        Assert.DoesNotContain(g, n => n.NoteNumber == 102 && n.Time == 48);
        Assert.Contains(g, n => n.NoteNumber == 98 && n.Time == 192 && n.Length == 96);   // sustained chord
        Assert.Contains(g, n => n.NoteNumber == 99 && n.Time == 192 && n.Length == 96);
        Assert.DoesNotContain(g, n => (n.NoteNumber == 101 || n.NoteNumber == 102) && n.Time == 192);
        Assert.Contains(g, n => n.NoteNumber == 95 && n.Time == 384);        // open note
        Assert.Contains("[ENHANCED_OPENS]", Chunk(f, "PART GUITAR").Events.OfType<TextEvent>().Select(e => e.Text));
        Assert.Contains(g, n => n.NoteNumber == 104 && n.Time == 480);       // tap
        Assert.Contains(g, n => n.NoteNumber == 116 && n.Time == 480 && n.Length == 192);   // star power
        Assert.Contains(g, n => n.NoteNumber == 103 && n.Time == 480 && n.Length == 288);   // solo
        Assert.Contains(g, n => n.NoteNumber == 84 && n.Time == 0);          // Hard on the same track
        Assert.Contains(g, n => n.NoteNumber == 86 && n.Time == 192);
        Assert.All(g.Where(n => n.NoteNumber >= 96 && n.NoteNumber <= 100 && n.Time != 192), n => Assert.True(n.Length <= 24));
    }

    [Fact]
    public void Drums_get_tom_markers_kick2x_dynamics_and_fills()
    {
        var (f, _) = Build();
        var d = Notes(f, "PART DRUMS");
        var dump = string.Join(" ", d.Select(n => $"{n.Time}:{n.NoteNumber}v{n.Velocity}"));
        Assert.True(d.Any(n => n.NoteNumber == 96 && n.Time == 0), dump);   // kick
        Assert.Contains(d, n => n.NoteNumber == 95 && n.Time == 0);          // 2x kick
        Assert.Contains(d, n => n.NoteNumber == 98 && n.Time == 96);         // yellow cymbal → no tom marker
        Assert.DoesNotContain(d, n => n.NoteNumber == 110 && n.Time == 96);
        Assert.Contains(d, n => n.NoteNumber == 99 && n.Time == 192);        // blue tom → marker 111
        Assert.Contains(d, n => n.NoteNumber == 111 && n.Time == 192);
        Assert.Contains(d, n => n.NoteNumber == 100 && n.Time == 288 && n.Velocity == 127);   // accented green tom
        Assert.Contains(d, n => n.NoteNumber == 112 && n.Time == 288);
        for (int k = 120; k <= 124; k++) Assert.Contains(d, n => n.NoteNumber == k && n.Time == 384 && n.Length == 96);
        Assert.Contains("[ENABLE_CHART_DYNAMICS]", Chunk(f, "PART DRUMS").Events.OfType<TextEvent>().Select(e => e.Text));
    }

    [Fact]
    public void Converted_file_loads_through_the_app_services()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_chart_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var chartPath = Path.Combine(dir, "notes.chart");
            File.WriteAllText(chartPath, Sample);
            var midi = ChartToMidi.EnsureMidiFor(chartPath, out var report);
            Assert.Equal(Path.Combine(dir, "notes.mid"), midi);
            Assert.NotNull(report);
            ChartToMidi.EnsureMidiFor(chartPath, out var again);
            Assert.Null(again);                                    // an existing notes.mid is never overwritten

            var svc = new MidiLyricService();
            svc.Load(midi!);
            Assert.True(svc.IsLoaded);
            var tracks = new List<InstrumentTrack> { new(InstrumentType.Guitar), new(InstrumentType.Drums) };
            InstrumentMidiParser.PopulateTracks(svc.File!, tracks);
            Assert.Equal(6, tracks[0].NotesByDifficulty[Difficulty.Expert].Count);
            Assert.Equal(4, tracks[1].NotesByDifficulty[Difficulty.Expert].Count);
        }
        finally { Directory.Delete(dir, true); }
    }
}
