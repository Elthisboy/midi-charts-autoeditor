using System.IO;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;
using Note = Melanchall.DryWetMidi.Interaction.Note;

namespace MidiLyricEditor.Tests;

public class VocalMidiImporterTests
{
    /// <summary>A 100 BPM file (480 PPQ) with four quarter notes from bar 2 and a lyric on the first.</summary>
    private static string WriteMelody(bool withTempo)
    {
        var path = Path.Combine(Path.GetTempPath(), "mle_imp_" + Guid.NewGuid().ToString("N") + ".mid");
        var chunk = new TrackChunk(new SequenceTrackNameEvent("Melody"));
        if (withTempo) chunk.Events.Add(new SetTempoEvent(600_000));   // 100 BPM
        using (var mgr = chunk.ManageNotes())
        {
            for (int i = 0; i < 4; i++)
                mgr.Objects.Add(new Note((SevenBitNumber)(60 + i), 240, 1920 + i * 480));
        }
        // lyric at the first note
        var lyric = new LyricEvent("la") { DeltaTime = 0 };
        var evs = chunk.Events.ToList();
        long abs = 0; int insertAt = evs.Count;
        for (int i = 0; i < evs.Count; i++)
        {
            abs += evs[i].DeltaTime;
            if (evs[i] is NoteOnEvent && abs == 1920) { insertAt = i; break; }
        }
        evs.Insert(insertAt, lyric);
        // fix deltas: the lyric takes the note-on's delta, the note-on gets 0
        lyric.DeltaTime = evs[insertAt + 1].DeltaTime; evs[insertAt + 1].DeltaTime = 0;
        var fixedChunk = new TrackChunk(evs);
        var file = new MidiFile(fixedChunk) { TimeDivision = new TicksPerQuarterNoteTimeDivision(480) };
        // SingleTrack keeps the lyric and the notes in one chunk, like a DAW export does
        file.Write(path, format: MidiFileFormat.SingleTrack);
        return path;
    }

    [Fact]
    public void Absolute_timing_uses_the_files_own_tempo()
    {
        var path = WriteMelody(withTempo: true);
        try
        {
            var imp = new VocalMidiImporter(path);
            Assert.Single(imp.Tracks);
            Assert.True(imp.HasOwnTempo);
            Assert.Equal(1, imp.Tracks[0].LyricCount);
            var notes = imp.GetNotes(0, VoiceId.Harmony1, null, 0, importLyrics: true, fitToRange: true);
            Assert.Equal(4, notes.Count);
            Assert.Equal(2400, notes[0].StartMs, 1);          // 4 quarters at 100 BPM = 2.4 s
            Assert.Equal(2700, notes[0].EndMs, 1);           // 240 ticks = half a quarter = 300 ms
            Assert.Equal("la", notes[0].Text);
            Assert.Equal("", notes[1].Text);
            Assert.All(notes, n => Assert.Equal(VoiceId.Harmony1, n.Voice));

            var shifted = imp.GetNotes(0, VoiceId.Main, null, -500, false, true);
            Assert.Equal(1900, shifted[0].StartMs, 1);
            Assert.Equal("", shifted[0].Text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Song_grid_timing_rereads_ticks_with_the_song_tempo()
    {
        var path = WriteMelody(withTempo: false);
        try
        {
            var imp = new VocalMidiImporter(path);
            Assert.False(imp.HasOwnTempo);
            // song at 120 BPM, 960 PPQ → the ticks are scaled ×2 and read at 120 BPM
            var songMap = TempoMap.Create(new TicksPerQuarterNoteTimeDivision(960), Tempo.FromBeatsPerMinute(120));
            var notes = imp.GetNotes(0, VoiceId.Main, songMap, 0, false, true);
            Assert.Equal(2000, notes[0].StartMs, 1);          // 4 quarters at 120 BPM
            Assert.Equal(2250, notes[0].EndMs, 1);           // half a quarter at 120 BPM
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Out_of_range_pitches_are_moved_by_octaves()
    {
        var path = Path.Combine(Path.GetTempPath(), "mle_imp_" + Guid.NewGuid().ToString("N") + ".mid");
        var chunk = new TrackChunk();
        using (var mgr = chunk.ManageNotes())
        {
            mgr.Objects.Add(new Note((SevenBitNumber)24, 480, 0));     // C1 → C2
            mgr.Objects.Add(new Note((SevenBitNumber)96, 480, 480));   // C7 → C6
        }
        new MidiFile(chunk).Write(path);
        try
        {
            var notes = new VocalMidiImporter(path).GetNotes(0, VoiceId.Main, null, 0, false, true);
            Assert.Equal(36, notes[0].MidiPitch);
            Assert.Equal(84, notes[1].MidiPitch);
        }
        finally { File.Delete(path); }
    }
}

public class VocalSyncTests
{
    [Fact]
    public void Offset_is_recovered_from_a_synthetic_envelope()
    {
        // notes every second, 400 ms long; the "audio" has energy exactly 300 ms later
        var notes = Enumerable.Range(0, 12).Select(i => new VocalNote { StartMs = 2000 + i * 1000, EndMs = 2400 + i * 1000 }).ToList();
        const int shift = 300;
        var env = new float[(int)(20000 / VocalSync.StepMs)];
        foreach (var n in notes)
        {
            int a = (int)((n.StartMs + shift) / VocalSync.StepMs), b = (int)((n.EndMs + shift) / VocalSync.StepMs);
            for (int i = a; i < b && i < env.Length; i++) env[i] = 1f;
        }
        var (off, conf) = VocalSync.EstimateOffset(env, notes, 3000);
        Assert.InRange(off, shift - 15, shift + 15);
        Assert.True(conf > 0.3, $"confidence {conf}");
    }
}

[Collection("AppSettings")]   // the mixer is one for the whole program: not while other tests load songs
public class AudioMixerTests
{
    [Fact]
    public void Solo_and_mute_and_fader_combine()
    {
        AudioMixer.Configure(["song", "vocals", "guitar"]);
        Assert.Equal(3, AudioMixer.Channels.Count);
        Assert.Equal("Voz", AudioMixer.Find("vocals")!.Label);
        Assert.Equal(1f, AudioMixer.GainFor("song"));

        AudioMixer.Find("vocals")!.IsSolo = true;
        Assert.Equal(0f, AudioMixer.GainFor("song"));
        Assert.Equal(1f, AudioMixer.GainFor("vocals"));
        Assert.True(AudioMixer.Find("song")!.IsDimmedBySolo);

        AudioMixer.Find("vocals")!.Volume = 0.5f;
        Assert.Equal(0.25f, AudioMixer.GainFor("vocals"));
        AudioMixer.Find("vocals")!.IsMuted = true;
        Assert.Equal(0f, AudioMixer.GainFor("vocals"));

        // reconfiguring with the same stems keeps settings; dropping one removes it
        AudioMixer.Configure(["song", "vocals"]);
        Assert.Equal(2, AudioMixer.Channels.Count);
        Assert.True(AudioMixer.Find("vocals")!.IsMuted);
        Assert.Null(AudioMixer.Find("guitar"));

        AudioMixer.ResetAll();
        Assert.Equal(1f, AudioMixer.GainFor("vocals"));
        Assert.False(AudioMixer.AnySolo);
    }
}

public class ImportIntoSongTests
{
    internal static T Sta<T>(Func<T> f)
    {
        T result = default!; Exception? err = null;
        var th = new Thread(() => { try { result = f(); } catch (Exception e) { err = e; } });
        th.SetApartmentState(ApartmentState.STA); th.Start(); th.Join();
        if (err != null) throw new Exception(err.ToString(), err);
        return result;
    }

    [Fact]
    public void Imported_voice_gets_phrases_can_be_shifted_and_round_trips()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_imp_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        try
        {
            var expected = Sta(() =>
            {
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                var notes = Enumerable.Range(0, 6).Select(i => new VocalNote { StartMs = 10000 + i * 500, EndMs = 10300 + i * 500, MidiPitch = 62 }).ToList();
                vm.ImportVocalNotes(notes, VoiceId.Harmony3, replace: true);
                Assert.Equal(6, vm.NotesOf(VoiceId.Harmony3).Count);
                Assert.NotEmpty(vm.PhrasesOf(VoiceId.Harmony3));
                Assert.True(vm.IsDirty);

                vm.ShiftVoice(VoiceId.Harmony3, -250);
                Assert.Equal(9750, vm.NotesOf(VoiceId.Harmony3)[0].StartMs, 1);
                Assert.True(vm.PhrasesOf(VoiceId.Harmony3)[0].StartMs <= 9750);
                vm.UndoCommand.Execute(null);
                Assert.Equal(10000, vm.NotesOf(VoiceId.Harmony3)[0].StartMs, 1);
                vm.RedoCommand.Execute(null);
                vm.SaveTo(null);
                return vm.NotesOf(VoiceId.Harmony3).Select(n => n.StartMs).ToList();
            });
            var reload = new MidiLyricService();
            reload.Load(work);
            var h3 = reload.GetAllVoiceVocalNotes().Where(n => n.Voice == VoiceId.Harmony3).OrderBy(n => n.StartMs).ToList();
            Assert.Equal(6, h3.Count);
            for (int i = 0; i < 6; i++) Assert.InRange(h3[i].StartMs, expected[i] - 2, expected[i] + 2);   // ±1 tick
            Assert.Contains(reload.GetPhrases(), p => p.Voice == VoiceId.Harmony3 && p.StartMs <= h3[0].StartMs + 1);
        }
        finally
        {
            File.Delete(work);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }
}

public class StemMixerTests
{
    /// <summary>A stem of N constant samples that can be rewound (like a seeked WaveStream).</summary>
    private sealed class FakeStem(int length, float value) : NAudio.Wave.ISampleProvider
    {
        public int Pos;
        public NAudio.Wave.WaveFormat WaveFormat { get; } = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, length - Pos);
            for (int i = 0; i < n; i++) buffer[offset + i] = value;
            Pos += n;
            return n;
        }
    }

    [Fact]
    public void Ended_stems_are_not_dropped_and_play_again_after_a_seek()
    {
        var shortStem = new FakeStem(100, 1f);
        var longStem  = new FakeStem(300, 0.5f);
        var mixer = new StemMixer([shortStem, longStem], shortStem.WaveFormat);
        var buf = new float[100];

        Assert.Equal(100, mixer.Read(buf, 0, 100)); Assert.Equal(1.5f, buf[0]);
        Assert.Equal(100, mixer.Read(buf, 0, 100)); Assert.Equal(0.5f, buf[0]);   // short stem ended → zero-padded
        Assert.Equal(100, mixer.Read(buf, 0, 100)); Assert.Equal(0.5f, buf[0]);
        Assert.Equal(0, mixer.Read(buf, 0, 100));                                  // everything ended → stream ends

        shortStem.Pos = 0; longStem.Pos = 0;                                       // seek back
        Assert.Equal(100, mixer.Read(buf, 0, 100)); Assert.Equal(1.5f, buf[0]);   // both audible again
    }
}
