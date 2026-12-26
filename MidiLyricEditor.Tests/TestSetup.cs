using System.IO;
using System.Runtime.CompilerServices;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.Tests;

/// <summary>
/// Before any test runs: the app settings and the editor's song data go to a folder of their own, so
/// opening test songs never touches the user's recent list or data folder.
/// </summary>
internal static class TestSetup
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "mle_tests");
    public static string SettingsFile => Path.Combine(Root, "settings.json");

    [ModuleInitializer]
    internal static void Init()
    {
        Directory.CreateDirectory(Root);
        AppSettings.UseFile(SettingsFile);
        SongData.RootOverride ??= Path.Combine(Root, "canciones");
    }
}
