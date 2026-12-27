using System.Diagnostics;
using System.IO;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using NAudio.Wave;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>Songs from links: the one without lyrics waits for the user, and which lyrics are found. No network.</summary>
[Collection("AppSettings")]
public class UrlSongTests
{
    private static UrlSong Song(string artist, string title) => new() { Info = new UrlSongInfo { Artist = artist, Title = title, Url = "https://youtu.be/x" } };

    /// <summary>A download with three seconds of tone and no lyrics.</summary>
    private static Task<UrlSongInfo> Download(UrlSongInfo song, string dir, string note)
    {
        Directory.CreateDirectory(dir);
        using (var w = new WaveFileWriter(Path.Combine(dir, "song.ogg"), new WaveFormat(44100, 16, 2)))
            for (int i = 0; i < 44100 * 3; i++)
            {
                w.WriteSample((float)Math.Sin(i * 0.06) * 0.3f);
                w.WriteSample((float)Math.Sin(i * 0.06) * 0.3f);
            }
        return Task.FromResult(new UrlSongInfo { Artist = song.Artist, Title = song.Title, LyricsNote = note, Duration = 3 });
    }

    [Fact]
    public async Task A_song_without_lyrics_waits_for_the_user_and_does_not_stop_the_others()
    {
        var dest = Path.Combine(TestSetup.Root, "url " + Guid.NewGuid().ToString("N")[..8]);
        var missing = Song("Enredados", "Vivir");
        var instrumental = Song("Banda", "Sin voz");
        instrumental.InstrumentsOnly = true;
        var asked = new List<(string Dir, bool Skip)>();
        var runner = new UrlSongRunner(new MainViewModel())
        {
            Fetch = (s, dir, _, _, _) => { asked.Add((dir, s.SkipLyrics)); return Download(s, dir, "LRCLIB tiene otra"); },
        };
        var options = new BatchOptions { Destination = dest, GenerateInstruments = false, BeatGrid = false };
        try
        {
            var reports = await runner.RunAsync([missing, instrumental], options, new Progress<BatchStep>(), new Progress<string>(), CancellationToken.None);

            Assert.False(reports[0].Ok);
            Assert.Null(reports[0].Folder);
            Assert.True(missing.NeedsLyrics);
            Assert.Equal(UrlSong.MissingLyrics, missing.Status);
            Assert.Contains("LRCLIB tiene otra", missing.LyricsNote);
            Assert.False(Directory.Exists(Path.Combine(dest, missing.FolderName)));
            Assert.True(reports[1].Ok, reports[1].Message);
            Assert.True(File.Exists(Path.Combine(dest, instrumental.FolderName, "notes.mid")));
            Assert.Equal([false, true], asked.Select(a => a.Skip));

            // corrected and accepted without a voice: the same download, the new names
            missing.Artist = "Danna Paola";
            missing.InstrumentsOnly = true;
            Assert.False(missing.NeedsLyrics);
            reports = await runner.RunAsync([missing], options, new Progress<BatchStep>(), new Progress<string>(), CancellationToken.None);
            Assert.True(reports[0].Ok, reports[0].Message);
            Assert.Equal(asked[0].Dir, asked[2].Dir);
            Assert.True(File.Exists(Path.Combine(dest, "Danna Paola - Vivir", "notes.mid")));
        }
        finally { try { Directory.Delete(dest, true); } catch (IOException) { } }     // the tone may still be open
    }

    [Fact]
    public void Pasted_lyrics_solve_the_song()
    {
        var song = Song("A", "B");
        song.InstrumentsOnly = true;
        song.AskForLyrics("");
        song.Lyrics = "una línea";
        Assert.False(song.NeedsLyrics);
        Assert.False(song.InstrumentsOnly);
        Assert.True(song.Request().SkipLyrics);
        song.Lyrics = "";
        Assert.False(song.Request().SkipLyrics);
        Assert.False(song.Info.Edited);
        song.Title = "C";
        Assert.True(song.Info.Edited);
        Assert.Equal("A — C", song.Display);
    }

    /// <summary>tools\bench\test_lyrics_lookup.py: titles and LRCLIB's recorded answers. Needs the AI environment.</summary>
    [Fact]
    public void The_lyrics_found_are_those_of_the_song()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "tools", "bench", "test_lyrics_lookup.py"))) dir = dir.Parent;
        if (dir is null || !File.Exists(VocalAiEnvironment.PythonExe)) return;
        var start = new ProcessStartInfo(VocalAiEnvironment.PythonExe) { RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(dir.FullName, "tools", "bench", "test_lyrics_lookup.py"));
        using var p = Process.Start(start)!;
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, error);
    }
}
