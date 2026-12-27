using System.IO;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using Xunit;

namespace MidiLyricEditor.Tests;

public class AiFolderTests
{
    [Fact]
    public void The_ai_lives_in_the_editions_own_folder()
    {
        var local = Directory.CreateTempSubdirectory("mle_ai_").FullName;
        try
        {
            var root = Path.Combine(local, "MidiChartsAutoEditor", "ai");
            Assert.Equal(root, VocalAiEnvironment.RootIn(local, "MidiChartsAutoEditor"));

            // an AI installed by an earlier version is reused…
            var earlier = Path.Combine(local, "MidiLyricEditor", "ai");
            Directory.CreateDirectory(Path.Combine(earlier, ".venv"));
            Assert.Equal(earlier, VocalAiEnvironment.RootIn(local, "MidiChartsAutoEditor"));

            // …until the new folder exists
            Directory.CreateDirectory(root);
            Assert.Equal(root, VocalAiEnvironment.RootIn(local, "MidiChartsAutoEditor"));
        }
        finally { Directory.Delete(local, true); }
    }

    [Fact]
    public void Python_is_told_where_the_ai_is() =>
        Assert.Equal(VocalAiEnvironment.AiRoot, VocalAiEnvironment.ProcessEnvironment["MLE_AI_DIR"]);
}
