using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

public class LyricsVoicesTests
{
    [Fact]
    public void Marks_say_who_sings_each_word_like_the_engine()
    {
        var lines = LyricsVoices.Parse("Te quiero (oh oh) [siempre] {no no} {3: ah}\n// nota\n\nV2: tu voz\nV1+V2: juntos\nA: hola <eco>");
        Assert.Equal(4, lines.Count);
        var w = lines[0].Words;
        Assert.Equal(["Te", "quiero", "oh", "oh", "siempre", "no", "no", "ah"], w.Select(x => x.Text));
        Assert.Equal([LyricPart.Lead, LyricPart.Lead, LyricPart.Backing, LyricPart.Backing, LyricPart.Both, LyricPart.Over, LyricPart.Over, LyricPart.Over3],
                     w.Select(x => x.Part));
        Assert.Equal(3, lines[1].SourceLine);
        Assert.Equal(2, lines[1].Singer);
        Assert.True(lines[2].BothLine);
        Assert.All(lines[2].Words, x => Assert.Equal(LyricPart.Both, x.Part));
        Assert.Equal(1, lines[3].Singer);
        Assert.Equal(LyricPart.Over3, lines[3].Words[1].Part);
    }

    [Fact]
    public void Nested_marks_take_the_innermost()
    {
        var w = LyricsVoices.Parse("[todos (coro) juntos]")[0].Words;
        Assert.Equal([LyricPart.Both, LyricPart.Backing, LyricPart.Both], w.Select(x => x.Part));
    }

    [Fact]
    public void Section_headers_with_two_singers_become_a_duet()
    {
        var text = "[Verse 1: Ana]\nYo te miro\nTú me miras\n\n[Verse 2: Luis]\nY yo a ti\n\n[Chorus: Ana & Luis]\nJuntos (sí)\n\n[Outro]\nAdiós";
        var r = LyricsFixer.Fix(text, "es");
        Assert.Equal("V1: Yo te miro\nV1: Tú me miras\n\nV2: Y yo a ti\n\nV1+V2: Juntos (sí)\n\nAdiós", r.Text);
        Assert.Equal([new WebSinger("Ana", 1), new WebSinger("Luis", 2)], r.Singers);
        Assert.Contains(r.Changes, c => c.From == "[Chorus: Ana & Luis]" && c.To == "Ana + Luis → V1+V2:");
    }

    [Fact]
    public void One_singer_in_the_headers_is_not_a_duet()
    {
        var r = LyricsFixer.Fix("[Verse 1: Ana]\nhola\n[Chorus: Ana]\nadiós", "es");
        Assert.Equal("hola\nadiós", r.Text);
        Assert.Empty(r.Singers);
    }

    [Fact]
    public void Name_prefixes_on_the_lines_become_a_duet()
    {
        var r = LyricsFixer.Fix("Ana: hola\nLuis: qué tal\nAna: bien\nLuis: me alegro\nTodos: fin", "es");
        Assert.Equal("V1: hola\nV2: qué tal\nV1: bien\nV2: me alegro\nV1+V2: fin", r.Text);
        Assert.Equal(2, r.Singers.Count);
        // a word with a colon once is not a singer
        Assert.Equal("Amor: ven aquí\nnada más", LyricsFixer.Fix("Amor: ven aquí\nnada más", "es").Text);
    }

    [Theory]
    [InlineData("oh oh yeah", 0, 5, "(", ")", "(oh oh) yeah")]
    [InlineData("oh oh yeah", 1, 3, "(", ")", "(oh oh) yeah")]          // a partial selection grows to whole words
    [InlineData("te quiero", 4, 0, "[", "]", "te [quiero]")]            // caret in a word: that word
    [InlineData("hola ", 5, 0, "(", ")", "hola ()")]                     // nowhere: an empty pair
    [InlineData("uno\ndos", 0, 7, "{", "}", "{uno}\n{dos}")]            // marks do not cross lines
    [InlineData("V2: hola amigo", 0, 14, "(", ")", "V2: (hola amigo)")] // the line prefix stays outside
    [InlineData("hola amigo", 5, 6, "{3: ", "}", "hola {3: amigo}")]
    public void Wrap_marks_the_selected_words(string text, int s, int l, string open, string close, string expected) =>
        Assert.Equal(expected, LyricsMarks.Wrap(text, s, l, open, close).Text);

    [Fact]
    public void Line_buttons_set_or_replace_the_prefix_of_the_selected_lines()
    {
        var t = "hola\nV2: adiós\n[Coro]\nfin";
        Assert.Equal("V1: hola\nV1: adiós\n[Coro]\nV1: fin", LyricsMarks.SetLinePrefix(t, 0, t.Length, "V1:").Text);
        Assert.Equal("hola\nV1+V2: adiós\n[Coro]\nfin", LyricsMarks.SetLinePrefix(t, 7, 0, "V1+V2:").Text);
        Assert.Equal("hola\nadiós\n[Coro]\nfin", LyricsMarks.SetLinePrefix(t, 7, 2, "").Text);
    }

    [Fact]
    public void Clear_marks_takes_them_away()
    {
        Assert.Equal("hola oh oh siempre ah", LyricsMarks.ClearMarks("V1: hola (oh oh) [siempre] {3: ah}", 0, 0).Text);
        Assert.Equal("a (b) c\nd e", LyricsMarks.ClearMarks("a (b) c\nd [e]", 8, 5).Text);
    }

    [Fact]
    public void The_window_shows_each_word_in_the_colour_of_its_voice()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var ai = new VocalAiViewModel(new MainViewModel(), VoiceId.Main, checkEnvironment: false)
            {
                LyricsText = "Te quiero (oh oh) [siempre]\n{3: ah} mi amor",
            };
            Assert.Equal(2, ai.VoiceLines.Count);
            var runs = ai.VoiceLines[0].Runs;
            Assert.Equal(["Te quiero", "oh oh", "siempre"], runs.Select(r => r.Text));
            Assert.Contains("V2", runs[1].Tip);
            Assert.Contains("a la vez", runs[2].Tip);
            Assert.Contains(ai.VoiceLegend, l => l.Label.StartsWith("( ) coros"));
            Assert.Equal("", ai.VoiceLines[0].Who);

            // a duet from the headers: lines A / B, «( )» = the other singer
            ai.LyricsText = "[Verse 1: Ana]\nhola (sí)\n[Verse 2: Luis]\nadiós";
            ai.FixLyricsCommand.Execute(null);
            Assert.Equal(VocalArrangement.DuetAlt, ai.Arrangement);
            Assert.Equal(["A", "B"], ai.VoiceLines.Select(l => l.Who));
            Assert.Contains("B (V2)", ai.VoiceLines[0].Runs[1].Tip);
            return 0;
        });
    }
}
