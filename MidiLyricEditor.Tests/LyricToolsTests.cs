using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

public class EnglishSyllableTests
{
    [Theory]
    [InlineData("open", 2)]        // o-pen
    [InlineData("mother", 2)]      // moth-er
    [InlineData("time", 1)]        // silent final e
    [InlineData("made", 1)]
    [InlineData("table", 2)]       // ta-ble
    [InlineData("winter", 2)]      // win-ter
    [InlineData("hundred", 2)]     // hun-dred
    [InlineData("beautiful", 3)]   // beau-ti-ful (approximation)
    [InlineData("sky", 1)]
    [InlineData("strong", 1)]
    public void English_words_split_about_where_a_charter_would(string word, int syllables)
        => Assert.Equal(syllables, Syllabifier.SplitEnglishWord(word).Count);

    [Fact]
    public void Manual_hyphens_always_win_and_the_pieces_carry_the_dash()
    {
        var split = Syllabifier.Split("beau-ti-ful night", SyllableLanguage.English);
        Assert.Equal(["beau-", "ti-", "ful", "night"], split);

        // every piece of a word but the last ends with "-", as the game expects
        var auto = Syllabifier.Split("mother", SyllableLanguage.English);
        Assert.Equal(2, auto.Count);
        Assert.EndsWith("-", auto[0]);
        Assert.DoesNotContain("-", auto[1]);

        // and Spanish still behaves as before
        Assert.Equal(["can-", "tan-", "do"], Syllabifier.Split("cantando", SyllableLanguage.Spanish));
    }
}

public class LrcTests
{
    [Fact]
    public void A_chart_becomes_karaoke_lyrics_and_back()
    {
        var notes = new List<VocalNote>
        {
            new() { StartMs = 1000, EndMs = 1200, MidiPitch = 60, Text = "Ho-" },
            new() { StartMs = 1200, EndMs = 1500, MidiPitch = 62, Text = "la" },
            new() { StartMs = 1600, EndMs = 1900, MidiPitch = 64, Text = "mun-" },
            new() { StartMs = 1900, EndMs = 2200, MidiPitch = 62, Text = "do#" },
            new() { StartMs = 5000, EndMs = 5400, MidiPitch = 60, Text = "otra" },
            new() { StartMs = 5400, EndMs = 5800, MidiPitch = 60, Text = "+" },
        };
        var phrases = new List<VocalPhrase>
        {
            new() { StartMs = 950, EndMs = 2300 },
            new() { StartMs = 4950, EndMs = 5900 },
        };

        var lrc = LrcFile.Build(notes, phrases, VoiceId.Main, "Prueba", "Yo");
        Assert.Contains("[ti:Prueba]", lrc);
        Assert.Contains("[ar:Yo]", lrc);
        Assert.Contains("[00:00.95]Hola mundo", lrc);      // syllables joined, marks gone
        Assert.Contains("[00:04.95]otra", lrc);            // the "+" continuation adds no word
        Assert.True(LrcFile.LooksLikeLrc(lrc));

        var plain = LrcFile.ToPlainLyrics(lrc);
        Assert.Equal(["Hola mundo", "otra"], plain.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }
}

public class SongVersionTests
{
    [Fact]
    public void Every_save_leaves_a_dated_copy_that_can_be_restored()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_ver_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var song = Path.Combine(dir, "notes.mid");
        try
        {
            File.WriteAllText(song, "first");
            SongVersions.Snapshot(song);
            var list = SongVersions.List(song);
            Assert.Single(list);
            Assert.EndsWith(".mid", list[0].Path);

            // the song changes; going back to the snapshot brings the old bytes and keeps the new ones
            File.WriteAllText(song, "second");
            SongVersions.Restore(song, list[0].Path);
            Assert.Equal("first", File.ReadAllText(song));
            Assert.Equal(2, SongVersions.List(song).Count);
        }
        finally { Directory.Delete(dir, true); }
    }
}
