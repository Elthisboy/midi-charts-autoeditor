using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// The public edition: <c>dotnet test -p:PublicEdition=true --filter EditionTests</c>. Without the property
/// the same tests check that the personal edition keeps everything.
/// </summary>
public class EditionTests
{
    [Fact]
    public void PublicEditionOffersOnlyWhatMayBeHandedOut()
    {
        string[] all = [.. BassEngines.Options.Concat(DrumEngines.Options).Concat(GuitarEngines.Options).Select(o => o.Key)];
        Assert.Equal(!Edition.IsPublic, all.Any(k => k.StartsWith("charter")));
        Assert.All(BassEngines.Options, o => Assert.Equal(o.Key, BassEngines.Normalize(o.Key)));
        Assert.All(DrumEngines.Options, o => Assert.Equal(o.Key, DrumEngines.Normalize(o.Key)));
        Assert.All(GuitarEngines.Options, o => Assert.Equal(o.Key, GuitarEngines.Normalize(o.Key)));
        // settings written by the personal edition
        foreach (var saved in new[] { "charter", "charter-muscriptor-large", "muscriptor-medium", null })
            Assert.Equal(Edition.IsPublic, BassEngines.Normalize(saved) == BassEngines.Fretformer3);
        // a choice that is not in the list leaves the combo empty
        Assert.Contains(BassEngines.Options, o => o.Key == new ChartAiRequest { WorkDir = "x" }.BassEngine);
        Assert.Contains(BassEngines.Options, o => o.Key == new BatchOptions { Destination = "x" }.BassEngine);
        Assert.Equal(Edition.IsPublic ? DrumEngines.Fretformer3 : DrumEngines.Charter, DrumEngines.Normalize("charter"));
        Assert.Equal(Edition.IsPublic ? GuitarEngines.Fretformer3 : GuitarEngines.Charter, GuitarEngines.Normalize("charter"));
    }

    [Fact]
    public void PublicEditionShipsNoOwnModelsAndSeparatesNoBackingVocals()
    {
        var ai = Path.Combine(AppContext.BaseDirectory, "tools", "vocalai");
        Assert.True(File.Exists(Path.Combine(ai, "vocalai.py")));
        foreach (var f in new[] { @"models\charter.pt", @"models\reducer.onnx", "fromurl.py", "msbass.py", "vocal_learn.py" })
            Assert.Equal(!Edition.IsPublic, File.Exists(Path.Combine(ai, f)));
        Assert.Equal(Edition.IsPublic ? "1" : "", VocalAiEnvironment.ProcessEnvironment["MLE_PUBLIC"]);
        Assert.Equal(Edition.IsPublic ? VocalArrangement.Solo : VocalArrangement.Trio, VocalAiOptions.ParseArrangement("trio"));
    }

    [Fact]
    public void PublicHelpTalksOnlyAboutThisEdition()
    {
        const string text = "Uno\r\n\r\nModelo propio (motor recomendado de bajo): con\r\nMuScriptor\r\n\r\nDos";
        var help = Edition.Help(text);
        Assert.Contains("Dos", help);
        Assert.Equal(!Edition.IsPublic, help.Contains("MuScriptor"));
        Assert.Equal(Edition.IsPublic, help.Contains("Built with Autochart"));
    }
}
