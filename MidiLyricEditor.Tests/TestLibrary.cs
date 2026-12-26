using System.IO;

namespace MidiLyricEditor.Tests;

/// <summary>The song library the slow tests read: MLE_LIBRARY, or Clone Hero's usual folder.</summary>
internal static class TestLibrary
{
    public static readonly string Root = Environment.GetEnvironmentVariable("MLE_LIBRARY")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Clone Hero", "Songs");
}
