using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace MidiLyricEditor.Tests;

public class AudioTests(ITestOutputHelper o)
{
    [Fact]
    public void Secondary_playback_loads_all_stems()
    {
        var folder = RoundTripTests.SampleSongs().Select(x => Path.GetDirectoryName((string)x[0])!)
            .FirstOrDefault(d => StemNames.DiscoverStems(d).Count > 1);
        if (folder is null) return;
        var stems = StemNames.DiscoverStems(folder).ToArray();
        o.WriteLine(string.Join(", ", stems.Select(Path.GetFileName)));

        var audio = new AudioPlaybackService();
        var ex = Record.Exception(() => audio.LoadStems(stems));
        o.WriteLine(ex?.ToString() ?? "no exception");
        Assert.Null(ex);
        Assert.True(audio.IsLoaded);
        audio.Dispose();
    }
}

public class SecondaryPlaybackTests(ITestOutputHelper o)
{
    [Fact]
    public void Editor_playback_loads_while_main_audio_is_open()
    {
        var folder = RoundTripTests.SampleSongs().Select(x => Path.GetDirectoryName((string)x[0])!)
            .FirstOrDefault(d => StemNames.DiscoverStems(d).Count > 1);
        if (folder is null) return;

        Exception? err = null; bool loaded = false; string[] paths = [];
        var th = new Thread(() =>
        {
            try
            {
                var vm = new MainViewModel();
                vm.LoadFolder(folder);
                paths = vm.LoadedAudioPaths;
                var pb = new EditorPlaybackViewModel("midi");
                loaded = pb.LoadAudio(paths);
                pb.Dispose();
            }
            catch (Exception e) { err = e; }
        });
        th.SetApartmentState(ApartmentState.STA); th.Start(); th.Join();
        o.WriteLine($"paths={paths.Length} loaded={loaded} err={err}");
        Assert.Null(err);
        Assert.True(paths.Length > 1);
        Assert.True(loaded);
    }
}

/// <summary>The stems the chart generator separates (strum_*.wav) behave like the AI voices.</summary>
public class GeneratedStemTests
{
    [Fact]
    public void Generated_instrument_stems_are_ai_stems_with_their_own_label_and_waveform()
    {
        Assert.True(AudioMixer.IsAiStem("strum_drums"));
        Assert.True(AudioMixer.IsAiStem("lead"));
        Assert.False(AudioMixer.IsAiStem("drums"));
        Assert.Equal("Bajo (IA)", MixerChannel.StemLabel("strum_bass"));
        Assert.Equal("strum_keys", InstrumentAudio.AiStemName(InstrumentType.Keys));

        var dir = Path.Combine(Path.GetTempPath(), "mle_stems_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "strum_drums.wav"), [0]);
            File.WriteAllBytes(Path.Combine(dir, "strum_guitar.wav"), [0]);
            Assert.Equal(["strum_drums.wav", "strum_guitar.wav"],
                         InstrumentAudio.GeneratedStems(dir).Select(Path.GetFileName));

            // the song's own stem wins; without one the generated stem beats the whole mix
            string[] paths = [Path.Combine(dir, "song.ogg"), Path.Combine(dir, "drums.ogg"),
                              Path.Combine(dir, "strum_drums.wav"), Path.Combine(dir, "strum_guitar.wav")];
            Assert.Equal("drums.ogg",        Path.GetFileName(InstrumentAudio.WaveformPathFor(InstrumentType.Drums,  paths)));
            Assert.Equal("strum_guitar.wav", Path.GetFileName(InstrumentAudio.WaveformPathFor(InstrumentType.Guitar, paths)));
            Assert.Equal("song.ogg",         Path.GetFileName(InstrumentAudio.WaveformPathFor(InstrumentType.Keys,   paths)));
        }
        finally { Directory.Delete(dir, true); }
    }
}
