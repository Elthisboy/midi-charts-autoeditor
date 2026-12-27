using System.IO;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Services;
using NAudio.Wave;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>Comparing two recordings from beginning to end, and replacing the audio without losing the sync.</summary>
public class RecordingMatchTests
{
    /// <summary>Loudness of a made-up song: a level that changes every 100–400 ms, read at any speed.</summary>
    private static float[] Song(double seconds, int seed = 7, double speed = 1, double leadMs = 0, (double From, double To)? cut = null)
    {
        var r = new Random(seed);
        var levels = new List<(double At, float Level)>();
        for (double t = 0; t < seconds * 1000; t += 100 + r.Next(300)) levels.Add((t, (float)r.NextDouble()));
        double kept = seconds * 1000 - (cut is { } c0 ? c0.To - c0.From : 0);
        var env = new float[(int)((leadMs + kept * speed) / AudioAlign.StepMs)];
        int k = 0;
        for (int i = 0; i < env.Length; i++)
        {
            double t = (i * (double)AudioAlign.StepMs - leadMs) / speed;
            if (t < 0) continue;
            if (cut is { } c && t >= c.From) t += c.To - c.From;
            while (k + 1 < levels.Count && levels[k + 1].At <= t) k++;
            env[i] = levels[k].Level;
        }
        return env;
    }

    [Theory]
    [InlineData(1.0, 1234)]
    [InlineData(1.0003, 500)]          // 54 ms by the end of three minutes
    [InlineData(0.999, 800)]
    [InlineData(1.0417, 800)]          // 25 → 24 frames per second
    [InlineData(1.0, -45000)]          // the intro is missing
    public void Offset_and_speed_are_found_for_the_whole_song(double speed, double offsetMs)
    {
        var a = Song(180);
        var b = Song(180, speed: speed, leadMs: offsetMs);
        var m = RecordingMatch.Compare(a, b);
        Assert.Equal(RecordingKind.Same, m.Kind);
        foreach (var t in new[] { 50_000.0, 100_000, 175_000 })
            Assert.InRange(m.At(t) - (offsetMs + speed * t), -8, 8);
    }

    [Fact]
    public void A_cut_in_the_middle_is_seen_and_says_where()
    {
        var m = RecordingMatch.Compare(Song(180), Song(180, cut: (70_000, 82_000)));
        Assert.Equal(RecordingKind.Edited, m.Kind);
        Assert.Equal(2, m.Sections.Count);
        Assert.InRange(m.Sections[0].LagMs, -30, 30);
        Assert.InRange(m.Sections[1].LagMs, -12_030, -11_970);
    }

    [Fact]
    public void Another_song_is_never_trusted()
    {
        Assert.Equal(RecordingKind.Different, RecordingMatch.Compare(Song(180), Song(170, seed: 99)).Kind);
        var align = AudioAlign.Estimate(Song(180), Song(170, seed: 99));
        Assert.False(align.Trusted);
        Assert.True(align.Confidence < 0.2);
    }

    // ── replacing the audio ───────────────────────────────────────────

    private const int Rate = 8000;

    private static string Wav(string path, double seconds, int seed = 7, double speed = 1, double leadMs = 0)
    {
        var env = Song(seconds, seed, speed, leadMs);
        using var w = new WaveFileWriter(path, new WaveFormat(Rate, 16, 1));
        int per = Rate * AudioAlign.StepMs / 1000;
        for (int i = 0; i < env.Length * per; i++) w.WriteSample((float)(0.8 * env[i / per] * Math.Sin(i * 0.5)));
        return path;
    }

    private static (string Dir, string Midi) Folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_match_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Wav(Path.Combine(dir, "song.wav"), 90);
        const int tpb = 480;
        var file = SongProject.BuildEmptyMidi(120, tpb, 90_000, "test");
        var track = file.GetTrackChunks().First(t => t.Events.OfType<SequenceTrackNameEvent>().Any(n => n.Text == "PART VOCALS"));
        for (int s = 0; s < 80; s++)                                    // one note a second from 5 s on
        {
            track.Events.Add(new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)100) { DeltaTime = s == 0 ? 5 * 2 * tpb : 2 * tpb - 120 });
            track.Events.Add(new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 120 });
        }
        var midi = Path.Combine(dir, "notes.mid");
        file.Write(midi, true);
        return (dir, midi);
    }

    private static List<double> Notes(string midi)
    {
        var f = MidiFile.Read(midi);
        var map = f.GetTempoMap();
        return f.GetNotes().Where(n => n.NoteNumber == 60).Select(n => MidiTime.TicksToMs(map, n.Time)).OrderBy(t => t).ToList();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_faster_recording_keeps_the_sync_from_beginning_to_end(bool moveChart)
    {
        var (dir, midi) = Folder();
        var other = Wav(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav"), 90, speed: 0.995, leadMs: 700);
        long bytes = new FileInfo(other).Length;
        var align = AudioAlign.Estimate([Path.Combine(dir, "song.wav")], other);
        Assert.True(align.Trusted);

        var report = await SongAudioEditor.ReplaceAudioAsync(new ReplaceAudioOptions
        { Folder = dir, MidiPath = midi, NewAudio = other, OffsetMs = Math.Round(align.OffsetMs), MoveChart = moveChart, Speed = align.SpeedFix, Lossless = true });

        Assert.NotNull(report.Sync);
        Assert.InRange(report.Sync!.Worst, 0, 12);
        var notes = Notes(midi);
        Assert.Equal(80, notes.Count);
        for (int s = 0; s < 80; s++)
        {
            double old = 5000 + 1000 * s, want = moveChart ? 700 + 0.995 * old : old;
            Assert.InRange(notes[s] - want, -10, 10);
        }
        if (moveChart) Assert.Equal(bytes, new FileInfo(Path.Combine(dir, "song.wav")).Length);     // not re-encoded
    }

    [Theory]
    [InlineData(99, 0)]        // another song
    [InlineData(7, 400)]       // the right one, 400 ms off
    public async Task Nothing_changes_when_it_would_end_up_out_of_sync_unless_forced(int seed, double wrongMs)
    {
        var (dir, midi) = Folder();
        var other = Wav(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav"), 90, seed);
        var song = File.ReadAllBytes(Path.Combine(dir, "song.wav"));
        var chart = File.ReadAllBytes(midi);
        ReplaceAudioOptions Options(bool force) => new()
        { Folder = dir, MidiPath = midi, NewAudio = other, OffsetMs = wrongMs, MoveChart = true, Force = force };

        await Assert.ThrowsAsync<InvalidOperationException>(() => SongAudioEditor.ReplaceAudioAsync(Options(false)));
        Assert.Equal(song, File.ReadAllBytes(Path.Combine(dir, "song.wav")));
        Assert.Equal(chart, File.ReadAllBytes(midi));

        await SongAudioEditor.ReplaceAudioAsync(Options(true));
        Assert.Equal(new FileInfo(other).Length, new FileInfo(Path.Combine(dir, "song.wav")).Length);
    }

    [Fact]
    public async Task A_failure_while_writing_puts_the_old_audio_back()
    {
        var (dir, midi) = Folder();
        var other = Wav(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav"), 90, leadMs: 300);
        var song = File.ReadAllBytes(Path.Combine(dir, "song.wav"));
        // the chart can be read but not written: the last step fails after the audio was swapped
        using (var held = new FileStream(midi, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<Exception>(() => SongAudioEditor.ReplaceAudioAsync(new ReplaceAudioOptions
            { Folder = dir, MidiPath = midi, NewAudio = other, OffsetMs = 300, MoveChart = true }));
        Assert.Equal(song, File.ReadAllBytes(Path.Combine(dir, "song.wav")));
        Assert.Equal(5000, Notes(midi)[0], 1.0);
    }
}
