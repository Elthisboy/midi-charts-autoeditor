using System.IO;
using System.Runtime.CompilerServices;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

internal static class SongDataSetup
{
    /// <summary>The tests never write into the real data folder of the editor.</summary>
    [ModuleInitializer]
    internal static void UseTempRoot() =>
        SongData.RootOverride = Path.Combine(Path.GetTempPath(), "mle_test_songdata");
}

/// <summary>The editor's files about a song stay out of the song folder (YARG warns about subfolders).</summary>
public class SongDataTests
{
    private static string TempSong()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_song_" + Guid.NewGuid().ToString("N"), "Artista - Canción");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "notes.mid"), "x");
        File.WriteAllText(Path.Combine(dir, "song.ogg"), "x");
        return dir;
    }

    [Fact]
    public void Every_song_gets_its_own_data_folder_named_after_it()
    {
        var a = TempSong();
        var b = TempSong();
        Assert.NotEqual(SongData.DirFor(a), SongData.DirFor(b));                  // same name, other place
        Assert.Equal(SongData.DirFor(a), SongData.DirFor(a + "\\"));
        Assert.StartsWith("Artista - Canción-", Path.GetFileName(SongData.DirFor(a)));
        Assert.StartsWith(SongData.Root, SongData.DirFor(a));
        Assert.Contains(a, File.ReadAllText(Path.Combine(SongData.DirFor(a), "cancion.txt")));
    }

    [Fact]
    public void Old_subfolders_move_out_of_the_song_and_nothing_else_does()
    {
        var song = TempSong();
        Directory.CreateDirectory(Path.Combine(song, ".mle", "versiones"));
        File.WriteAllText(Path.Combine(song, ".mle", "lead.wav"), "stem");
        File.WriteAllText(Path.Combine(song, ".mle", "versiones", "notes-20261103-120000.mid"), "v1");
        Directory.CreateDirectory(Path.Combine(song, "original"));
        File.WriteAllText(Path.Combine(song, "original", "song.mp3"), "old audio");
        Directory.CreateDirectory(Path.Combine(song, "opus_original"));
        File.WriteAllText(Path.Combine(song, "opus_original", "drums.opus"), "opus");
        Assert.Single(SongData.FindOld(Path.GetDirectoryName(song)!));

        int moved = SongData.Migrate(song);

        Assert.Equal(4, moved);
        Assert.Empty(Directory.GetDirectories(song));
        Assert.Equal(["notes.mid", "song.ogg"], Directory.GetFiles(song).Select(Path.GetFileName).Order());
        var data = SongData.DirFor(song);
        Assert.True(File.Exists(Path.Combine(data, "lead.wav")));
        Assert.Single(Directory.GetFiles(SongData.VersionsDir(song)));
        Assert.True(File.Exists(Path.Combine(SongData.AudioBackupDir(song), "song.mp3")));
        Assert.True(File.Exists(Path.Combine(SongData.OpusBackupDir(song), "drums.opus")));
        Assert.False(SongData.NeedsMigration(song));
        Assert.Empty(SongData.FindOld(Path.GetDirectoryName(song)!));
    }

    [Fact]
    public void A_folder_called_original_that_is_not_ours_is_left_alone()
    {
        var song = TempSong();
        Directory.CreateDirectory(Path.Combine(song, "original"));
        File.WriteAllText(Path.Combine(song, "original", "notas.txt"), "mine");
        Assert.False(SongData.NeedsMigration(song));
        Assert.Equal(0, SongData.Migrate(song));
        Assert.True(File.Exists(Path.Combine(song, "original", "notas.txt")));
    }

    [Fact]
    public void Moving_twice_keeps_both_copies()
    {
        var song = TempSong();
        foreach (var text in new[] { "first", "second" })
        {
            Directory.CreateDirectory(Path.Combine(song, "original"));
            File.WriteAllText(Path.Combine(song, "original", "song.ogg"), text);
            SongData.Migrate(song);
        }
        var kept = Directory.GetFiles(SongData.AudioBackupDir(song)).Select(File.ReadAllText).Order().ToList();
        Assert.Equal(["first", "second"], kept);
    }

    [Fact]
    public void Saving_a_version_leaves_the_song_folder_without_subfolders()
    {
        var song = TempSong();
        SongVersions.Snapshot(Path.Combine(song, "notes.mid"));
        Assert.Empty(Directory.GetDirectories(song));
        Assert.Single(SongVersions.List(Path.Combine(song, "notes.mid")));
    }
}
