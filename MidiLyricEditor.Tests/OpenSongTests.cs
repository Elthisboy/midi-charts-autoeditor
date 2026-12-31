using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>Every way of opening a song brings its own audio, and never leaves the previous one's.</summary>
[Collection("AppSettings")]
public class OpenSongTests
{
    private static void Wav(string path, double seconds = 3)
    {
        using var w = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(8000, 16, 1));
        var data = new byte[(int)(16000 * seconds)];
        w.Write(data, 0, data.Length);
    }

    private static string Song(string root, string name, params string[] audio)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        foreach (var a in audio) Wav(Path.Combine(folder, a));
        return SongProject.Create(new SongProject.Options { Folder = folder, Title = name, Artist = "Banda", Bpm = 120 }).MidiPath;
    }

    /// <summary>A chart on its own, with no song.ini, and whatever files are around it.</summary>
    private static string Loose(string root, string name, string chart, params string[] audio)
    {
        var source = Song(root, name + "-origen");
        var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        foreach (var a in audio) Wav(Path.Combine(folder, a));
        var path = Path.Combine(folder, chart);
        File.Copy(source, path);
        return path;
    }

    private static void Run(Action<string, MainViewModel> test)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mle_open_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            ImportIntoSongTests.Sta(() =>
            {
                var vm = new MainViewModel { AskUnsavedChanges = () => throw new InvalidOperationException("nothing changed: no question") };
                try { test(root, vm); }
                finally { vm.ReleaseAudioFiles(); }
                return 0;
            });
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static bool WaitFor(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done() && clock.Elapsed.TotalSeconds < 20)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
        }
        return done();
    }

    private static string[] Names(MainViewModel vm) => vm.LoadedAudioPaths.Select(p => Path.GetFileName(p)).ToArray();

    private static void NoAudio(MainViewModel vm, SongAudioState why)
    {
        Assert.Empty(vm.LoadedAudioPaths);
        Assert.True(vm.HasNoAudio);
        Assert.Equal(why, vm.AudioState);
        Assert.Equal(0, vm.AudioDurationMs);
        Assert.Equal(0, vm.CurrentTimeMs);
        Assert.False(vm.IsPlaying);
        Assert.Null(vm.WaveformData);
        Assert.Contains(vm.SongParts, p => p.Text == "Sin audio");
    }

    [Fact]
    public void The_recent_cards_of_the_start_screen() => Run((root, vm) =>
    {
        var midi = Song(root, "Tema", "song.wav");
        AppSettings.AddRecent(midi);
        vm.LoadRecentSongs();
        Assert.True(WaitFor(() => vm.RecentSongs.Any(r => r.Path == midi)));
        vm.RecentSongs.First(r => r.Path == midi).OpenCommand.Execute(null);
        Assert.Equal(midi, vm.LoadedFilePath);
        Assert.Equal(["song.wav"], Names(vm));
    });

    [Fact]
    public void A_file_from_the_dialog_or_the_recent_menu() => Run((root, vm) =>
    {
        Assert.True(vm.OpenSong(Song(root, "Tema", "song.wav")));
        Assert.Equal(["song.wav"], Names(vm));
        Assert.True(vm.OpenSong(Song(root, "Pistas", "song.wav", "vocals.wav", "drums.wav")));
        Assert.Equal(["drums.wav", "song.wav", "vocals.wav"], Names(vm).Order());
    });

    [Theory]
    [InlineData(true)]           // dropped on the window
    [InlineData(false)]          // given to the program when it starts
    public void A_path_dropped_or_given_at_the_start(bool dropped) => Run((root, vm) =>
    {
        var one = Song(root, "Uno", "song.wav");
        var two = Song(root, "Dos", "song.wav");
        vm.OpenPath(one, dropped);
        Assert.Equal(Path.GetDirectoryName(one), Path.GetDirectoryName(vm.LoadedAudioPaths.Single()));
        vm.OpenPath(Path.GetDirectoryName(two)!, dropped);
        Assert.Equal(Path.GetDirectoryName(two), Path.GetDirectoryName(vm.LoadedAudioPaths.Single()));

        // an audio: attached to the open song when dropped, its own song otherwise
        vm.OpenPath(Path.Combine(root, "Uno", "song.wav"), dropped);
        Assert.Equal(dropped ? two : one, vm.LoadedFilePath);
        Assert.Equal(Path.Combine(root, "Uno", "song.wav"), vm.LoadedAudioPaths.Single());
        vm.OpenPath(Path.Combine(root, "no existe.mid"), dropped);
        Assert.Equal(dropped ? two : one, vm.LoadedFilePath);
    });

    /// <summary>The window only opens songs through the ways that bring the audio.</summary>
    [Fact]
    public void The_window_never_loads_the_chart_alone()
    {
        var project = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Here())!)!, "MidiLyricEditor");
        var direct = Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Regex.IsMatch(f, @"[\\/](obj|bin)[\\/]"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\bLoadMidiFile\(").Select(_ => Path.GetFileName(f)))
            .Distinct().Order().ToList();
        Assert.Equal(["MainViewModel.Audio.cs", "MainViewModel.Project.cs", "MainViewModel.cs", "UrlSongRunner.cs"], direct.OrderBy(x => x, StringComparer.Ordinal));
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string here = "") => here;

    [Fact]
    public void The_previous_song_s_audio_goes_with_it() => Run((root, vm) =>
    {
        var with = Song(root, "Con", "song.wav");
        Assert.True(vm.OpenSong(with));
        if (vm.AudioState == SongAudioState.Loaded)          // GitHub's machines have no sound device
            Assert.True(WaitFor(() => vm.WaveformData is not null));
        vm.CurrentTimeMs = 1500;
        Assert.True(vm.OpenSong(Song(root, "Sin")));
        NoAudio(vm, SongAudioState.NoneInFolder);
        Assert.Equal("No hay audio en la carpeta de la canción", vm.NoAudioText);
        Assert.Contains("No hay audio", vm.StatusText);

        // also when its waveform was still being drawn
        Assert.True(vm.OpenSong(with));
        Assert.True(vm.OpenSong(Path.Combine(root, "Sin", "notes.mid")));
        Assert.False(vm.IsBusy);
        Thread.Sleep(500);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        NoAudio(vm, SongAudioState.NoneInFolder);

        vm.LoadFolder(Path.GetDirectoryName(with)!);
        Assert.Single(vm.LoadedAudioPaths);
        Assert.NotEqual(SongAudioState.NoneInFolder, vm.AudioState);
    });

    [Fact]
    public void Audio_that_cannot_be_read_is_not_called_missing() => Run((root, vm) =>
    {
        var midi = Song(root, "Roto");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(midi)!, "song.ogg"), "esto no es audio");
        Assert.True(vm.OpenSong(midi));
        Assert.True(vm.HasNoAudio);
        Assert.Equal(SongAudioState.Failed, vm.AudioState);
        Assert.Equal("No se pudo cargar el audio de la canción", vm.NoAudioText);
        Assert.NotEmpty(vm.NoAudioDetail!);
    });

    [Fact]
    public void Opus_is_offered_to_be_converted_and_then_plays() => Run((root, vm) =>
    {
        var midi = Song(root, "Opus");
        var opus = Path.Combine(Path.GetDirectoryName(midi)!, "song.opus");
        File.WriteAllBytes(opus, [0]);
        Assert.True(vm.OpenSong(midi));
        NoAudio(vm, SongAudioState.NeedsConversion);

        IReadOnlyList<string> asked = [];
        vm.ConvertOpusRequested = (folder, files) =>
        {
            asked = files;
            File.Delete(opus);
            Wav(Path.Combine(folder, "song.wav"));
            return Task.FromResult(true);
        };
        Assert.True(vm.OpenSong(midi));
        Assert.Equal([opus], asked);
        Assert.Equal(["song.wav"], Names(vm));
    });

    [Fact]
    public void Cancelling_leaves_the_open_song_as_it_was() => Run((root, vm) =>
    {
        var one = Song(root, "Uno", "song.wav");
        var two = Song(root, "Dos", "song.wav");
        var chart = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Chart")).FullName, "notes.chart");
        File.WriteAllText(chart, "[Song]\n{\n  Resolution = 192\n}\n[SyncTrack]\n{\n  0 = B 120000\n}\n[Events]\n{\n}\n");
        Assert.True(vm.OpenSong(one));
        vm.ImportVocalNotes([new VocalNote { StartMs = 500, EndMs = 800, MidiPitch = 60, Text = "la" }], VoiceId.Main, replace: true);
        Assert.True(vm.IsDirty);
        vm.CurrentTimeMs = 700;
        int asked = 0;
        vm.AskUnsavedChanges = () => { asked++; return MessageBoxResult.Cancel; };

        Assert.False(vm.OpenSong(two));
        vm.OpenPath(Path.GetDirectoryName(two)!);
        vm.OpenPath(Path.GetDirectoryName(chart)!);
        Assert.Equal(3, asked);
        Assert.Equal(one, vm.LoadedFilePath);
        Assert.Equal(Path.Combine(root, "Uno", "song.wav"), vm.LoadedAudioPaths.Single());
        Assert.Equal(700, vm.CurrentTimeMs);
        Assert.True(vm.IsDirty);
        Assert.False(File.Exists(Path.ChangeExtension(chart, ".mid")));
        Assert.DoesNotContain(two, AppSettings.Recent);

        // an audio of another song asks once, not twice
        vm.AskUnsavedChanges = () => { asked++; return MessageBoxResult.No; };
        Assert.True(vm.OpenSong(Path.Combine(root, "Dos", "song.wav")));
        Assert.Equal(4, asked);
        Assert.Equal(two, vm.LoadedFilePath);
    });

    [Fact]
    public void A_chart_that_cannot_be_read_leaves_the_open_song_as_it_was() => Run((root, vm) =>
    {
        var one = Song(root, "Uno", "song.wav");
        Assert.True(vm.OpenSong(one));
        var bad = Path.Combine(root, "roto.mid");
        File.WriteAllText(bad, "no es un midi");
        Assert.False(vm.OpenSong(bad));
        Assert.Equal(one, vm.LoadedFilePath);
        Assert.Equal(["song.wav"], Names(vm));
    });

    [Fact]
    public void Restoring_a_version_keeps_the_audio_and_the_position() => Run((root, vm) =>
    {
        var midi = Song(root, "Tema", "song.wav");
        Assert.True(vm.OpenSong(midi));
        vm.CurrentTimeMs = 1200;
        Assert.True(vm.LoadMidiFileDiscarding(midi));
        Assert.Equal(["song.wav"], Names(vm));
        Assert.Equal(1200, vm.CurrentTimeMs);
    });

    [Fact]
    public void A_loose_chart_only_takes_audio_that_is_its_own() => Run((root, vm) =>
    {
        void Opens(string midi, params string[] expected)
        {
            Assert.True(vm.OpenSong(midi));
            Assert.Equal(expected, Names(vm));
        }
        Opens(Loose(root, "descargas", "tema.mid", "otra cosa.wav"));
        NoAudio(vm, SongAudioState.NotSure);
        Opens(Loose(root, "mismo nombre", "tema.mid", "otra cosa.wav", "tema.wav"), "tema.wav");
        Opens(Loose(root, "nombre del juego", "tema.mid", "song.wav"), "song.wav");
        Opens(Loose(root, "notes con uno", "notes.mid", "Banda - Tema.wav", "preview.wav"), "Banda - Tema.wav");
        Opens(Loose(root, "notes con varios", "notes.mid", "a.wav", "b.wav"));

        // two charts and a song.ogg: nothing says whose it is
        var midi = Loose(root, "varios charts", "tema.mid", "song.wav");
        File.Copy(midi, Path.Combine(Path.GetDirectoryName(midi)!, "otro.mid"));
        Opens(midi);

        // the user pointed at the folder: its audio is the song's
        vm.LoadFolder(Path.Combine(root, "descargas"));
        Assert.Equal(["otra cosa.wav"], Names(vm));
    });
}
