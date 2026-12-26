using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// The public edition: <c>dotnet test -p:PublicEdition=true --filter EditionTests</c>. Without the property
/// the same tests check the personal edition.
/// </summary>
public class EditionTests
{
    [Fact]
    public void OnlyThePersonalEditionOffersMuScriptor()
    {
        Assert.Equal(!Edition.IsPublic, BassEngines.Options.Any(o => BassEngines.IsMuScriptor(o.Key)));
        Assert.All(BassEngines.Options, o => Assert.Equal(o.Key, BassEngines.Normalize(o.Key)));
        Assert.All(DrumEngines.Options, o => Assert.Equal(o.Key, DrumEngines.Normalize(o.Key)));
        Assert.All(GuitarEngines.Options, o => Assert.Equal(o.Key, GuitarEngines.Normalize(o.Key)));
        // settings written by the personal edition
        Assert.Equal(Edition.IsPublic ? BassEngines.Charter : BassEngines.CharterMsLarge, BassEngines.Normalize("muscriptor-large"));
        // a choice that is not in the list leaves the combo empty
        Assert.Contains(BassEngines.Options, o => o.Key == new ChartAiRequest { WorkDir = "x" }.BassEngine);
        Assert.Contains(BassEngines.Options, o => o.Key == new BatchOptions { Destination = "x" }.BassEngine);
    }

    [Fact]
    public void BothEditionsShipTheModelsAndTheDownloader()
    {
        var ai = Path.Combine(AppContext.BaseDirectory, "tools", "vocalai");
        foreach (var f in new[] { @"models\charter.pt", @"models\reducer.onnx", @"models\vocal_charter.pt", @"models\harmony_charter.pt", "fromurl.py", "vocal_learn.py", "bench.py" })
            Assert.True(File.Exists(Path.Combine(ai, f)), f);
        Assert.Equal(!Edition.IsPublic, File.Exists(Path.Combine(ai, "msbass.py")));
    }

    [Fact]
    public void PublicHelpTalksOnlyAboutThisEdition()
    {
        var help = Edition.Help(MainWindow.ShortcutHelpText);
        Assert.Contains("Muchas canciones de golpe", help);
        Assert.Contains("Guitarra con «Modelo propio", help);
        Assert.Equal(!Edition.IsPublic, help.Contains("MuScriptor"));
        Assert.Equal(Edition.IsPublic, help.Contains("AGPL-3.0"));
    }
}
