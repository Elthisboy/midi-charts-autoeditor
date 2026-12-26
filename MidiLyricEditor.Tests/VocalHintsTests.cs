using MidiLyricEditor.Services.VocalAi;
using Xunit;

namespace MidiLyricEditor.Tests;

public class VocalHintsTests
{
    [Theory]
    [InlineData("Sol2-Do4", 43, 60)]
    [InlineData("sol2 a do4", 43, 60)]
    [InlineData("G2 - C4", 43, 60)]
    [InlineData("Do4-Sol2", 43, 60)]
    [InlineData("F#3-B4", 54, 71)]
    [InlineData("Sib2-Mib4", 46, 63)]
    [InlineData("Tenor", 48, 72)]
    [InlineData("barítono", 43, 67)]
    public void Ranges_are_understood(string text, int lo, int hi)
    {
        Assert.Equal((lo, hi), VocalHints.ParseRange(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("C4")]
    [InlineData("agudo")]
    public void Unclear_ranges_are_not_guessed(string text) => Assert.Null(VocalHints.ParseRange(text));

    [Fact]
    public void Lines_use_the_syntax_the_generator_reads()
    {
        Assert.Equal("// rango: Sol2-Do4\r\n// V2: arriba\r\n// V3: abajo\r\n".Replace("\r\n", Environment.NewLine),
                     VocalHints.Lines("G2-C4", "arriba", "abajo"));
        Assert.Equal("", VocalHints.Lines("", "", ""));
        Assert.Equal("", VocalHints.Lines("no sé", "", ""));
    }
}
