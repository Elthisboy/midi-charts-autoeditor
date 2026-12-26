using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

public class LyricsFixerTests
{
    private static string Es(string s) => LyricsFixer.Fix(s, "es").Text;
    private static string En(string s) => LyricsFixer.Fix(s, "en").Text;

    [Theory]
    [InlineData("tengo 21 años", "tengo veintiún años")]
    [InlineData("por 21 noches", "por veintiuna noches")]
    [InlineData("el 1 de mayo", "el uno de mayo")]
    [InlineData("solo 1 vez", "solo una vez")]
    [InlineData("1 día más", "un día más")]
    [InlineData("100 años", "cien años")]
    [InlineData("101 años", "ciento un años")]
    [InlineData("200 canciones", "doscientas canciones")]
    [InlineData("1999", "mil novecientos noventa y nueve")]
    [InlineData("mil 2.000 veces", "mil dos mil veces")]
    [InlineData("un millón 1000000 de estrellas", "un millón un millón de estrellas")]
    [InlineData("a las 3:30", "a las tres y media")]
    [InlineData("a la 1:15", "a la una y cuarto")]
    [InlineData("al 100%", "al cien por ciento")]
    [InlineData("cuesta $5", "cuesta cinco dólares")]
    [InlineData("el 1er día", "el primer día")]
    [InlineData("la 2da vez", "la segunda vez")]
    [InlineData("los años 80", "los años ochenta")]
    [InlineData("3,5 kilos", "tres coma cinco kilos")]
    [InlineData("tú & yo", "tú y yo")]
    [InlineData("padre & hijo", "padre e hijo")]
    [InlineData("agua & hielo", "agua y hielo")]
    [InlineData("te quiero xq eres tú", "te quiero porque eres tú")]
    [InlineData("q no se acabe", "que no se acabe")]
    [InlineData("24/7 contigo", "veinticuatro siete contigo")]
    public void Spanish_numbers_become_words(string input, string expected) => Assert.Equal(expected, Es(input));

    [Theory]
    [InlineData("21 guns", "twenty one guns")]
    [InlineData("99 problems", "ninety nine problems")]
    [InlineData("in 1999", "in nineteen ninety nine")]
    [InlineData("summer of 1969", "summer of nineteen sixty nine")]
    [InlineData("back in 2005", "back in two thousand five")]
    [InlineData("in 2024", "in twenty twenty four")]
    [InlineData("1905", "nineteen oh five")]
    [InlineData("the 1st time", "the first time")]
    [InlineData("my 21st birthday", "my twenty first birthday")]
    [InlineData("the 12th floor", "the twelfth floor")]
    [InlineData("back in the 80s", "back in the eighties")]
    [InlineData("the '90s", "the nineties")]
    [InlineData("the 1960s", "the nineteen sixties")]
    [InlineData("at 7:05", "at seven oh five")]
    [InlineData("at 9:00", "at nine o'clock")]
    [InlineData("100% sure", "one hundred percent sure")]
    [InlineData("a $1 bill", "a one dollar bill")]
    [InlineData("24/7", "twenty four seven")]
    [InlineData("1,000 miles", "one thousand miles")]
    [InlineData("3.5 seconds", "three point five seconds")]
    [InlineData("105 degrees", "one hundred and five degrees")]
    [InlineData("rock & roll", "rock and roll")]
    [InlineData("see you 2nite", "see you tonight")]
    [InlineData("4ever young", "forever young")]
    [InlineData("agent 007", "agent zero zero seven")]
    public void English_numbers_become_words(string input, string expected) => Assert.Equal(expected, En(input));

    [Fact]
    public void Voice_marks_and_repeat_marks_are_not_numbers()
    {
        Assert.Equal("V1: dos besos", Es("V1: 2 besos"));
        Assert.Equal("1+2: tres", Es("1+2: 3"));
        Assert.Equal("hola {3: uno} adiós", Es("hola {3: 1} adiós"));
    }

    [Fact]
    public void A_line_that_starts_with_a_number_keeps_the_capital_of_the_others()
    {
        var r = LyricsFixer.Fix("Yo te quiero\n2 corazones\nPara siempre", "es");
        Assert.Equal("Yo te quiero\nDos corazones\nPara siempre", r.Text);
        Assert.Equal("dos corazones", Es("2 corazones"));
    }

    [Fact]
    public void Headers_repeats_apostrophes_and_spaces_are_cleaned_and_reported()
    {
        var text = "[Chorus]\nI don’t  know   why   \nWe are 2 x2\n\n[Verse 2]\nnothing here\n";
        var r = LyricsFixer.Fix(text, "en");
        Assert.Equal("I don't know why\nWe are two\n\nnothing here\n", r.Text);
        Assert.Contains(r.Changes, c => c.From == "2" && c.To == "two" && c.Line == 2);
        Assert.Contains(r.Changes, c => c.From == "[Chorus]" && c.To == "" && c.Line == 0);
        Assert.Contains(r.Changes, c => c.From == "don’t" && c.To == "don't");
        Assert.Contains(r.Changes, c => c.From == "x2" && c.To == "");
        Assert.Equal("Línea 3: «2» → «two»", r.Changes.First(c => c.From == "2").Label);
    }

    [Fact]
    public void Clean_lyrics_are_left_alone()
    {
        var r = LyricsFixer.Fix("Hola mundo\n// 2 notas\nadiós", "es");
        Assert.False(r.Changed);
        Assert.Equal("Hola mundo\n// 2 notas\nadiós", r.Text);
        Assert.False(LyricsFixer.Fix("can-tan-do (oh) [sí] {3: no}", "es").Changed);
    }

    [Fact]
    public void The_vocal_window_fixes_and_undoes()
    {
        ImportIntoSongTests.Sta(() =>
        {
            var ai = new MidiLyricEditor.ViewModels.VocalAiViewModel(new MidiLyricEditor.ViewModels.MainViewModel(), VoiceId.Main, checkEnvironment: false)
            {
                LyricsText = "[Coro]\nTengo 2 corazones que laten por ti\nY 1 vez más x2",
            };
            Assert.True(ai.IsSpanish);
            Assert.True(ai.CanFixLyrics);
            Assert.Contains("«2» → «dos»", ai.FixLyricsTip);
            ai.FixLyricsCommand.Execute(null);
            Assert.Equal("Tengo dos corazones que laten por ti\nY una vez más", ai.LyricsText);
            Assert.False(ai.CanFixLyrics);
            Assert.True(ai.CanUndoFix);
            ai.UndoFixCommand.Execute(null);
            Assert.StartsWith("[Coro]", ai.LyricsText);
            Assert.False(ai.CanUndoFix);

            ai.FixLyricsCommand.Execute(null);
            ai.LyricsText += "\notra línea";      // edited after the fix: no undo any more
            Assert.False(ai.CanUndoFix);
            return 0;
        });
    }

    [Fact]
    public void The_fixed_text_passes_the_checker()
    {
        var r = LyricsFixer.Fix("[Coro]\nTengo 2 corazones\nEn 1999 x2", "es");
        Assert.DoesNotContain(LyricsCheck.Check(r.Text, "es"), i => i.Kind is LyricIssueKind.Word or LyricIssueKind.Header or LyricIssueKind.Repeat);
    }
}
