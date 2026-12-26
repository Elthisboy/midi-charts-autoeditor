using System.IO;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// Lipsync for YARG (tools\vocalai\lipsync_gen.py). The tests that run Python need the AI environment
/// and pass without doing anything on a machine that does not have it.
/// </summary>
public class LipsyncTests
{
    private static string NewFolder(string name)
    {
        var dir = Path.Combine(TestSetup.Root, "lipsync " + Guid.NewGuid().ToString("N")[..8], name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A PART VOCALS with one half-second note per syllable.</summary>
    private static void WriteSong(string folder, params string[] syllables)
    {
        var tempo = new TrackChunk(new SequenceTrackNameEvent("song"), new SetTempoEvent(500_000));
        var vocals = new TrackChunk(new SequenceTrackNameEvent("PART VOCALS"));
        foreach (var s in syllables)
        {
            vocals.Events.Add(new LyricEvent(s) { DeltaTime = 120 });
            vocals.Events.Add(new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)100));
            vocals.Events.Add(new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 360 });
        }
        new MidiFile(tempo, vocals) { TimeDivision = new TicksPerQuarterNoteTimeDivision(480) }
            .Write(Path.Combine(folder, "notes.mid"), true, settings: new WritingSettings { TextEncoding = System.Text.Encoding.UTF8 });
    }

    private static readonly string[] Spanish = ["Quie-", "ro", "que", "la", "no-", "che", "y", "el", "co-", "ra-", "zón", "es-", "tén", "con", "los", "ni-", "ños"];
    private static readonly string[] English = ["I", "want", "to", "know", "what", "you", "feel", "when", "the", "night", "is", "o-", "ver"];

    [Fact]
    public async Task Writes_the_lipsync_in_the_detected_or_chosen_language()
    {
        if (!LipsyncRunner.IsAvailable) return;
        var es = NewFolder("Canción ñandú"); WriteSong(es, Spanish);
        var en = NewFolder("English song"); WriteSong(en, English);
        var ini = NewFolder("Ini"); WriteSong(ini, English);
        File.WriteAllText(Path.Combine(ini, "song.ini"), "[song]\nlanguage = Spanish\n");

        var results = await Task.WhenAll(LipsyncRunner.RunAsync(es), LipsyncRunner.RunAsync(en), LipsyncRunner.RunAsync(ini));
        foreach (var r in results) Assert.True(r.Written, r.Describe());
        Assert.Equal(("es", "letra"), (results[0].Language, results[0].LanguageReason));
        Assert.Equal(("en", "letra"), (results[1].Language, results[1].LanguageReason));
        Assert.Equal(("es", "song.ini"), (results[2].Language, results[2].LanguageReason));
        var file = Path.Combine(es, LipsyncRunner.GeneratedFileName);
        Assert.True(new FileInfo(file).Length > 1000);

        // the user's choice wins, and an earlier generated file is replaced
        var automatic = File.ReadAllBytes(file);
        var chosen = await LipsyncRunner.RunAsync(es, null, "en");
        Assert.True(chosen.Written, chosen.Describe());
        Assert.Equal("en", chosen.Language);
        Assert.NotEqual(automatic, File.ReadAllBytes(file));
        Directory.Delete(Path.GetDirectoryName(es)!, true);
    }

    [Theory]
    [InlineData("song.milo_xbox")]
    [InlineData("song.voc")]
    public async Task A_songs_own_lipsync_is_never_touched(string ownName)
    {
        var dir = NewFolder("Own"); WriteSong(dir, Spanish);
        var own = Path.Combine(dir, ownName);
        File.WriteAllText(own, "own");
        Assert.Equal(ownName, LipsyncRunner.OwnLipsyncFile(dir));

        var r = await LipsyncRunner.RunAsync(dir);
        Assert.Equal("own_lipsync", r.Status);
        Assert.Equal("own", File.ReadAllText(own));
        Assert.False(File.Exists(Path.Combine(dir, LipsyncRunner.GeneratedFileName)));
    }

    [Fact]
    public void A_generated_file_is_not_the_songs_own()
    {
        var dir = NewFolder("Generated");
        File.WriteAllText(Path.Combine(dir, LipsyncRunner.GeneratedFileName), "x");
        Assert.Null(LipsyncRunner.OwnLipsyncFile(dir));
        Assert.Null(LipsyncRunner.OwnLipsyncFile(null));
    }

    [Theory]
    [InlineData("es", "es")]
    [InlineData("en", "en")]
    [InlineData("fr", "auto")]
    [InlineData(null, "auto")]
    public void Unknown_languages_mean_automatic(string? given, string expected)
        => Assert.Equal(expected, LipsyncRunner.NormalizeLanguage(given));
}

/// <summary>The 3D highway is the default; a click edits in 2D and playback or the checkbox bring 3D back.</summary>
[Collection("AppSettings")]
public class Highway3DDefaultTests
{
    [Fact]
    public void Three_d_is_the_default_and_the_choice_is_remembered()
    {
        var file = Path.Combine(TestSetup.Root, $"settings-3d-{Guid.NewGuid():N}.json");
        try
        {
            AppSettings.UseFile(file);
            var vm = new InstrumentEditorViewModel();
            Assert.True(vm.Highway3D);
            Assert.Equal(System.Windows.Visibility.Collapsed, vm.Highway2DVisibility);

            vm.EditIn2D();                                      // a click in the 3D view: only for now
            Assert.False(vm.Highway3D);
            Assert.Equal(System.Windows.Visibility.Visible, vm.Highway2DVisibility);
            Assert.True(AppSettings.Highway3D);
            Assert.True(new InstrumentEditorViewModel().Highway3D);

            vm.Resume3D();                                      // playback starts
            Assert.True(vm.Highway3D);

            vm.EditIn2D();
            vm.Highway3D = true;                                // the checkbox
            Assert.True(vm.Highway3D);
            Assert.False(vm.IsEditingIn2D);

            vm.Highway3D = false;                               // the user's choice: kept, playback respects it
            vm.Resume3D();
            Assert.False(vm.Highway3D);
            AppSettings.UseFile(file);
            Assert.False(new InstrumentEditorViewModel().Highway3D);
        }
        finally
        {
            AppSettings.UseFile(TestSetup.SettingsFile);
            File.Delete(file);
        }
    }

    [Fact]
    public void The_lipsync_checkbox_starts_on_and_is_remembered()
    {
        var file = Path.Combine(TestSetup.Root, $"settings-lip-{Guid.NewGuid():N}.json");
        try
        {
            AppSettings.UseFile(file);
            Assert.True(AppSettings.ExportLipsync);
            AppSettings.ExportLipsync = false;
            AppSettings.UseFile(file);
            Assert.False(AppSettings.ExportLipsync);
        }
        finally
        {
            AppSettings.UseFile(TestSetup.SettingsFile);
            File.Delete(file);
        }
    }
}
