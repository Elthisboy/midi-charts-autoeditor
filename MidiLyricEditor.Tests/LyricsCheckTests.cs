using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

public class LyricsCheckTests
{
    [Theory]
    [InlineData("[Coro]")]
    [InlineData("[Verse 1: Some Artist]")]
    [InlineData("(Chorus x2)")]
    [InlineData("Estribillo:")]
    [InlineData("CORO 2")]
    [InlineData("[Pre-Chorus]")]
    [InlineData("Intro")]
    public void Section_headers_are_found(string line) => Assert.True(LyricsCheck.IsHeader(line));

    [Theory]
    [InlineData("[siempre] te quiero")]
    [InlineData("(oh oh)")]
    [InlineData("El coro de la iglesia")]
    [InlineData("Verse after verse I sing")]
    public void Sung_lines_are_not_headers(string line) => Assert.False(LyricsCheck.IsHeader(line));

    [Fact]
    public void Problems_are_reported_with_their_line()
    {
        var text = "[Coro]\nte quiero (mucho\nla la la x2\nya] no\nson las 3 de la mañana\ncan--tan-do\n// comentario [sin cerrar\nV2: (oh) {encima} [juntos]";
        var issues = LyricsCheck.Check(text, "es");
        Assert.Contains(issues, i => i.Line == 0 && i.Kind == LyricIssueKind.Header);
        Assert.Contains(issues, i => i.Line == 1 && i.Kind == LyricIssueKind.Marks && i.Message.Contains("falta cerrar"));
        Assert.Contains(issues, i => i.Line == 2 && i.Kind == LyricIssueKind.Repeat);
        Assert.Contains(issues, i => i.Line == 3 && i.Kind == LyricIssueKind.Marks);
        Assert.Contains(issues, i => i.Line == 4 && i.Kind == LyricIssueKind.Word && i.Message.Contains("cifras"));
        Assert.Contains(issues, i => i.Line == 5 && i.Kind == LyricIssueKind.Word);
        Assert.DoesNotContain(issues, i => i.Line >= 6);          // comments and well-formed marks are fine
    }

    [Fact]
    public void A_very_long_line_is_flagged()
    {
        var line = string.Join(' ', Enumerable.Repeat("caminando", 8));   // 32 syllables
        Assert.Contains(LyricsCheck.Check(line, "es"), i => i.Kind == LyricIssueKind.Long);
        Assert.DoesNotContain(LyricsCheck.Check("caminando por la calle", "es"), i => i.Kind == LyricIssueKind.Long);
    }

    [Fact]
    public void Strip_headers_keeps_the_sung_lines()
    {
        var text = "[Verse 1]\nprimera línea\nsegunda línea\n\n[Coro]\n\nel coro x2\n";
        var clean = LyricsCheck.StripHeaders(text);
        Assert.Equal("primera línea\nsegunda línea\n\nel coro\n", clean);
        Assert.Empty(LyricsCheck.Check(clean, "es"));
    }

    [Fact]
    public void The_language_is_guessed_from_the_words()
    {
        Assert.Equal("es", LyricsCheck.DetectLanguage("Quiero que sepas que te amo\ny que nunca te voy a dejar"));
        Assert.Equal("en", LyricsCheck.DetectLanguage("I know that you want me\nbaby don't let me go tonight"));
        Assert.Null(LyricsCheck.DetectLanguage("la la la"));
    }
}
