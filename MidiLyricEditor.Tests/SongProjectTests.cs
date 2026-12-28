using System.IO;
using NAudio.Wave;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

[Collection("AppSettings")]   // these tests point the app settings at their own file: never at the same time
public class SongProjectTests
{
    /// <summary>A silent 3-second wav, the smallest "audio file" the reader accepts.</summary>
    private static string WriteWav(string folder, string name, double seconds = 3.0)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        using var w = new WaveFileWriter(path, new WaveFormat(8000, 16, 1));
        w.Write(new byte[(int)(8000 * 2 * seconds)], 0, (int)(8000 * 2 * seconds));
        return path;
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "mle_proj_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void App_settings_keep_the_window_preferences_and_come_back_after_a_reload()
    {
        var file = Path.Combine(Path.GetTempPath(), "mle_settings_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(file, "{\"Volume\":0.5,\"UiScale\":1.25}");
            AppSettings.UseFile(file);
            Assert.Equal("", AppSettings.ExportFolder);
            AppSettings.ExportFolder = @"D:\Songs ";
            AppSettings.Charter = " Yo ";
            AppSettings.UseFile(file);                      // forget the cache: read the file again
            Assert.Equal(@"D:\Songs", AppSettings.ExportFolder);
            Assert.Equal("Yo", AppSettings.Charter);
            var json = File.ReadAllText(file);
            Assert.Contains("\"Volume\":0.5", json);          // the window's own keys survived
            Assert.Contains("\"UiScale\":1.25", json);
            var merged = AppSettings.Merge(new Dictionary<string, object?> { ["Volume"] = 0.7 });
            Assert.Equal(@"D:\Songs", merged["ExportFolder"]);
            Assert.Equal(AppSettings.CheckUpdates, merged["CheckUpdates"]);
            Assert.Equal(true, merged["ShowTour"]);
        }
        finally
        {
            AppSettings.UseFile(TestSetup.SettingsFile);   // back to the tests' own file, never the user's
            File.Delete(file);
        }
    }

    [Fact]
    public void A_folder_with_only_audio_gets_an_empty_chart_and_a_song_ini_the_editor_loads()
    {
        var folder = TempDir();
        try
        {
            var wav = WriteWav(folder, "song.wav");
            Assert.True(SongProject.IsAudioOnlyFolder(folder));
            Assert.True(SongProject.HasGameAudioName(wav));

            var r = SongProject.Create(new SongProject.Options { Folder = folder, Title = "Tema", Artist = "Banda", Bpm = 90, AudioPath = wav, FirstBeatMs = 300 });
            Assert.Null(r.CopiedAudio);                       // song.wav is already a game name inside the folder
            Assert.True(File.Exists(r.MidiPath));
            Assert.True(File.Exists(r.IniPath));
            Assert.InRange(r.SongLengthMs ?? 0, 2900, 3100);
            Assert.False(SongProject.IsAudioOnlyFolder(folder));

            var ini = SongIni.Load(r.IniPath);
            Assert.Equal("Tema", ini.Get("name"));
            Assert.Equal("Banda", ini.Get("artist"));
            Assert.Equal("-1", ini.Get("diff_guitar"));
            Assert.InRange(ini.GetInt("song_length", 0), 2900, 3100);

            var svc = new MidiLyricService();
            svc.Load(r.MidiPath);
            Assert.Empty(svc.GetAllVoiceVocalNotes());
            Assert.Equal(300, svc.TicksToMs(480), 1);         // the lead-in: beat 1 of the grid on the first audio beat
            Assert.Equal(300 + 60_000.0 / 90, svc.TicksToMs(960), 1);

            // the editor opens it like any song
            ImportIntoSongTests.Sta(() =>
            {
                var vm = new MainViewModel();
                Assert.True(vm.LoadMidiFile(r.MidiPath));
                Assert.Empty(vm.Notes);
                vm.ImportVocalNotes([new VocalNote { StartMs = 1000, EndMs = 1300, MidiPitch = 60, Text = "la", Voice = VoiceId.Main }], VoiceId.Main, replace: true);
                vm.SaveTo(null);
                var again = new MidiLyricService();
                again.Load(r.MidiPath);
                Assert.Single(again.GetAllVoiceVocalNotes());
                return 0;
            });

            // creating again never overwrites
            Assert.Throws<InvalidOperationException>(() => SongProject.Create(new SongProject.Options { Folder = folder }));
        }
        finally { try { Directory.Delete(folder, true); } catch { /* temp */ } }
    }

    [Fact]
    public void A_lone_audio_file_gets_its_own_folder_and_a_game_audio_name()
    {
        var folder = TempDir();
        try
        {
            var mp3 = WriteWav(folder, "Banda - Otro tema.wav");
            var vm = new NewProjectViewModel(folder, [mp3]);
            Assert.Equal("Otro tema", vm.Title);
            Assert.Equal("Banda", vm.Artist);
            Assert.True(vm.Subfolder);                        // not a game name → its own folder
            Assert.Equal(Path.Combine(folder, "Banda - Otro tema"), vm.TargetFolder);

            var r = SongProject.Create(new SongProject.Options { Folder = vm.TargetFolder, Title = vm.Title, Artist = vm.Artist, AudioPath = mp3 });
            Assert.Equal(Path.Combine(vm.TargetFolder, "song.wav"), r.CopiedAudio);
            Assert.True(File.Exists(mp3));                    // the original stays
            Assert.True(SongProject.HasChart(vm.TargetFolder));

            vm.BpmText = "abc";
            Assert.Null(vm.Bpm);
            vm.BpmText = "128,5";
            Assert.Equal(128.5, vm.Bpm);
        }
        finally { try { Directory.Delete(folder, true); } catch { /* temp */ } }
    }

    [Fact]
    public void Project_settings_edit_song_ini_in_place_and_keep_unknown_keys()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var folder = TempDir();
        try
        {
            Directory.CreateDirectory(folder);
            var work = Path.Combine(folder, "notes.mid");
            File.Copy(mid, work);
            File.WriteAllText(Path.Combine(folder, "song.ini"), "[song]\r\nname = Old\r\nartist = Someone\r\nmulti_track = 1\r\ndiff_bass = 2\r\n");
            ImportIntoSongTests.Sta(() =>
            {
                var main = new MainViewModel();
                main.LoadMidiFile(work);
                var vm = new ProjectSettingsViewModel(main);
                Assert.Equal("Old", vm.Name);
                Assert.Equal(2, vm.DiffBass);
                Assert.Contains("multi_track = 1", vm.OtherKeys);
                vm.Name = "New name"; vm.Delay = "-120"; vm.PreviewStart = "45000"; vm.DiffDrums = 4; vm.ProDrums = true;
                vm.SaveCommand.Execute(null);
                var ini = SongIni.Load(Path.Combine(folder, "song.ini"));
                Assert.Equal("New name", ini.Get("name"));
                Assert.Equal("Someone", ini.Get("artist"));
                Assert.Equal("1", ini.Get("multi_track"));
                Assert.Equal("-120", ini.Get("delay"));
                Assert.Equal("45000", ini.Get("preview_start_time"));
                Assert.Equal("4", ini.Get("diff_drums"));
                Assert.Equal("2", ini.Get("diff_bass"));
                Assert.Equal("True", ini.Get("pro_drums"));
                Assert.NotNull(ini.Get("song_length"));
                return 0;
            });
        }
        finally { try { Directory.Delete(folder, true); } catch { /* temp */ } }
    }
}
