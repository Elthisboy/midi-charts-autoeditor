using System.IO;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;
using Xunit.Abstractions;

namespace MidiLyricEditor.Tests;

/// <summary>
/// Loads real Clone Hero charts, saves them through the editor's write path without
/// making any edit, and checks that every note and lyric of every track survived.
/// </summary>
public class RoundTripTests(ITestOutputHelper output)
{
    private static readonly string SongsRoot = TestLibrary.Root;

    public static IEnumerable<object[]> SampleSongs()
    {
        if (!Directory.Exists(SongsRoot)) yield break;
        foreach (var dir in Directory.GetDirectories(SongsRoot).OrderBy(d => d).Take(40))
        {
            var mid = Path.Combine(dir, "notes.mid");
            if (File.Exists(mid)) yield return [mid];
        }
    }

    private record TrackSig(string Name, List<(long t, long e, int p)> Notes, List<(long t, string s)> Texts);

    private static List<TrackSig> Signature(string path)
    {
        var midi = MidiFile.Read(path, new ReadingSettings
        {
            TextEncoding = System.Text.Encoding.Latin1,
            InvalidChunkSizePolicy = InvalidChunkSizePolicy.Ignore,
            NotEnoughBytesPolicy = NotEnoughBytesPolicy.Ignore,
            InvalidChannelEventParameterValuePolicy = InvalidChannelEventParameterValuePolicy.SnapToLimits,
            InvalidMetaEventParameterValuePolicy = InvalidMetaEventParameterValuePolicy.SnapToLimits,
        });
        var result = new List<TrackSig>();
        foreach (var chunk in midi.GetTrackChunks())
        {
            var name = chunk.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text ?? "";
            var notes = chunk.GetNotes().Select(n => (n.Time, n.EndTime, (int)n.NoteNumber))
                             .OrderBy(x => x.Time).ThenBy(x => x.Item3).ToList();
            long abs = 0; var texts = new List<(long, string)>();
            foreach (var e in chunk.Events)
            {
                abs += e.DeltaTime;
                if (e is BaseTextEvent t && e.EventType is MidiEventType.Lyric or MidiEventType.Text)
                    texts.Add((abs, t.Text));
            }
            result.Add(new TrackSig(name, notes, texts.OrderBy(x => x.Item1).ThenBy(x => x.Item2).ToList()));
        }
        return result;
    }

    [Theory]
    [MemberData(nameof(SampleSongs))]
    public void Unchanged_save_preserves_every_track(string midPath)
    {
        var service = new MidiLyricService();
        service.Load(midPath);

        var notes  = service.GetAllVoiceVocalNotes();
        var tracks = new[] { InstrumentType.Guitar, InstrumentType.Bass, InstrumentType.Drums, InstrumentType.Keys }
                     .Select(i => new InstrumentTrack(i)).ToList();
        InstrumentMidiParser.PopulateTracks(service.File!, tracks);

        service.ApplyVocals(notes);
        InstrumentMidiParser.ApplyTracks(service.File!, tracks);

        var outPath = Path.Combine(Path.GetTempPath(), "mle_roundtrip_" + Guid.NewGuid().ToString("N") + ".mid");
        service.Write(outPath);

        var before = Signature(midPath);
        var after  = Signature(outPath);
        File.Delete(outPath);

        Assert.Equal(before.Count, after.Count);
        foreach (var (b, a) in before.Zip(after))
        {
            Assert.Equal(b.Name, a.Name);
            output.WriteLine($"{Path.GetFileName(Path.GetDirectoryName(midPath))} / {b.Name}: {b.Notes.Count} notes, {b.Texts.Count} texts");
            Assert.True(b.Notes.SequenceEqual(a.Notes), $"Notes differ in track '{b.Name}' ({b.Notes.Count} vs {a.Notes.Count})");

            // Lyrics: after the round trip, a lyric sits exactly on its note — compare the set
            // of (tick, text) for non-marker events.
            var bt = b.Texts.Where(x => !x.s.StartsWith('[')).ToList();
            var at = a.Texts.Where(x => !x.s.StartsWith('[')).ToList();
            Assert.True(bt.SequenceEqual(at), $"Lyrics differ in track '{b.Name}' ({bt.Count} vs {at.Count})");
        }
    }

    [Fact]
    public void Editing_a_lyric_time_moves_its_note()
    {
        var mid = SampleSongs().Select(o => (string)o[0]).FirstOrDefault(p =>
        {
            var s = new MidiLyricService(); s.Load(p);
            return s.GetAllVoiceVocalNotes().Count > 10;
        });
        if (mid is null) return;

        var service = new MidiLyricService();
        service.Load(mid);
        var notes = service.GetAllVoiceVocalNotes();
        var target = notes[5];
        double dur = target.EndMs - target.StartMs;
        target.StartMs += 123; target.EndMs = target.StartMs + dur; target.Text = "cambiado";

        service.ApplyVocals(notes);
        var outPath = Path.Combine(Path.GetTempPath(), "mle_edit_" + Guid.NewGuid().ToString("N") + ".mid");
        service.Write(outPath);

        var reload = new MidiLyricService();
        reload.Load(outPath);
        var again = reload.GetAllVoiceVocalNotes().Where(n => n.Voice == target.Voice).OrderBy(n => n.StartMs).ToList();
        File.Delete(outPath);

        var found = again.Single(n => n.Text == "cambiado");
        Assert.InRange(found.StartMs, target.StartMs - 3, target.StartMs + 3);
        Assert.InRange(found.EndMs - found.StartMs, dur - 3, dur + 3);
        Assert.Equal(target.MidiPitch, found.MidiPitch);
    }
}

public class InstrumentEditTests
{
    [Fact]
    public void Moving_a_guitar_note_and_forcing_hopo_is_written()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault(p =>
        {
            var t = new InstrumentTrack(InstrumentType.Guitar);
            InstrumentMidiParser.PopulateTracks(p, [t]);
            return t.NotesByDifficulty[Difficulty.Expert].Count > 20;
        });
        if (mid is null) return;

        var service = new MidiLyricService();
        service.Load(mid);
        var track = new InstrumentTrack(InstrumentType.Guitar);
        InstrumentMidiParser.PopulateTracks(service.File!, [track]);

        var expert = track.NotesByDifficulty[Difficulty.Expert];
        var moved = expert[10];
        double newStart = moved.StartMs + 37.0;
        moved.StartMs = newStart;
        var hopo = expert[11];
        hopo.IsHopo = !hopo.IsHopo;
        int before = expert.Count;

        InstrumentMidiParser.ApplyTracks(service.File!, [track]);
        var outPath = Path.Combine(Path.GetTempPath(), "mle_inst_" + Guid.NewGuid().ToString("N") + ".mid");
        service.Write(outPath);

        var again = new InstrumentTrack(InstrumentType.Guitar);
        InstrumentMidiParser.PopulateTracks(outPath, [again]);
        File.Delete(outPath);

        var reloaded = again.NotesByDifficulty[Difficulty.Expert];
        Assert.Equal(before, reloaded.Count);
        Assert.Contains(reloaded, n => Math.Abs(n.StartMs - newStart) < 2 && n.Lane == moved.Lane);
        var h = reloaded.Single(n => Math.Abs(n.StartMs - hopo.StartMs) < 0.01 && n.Lane == hopo.Lane);
        Assert.Equal(hopo.IsHopo, h.IsHopo);
    }
}
