using System.IO;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using NAudio.Wave;
using Xunit;
using Xunit.Abstractions;

namespace MidiLyricEditor.Tests;

/// <summary>Instruments from another chart, moved to this song's time.</summary>
public class PartImportTests(ITestOutputHelper o)
{
    private static MidiFile Empty(double bpm, int tpq, double lengthMs = 60_000) => SongProject.BuildEmptyMidi(bpm, tpq, (long)lengthMs, "x");

    /// <summary>A source chart: drums with a tom, a forced-HOPO guitar, star power, and a text event in PART DRUMS.</summary>
    private static MidiFile Source(double bpm, int tpq, double shiftMs)
    {
        var file = Empty(bpm, tpq);
        var drums = new InstrumentTrack(InstrumentType.Drums);
        var guitar = new InstrumentTrack(InstrumentType.Guitar);
        for (int i = 0; i < 40; i++)
        {
            double t = 4000 + i * 250 + shiftMs;
            drums.NotesByDifficulty[Difficulty.Expert].Add(new InstrumentNote { StartMs = t, DurationMs = 60, Lane = i % 2 == 0 ? 0 : 3, IsTom = i % 2 == 1 });
            guitar.NotesByDifficulty[Difficulty.Expert].Add(new InstrumentNote { StartMs = t, DurationMs = i % 5 == 0 ? 800 : 60, Lane = i % 5, IsHopo = i % 3 == 1 });
        }
        drums.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = 6000 + shiftMs, EndMs = 8000 + shiftMs });
        InstrumentMidiParser.ApplyTracks(file, [drums, guitar]);
        var chunk = PartImporter.FindChunk(file, "PART DRUMS")!;
        chunk.Events.Insert(1, new TextEvent("[mix 3 drums0]"));
        return file;
    }

    private static List<InstrumentNote> Read(MidiFile file, InstrumentType inst)
    {
        var t = new InstrumentTrack(inst);
        InstrumentMidiParser.PopulateTracks(file, [t]);
        return t.NotesByDifficulty[Difficulty.Expert].OrderBy(n => n.StartMs).ThenBy(n => n.Lane).ToList();
    }

    [Fact]
    public void Same_tempo_map_and_same_audio_is_a_tick_for_tick_copy()
    {
        var source = Source(120, 480, 0);
        var target = Empty(120, 480);
        var report = PartImporter.Import(target, source, [InstrumentType.Drums, InstrumentType.Guitar], new PartTimeMap());
        Assert.True(report.TickExact);
        foreach (var name in new[] { "PART DRUMS", "PART GUITAR" })
        {
            var a = PartImporter.FindChunk(source, name)!.GetTimedEvents().Select(e => (e.Time, e.Event.ToString())).ToList();
            var b = PartImporter.FindChunk(target, name)!.GetTimedEvents().Select(e => (e.Time, e.Event.ToString())).ToList();
            Assert.Equal(a, b);
        }
    }

    [Fact]
    public void Another_tempo_map_keeps_every_note_where_it_sounds()
    {
        // the other chart at 97 BPM / 192 ticks, this one at 120 BPM / 480 ticks: same audio
        var source = Source(97, 192, 0);
        var target = Empty(120, 480);
        PartImporter.Import(target, source, [InstrumentType.Drums, InstrumentType.Guitar], new PartTimeMap(), snap: false);
        foreach (var inst in new[] { InstrumentType.Drums, InstrumentType.Guitar })
        {
            var a = Read(source, inst);
            var b = Read(target, inst);
            Assert.Equal(a.Count, b.Count);
            for (int i = 0; i < a.Count; i++)
            {
                Assert.InRange(b[i].StartMs - a[i].StartMs, -1.1, 1.1);            // one tick at most
                Assert.Equal(a[i].Lane, b[i].Lane);
                Assert.Equal(a[i].IsHopo, b[i].IsHopo);
                Assert.Equal(a[i].IsTom, b[i].IsTom);
                Assert.InRange(b[i].DurationMs - a[i].DurationMs, -2.5, 2.5);
            }
        }
        var before = new InstrumentTrack(InstrumentType.Drums);
        var after = new InstrumentTrack(InstrumentType.Drums);
        InstrumentMidiParser.PopulateTracks(source, [before]);
        InstrumentMidiParser.PopulateTracks(target, [after]);
        Assert.InRange(after.Phrases.Single().StartMs - before.Phrases.Single().StartMs, -1.1, 1.1);
        Assert.Contains(PartImporter.FindChunk(target, "PART DRUMS")!.Events.OfType<TextEvent>(), e => e.Text == "[mix 3 drums0]");
    }

    [Fact]
    public void Only_the_chosen_parts_change_and_notes_before_the_start_are_dropped()
    {
        var source = Source(120, 480, 0);
        var target = Source(120, 480, 333);                                   // has its own drums and guitar
        var guitarBefore = Read(target, InstrumentType.Guitar).Select(n => n.StartMs).ToList();
        var report = PartImporter.Import(target, source, [InstrumentType.Drums], new PartTimeMap(OffsetMs: 4500));
        Assert.Equal(guitarBefore, Read(target, InstrumentType.Guitar).Select(n => n.StartMs).ToList());
        var drums = Read(target, InstrumentType.Drums);
        Assert.True(report.Dropped > 0);                                    // 4000 − 4500 < 0
        Assert.All(drums, n => Assert.True(n.StartMs >= 0));
        Assert.Equal(40 - report.Dropped, drums.Count);
    }

    [Fact]
    public void The_part_name_stays_first_at_tick_zero_when_this_song_starts_later()
    {
        // YARG / Clone Hero skip a part whose name isn't at the very start (the bug that hid
        // the imported drums, bass and guitar of a song that only showed the vocals)
        var source = Source(120, 480, 0);
        var target = Empty(155, 480);
        PartImporter.Import(target, source, [InstrumentType.Drums, InstrumentType.Guitar], new PartTimeMap(OffsetMs: -3120));
        foreach (var name in new[] { "PART DRUMS", "PART GUITAR" })
        {
            var first = PartImporter.FindChunk(target, name)!.Events[0];
            Assert.IsType<SequenceTrackNameEvent>(first);
            Assert.Equal(0, first.DeltaTime);
        }
        Assert.Equal(40, Read(target, InstrumentType.Drums).Count);
    }

    [Fact]
    public void Saving_moves_a_misplaced_part_name_back_to_the_start_and_keeps_every_note_time()
    {
        var file = Source(120, 480, 0);
        var chunk = PartImporter.FindChunk(file, "PART DRUMS")!;
        var before = chunk.GetTimedEvents().Where(e => e.Event is not SequenceTrackNameEvent).Select(e => (e.Time, e.Event.ToString())).ToList();
        Misplace(chunk);
        Assert.IsNotType<SequenceTrackNameEvent>(chunk.Events[0]);

        MidiLyricService.PinTrackNames(file);

        Assert.IsType<SequenceTrackNameEvent>(chunk.Events[0]);
        Assert.Equal(0, chunk.Events[0].DeltaTime);
        Assert.Equal(before, chunk.GetTimedEvents().Where(e => e.Event is not SequenceTrackNameEvent).Select(e => (e.Time, e.Event.ToString())).ToList());

        // the instrument writer does the same when it rebuilds the track
        var shifted = Source(120, 480, 0);
        var c2 = PartImporter.FindChunk(shifted, "PART DRUMS")!;
        Misplace(c2);
        var drums = new InstrumentTrack(InstrumentType.Drums);
        InstrumentMidiParser.PopulateTracks(shifted, [drums]);
        drums.NotesByDifficulty[Difficulty.Expert][0].Lane = 2;
        InstrumentMidiParser.ApplyTracks(shifted, [drums]);
        Assert.IsType<SequenceTrackNameEvent>(c2.Events[0]);
        Assert.Equal(0, c2.Events[0].DeltaTime);
    }

    /// <summary>A track as 1.7.x wrote it: the name moved 3690 ticks in, with the first notes.</summary>
    private static void Misplace(TrackChunk chunk)
    {
        var timed = chunk.GetTimedEvents().Select(e => (Time: e.Event is SequenceTrackNameEvent ? 3690 : e.Time, e.Event)).ToList();
        chunk.Events.Clear();
        long prev = 0;
        foreach (var (t, e) in timed.OrderBy(x => x.Time))
        {
            e.DeltaTime = t - prev; prev = t; chunk.Events.Add(e);
        }
    }

    [Fact]
    public void A_zero_length_marker_kept_by_the_writer_keeps_its_on_before_its_off()
    {
        var file = Source(120, 480, 0);
        var chunk = PartImporter.FindChunk(file, "PART DRUMS")!;
        // a zero-length drum fill (as some .chart files have), at tick 9600
        var timed = chunk.GetTimedEvents().Select(e => (e.Time, e.Event)).ToList();
        for (int n = 120; n <= 124; n++)
        {
            timed.Add((9600, new NoteOnEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)n, (Melanchall.DryWetMidi.Common.SevenBitNumber)100)));
            timed.Add((9600, new NoteOffEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)n, (Melanchall.DryWetMidi.Common.SevenBitNumber)0)));
        }
        chunk.Events.Clear();
        long prev = 0;
        foreach (var (t, e) in timed.OrderBy(x => x.Time))
        {
            e.DeltaTime = t - prev; prev = t; chunk.Events.Add(e);
        }

        var drums = new InstrumentTrack(InstrumentType.Drums);
        InstrumentMidiParser.PopulateTracks(file, [drums]);
        drums.NotesByDifficulty[Difficulty.Expert][0].Lane = 2;     // rebuild the track, phrases untouched
        InstrumentMidiParser.ApplyTracks(file, [drums]);

        var fill = chunk.GetTimedEvents().Where(e => e.Event is NoteEvent ne && ne.NoteNumber == 120).ToList();
        Assert.Equal(2, fill.Count);
        Assert.IsType<NoteOnEvent>(fill[0].Event);
        Assert.IsType<NoteOffEvent>(fill[1].Event);
    }

    [Fact]
    public void Zero_length_fills_from_the_other_chart_are_left_out()
    {
        var source = Source(120, 480, 0);
        var chunk = PartImporter.FindChunk(source, "PART DRUMS")!;
        var timed = chunk.GetTimedEvents().Select(e => (e.Time, e.Event)).ToList();
        foreach (long at in new long[] { 9600, 12000 })
            for (int n = 120; n <= 124; n++)
            {
                timed.Add((at, new NoteOnEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)n, (Melanchall.DryWetMidi.Common.SevenBitNumber)100)));
                timed.Add((at, new NoteOffEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)n, (Melanchall.DryWetMidi.Common.SevenBitNumber)0)));
            }
        chunk.Events.Clear();
        long prev = 0;
        foreach (var (t, e) in timed.OrderBy(x => x.Time))
        {
            e.DeltaTime = t - prev; prev = t; chunk.Events.Add(e);
        }

        var target = Empty(155, 480);
        PartImporter.Import(target, source, [InstrumentType.Drums], new PartTimeMap(OffsetMs: -3120));
        var got = PartImporter.FindChunk(target, "PART DRUMS")!.Events.OfType<NoteEvent>().Where(e => e.NoteNumber >= 120).ToList();
        Assert.Empty(got);
        Assert.Equal(40, Read(target, InstrumentType.Drums).Count);
    }

    /// <summary>A loudness pattern a correlation can lock on (the same one as the replace-audio tests).</summary>
    private static string Bursts(string path, double seconds, double leadSilenceSeconds = 0)
    {
        const int rate = 44100;
        using var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, 2));
        for (int i = 0; i < (int)(leadSilenceSeconds * rate); i++) { writer.WriteSample(0); writer.WriteSample(0); }
        int slot = rate / 10;
        uint seed = 20261103;
        double phase = 0;
        for (int s = 0; s < (int)(seconds * 10); s++)
        {
            seed = seed * 1664525 + 1013904223;
            float amp = ((seed >> 16) & 3) switch { 0 => 0f, 1 => 0.15f, 2 => 0.45f, _ => 0.8f };
            double hz = 180 + ((seed >> 8) & 7) * 90;
            for (int i = 0; i < slot; i++)
            {
                phase += 2 * Math.PI * hz / rate;
                float v = amp * (float)Math.Sin(phase);
                writer.WriteSample(v);
                writer.WriteSample(v);
            }
        }
        return path;
    }

    [Fact]
    public void Other_audio_that_starts_later_is_found_and_the_notes_land_where_they_sound_here()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_parts_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var mine = Bursts(Path.Combine(dir, "mine.wav"), 20);
            var theirs = Bursts(Path.Combine(dir, "theirs.wav"), 20, leadSilenceSeconds: 1.234);
            var align = AudioAlign.Estimate(AudioAlign.Envelope([mine]), AudioAlign.Envelope([theirs]));
            o.WriteLine($"desfase detectado {align.OffsetMs} ms, confianza {align.Confidence:0.00}");
            Assert.InRange(align.OffsetMs, 1224, 1244);

            var source = Source(97, 192, shiftMs: 1234);                    // their chart follows their audio
            var target = Empty(120, 480);
            PartImporter.Import(target, source, [InstrumentType.Drums], new PartTimeMap(align.OffsetMs), snap: false);
            var expected = Read(Source(120, 480, 0), InstrumentType.Drums);   // where they sound in mine
            var got = Read(target, InstrumentType.Drums);
            Assert.Equal(expected.Count, got.Count);
            for (int i = 0; i < got.Count; i++)
                Assert.InRange(got[i].StartMs - expected[i].StartMs, -11, 11);   // the comparison works in 5 ms steps
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Real_charts_survive_being_moved_to_another_grid_and_back_to_this_time()
    {
        // every part of a few library charts, imported into an empty chart on a different grid
        if (Environment.GetEnvironmentVariable("MLE_FULL") != "1") return;
        var root = TestLibrary.Root;
        if (!Directory.Exists(root)) return;
        int songs = 0, notes = 0;
        double worst = 0;
        foreach (var mid in Directory.GetFiles(root, "notes.mid", SearchOption.AllDirectories).OrderBy(p => p).Take(40))
        {
            MidiFile source;
            try { source = PartImporter.LoadSource(mid); } catch { continue; }
            var parts = PartImporter.Summarize(source).Select(p => p.Instrument).ToList();
            if (parts.Count == 0) continue;
            var target = Empty(133.3, 480, 900_000);
            PartImporter.Import(target, source, parts, new PartTimeMap(), snap: false);
            foreach (var inst in parts)
            {
                var a = Read(source, inst);
                var b = Read(target, inst);
                Assert.Equal(a.Count, b.Count);
                for (int i = 0; i < a.Count; i++) worst = Math.Max(worst, Math.Abs(a[i].StartMs - b[i].StartMs));
                notes += a.Count;
            }
            songs++;
        }
        o.WriteLine($"{songs} charts, {notes} notas en Expert, mayor diferencia {worst:0.00} ms");
        Assert.True(worst <= 1.2);
    }

    [Fact]
    public void Only_the_chosen_difficulties_are_replaced_and_saved_where_they_sound()
    {
        // their chart: Expert + Hard; mine: Expert + Hard of my own, with star power
        var source = Source(97, 192, 0);
        var srcTrack = new InstrumentTrack(InstrumentType.Guitar);
        InstrumentMidiParser.PopulateTracks(source, [srcTrack]);
        foreach (var n in srcTrack.NotesByDifficulty[Difficulty.Expert].Where((_, i) => i % 2 == 0))
            srcTrack.NotesByDifficulty[Difficulty.Hard].Add(new InstrumentNote { StartMs = n.StartMs, DurationMs = n.DurationMs, Lane = n.Lane % 4, IsHopo = n.IsHopo });
        InstrumentMidiParser.ApplyTracks(source, [srcTrack]);

        var target = Source(120, 480, 77);
        var mine = new InstrumentTrack(InstrumentType.Guitar);
        InstrumentMidiParser.PopulateTracks(target, [mine]);
        foreach (var n in mine.NotesByDifficulty[Difficulty.Expert]) mine.NotesByDifficulty[Difficulty.Hard].Add(new InstrumentNote { StartMs = n.StartMs, DurationMs = 60, Lane = 0, IsHopo = true });
        mine.Phrases.Add(new InstrumentPhrase { Kind = PhraseKind.StarPower, StartMs = 9000, EndMs = 11000 });
        InstrumentMidiParser.ApplyTracks(target, [mine]);
        InstrumentMidiParser.PopulateTracks(target, [mine]);
        var expertBefore = mine.NotesByDifficulty[Difficulty.Expert].Select(n => (n.StartMs, n.Lane)).ToList();

        PartImporter.ImportDifficulties(target, source, mine, [Difficulty.Hard], new PartTimeMap(), snap: false);
        InstrumentMidiParser.ApplyTracks(target, [mine]);
        var again = new InstrumentTrack(InstrumentType.Guitar);
        InstrumentMidiParser.PopulateTracks(target, [again]);

        Assert.Equal(expertBefore, again.NotesByDifficulty[Difficulty.Expert].Select(n => (n.StartMs, n.Lane)).ToList());
        Assert.Contains(again.Phrases, p => p.Kind == PhraseKind.StarPower && Math.Abs(p.StartMs - 9000) < 2);
        var want = srcTrack.NotesByDifficulty[Difficulty.Hard].OrderBy(n => n.StartMs).ToList();
        var got = again.NotesByDifficulty[Difficulty.Hard].OrderBy(n => n.StartMs).ToList();
        Assert.Equal(want.Count, got.Count);
        for (int i = 0; i < got.Count; i++)
        {
            Assert.InRange(got[i].StartMs - want[i].StartMs, -1.1, 1.1);
            Assert.Equal(want[i].Lane, got[i].Lane);
            Assert.Equal(want[i].IsHopo, got[i].IsHopo);                  // my old Hard HOPOs are gone
        }
    }
}
