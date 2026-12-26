using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// The tests that point the app settings at their own file run alone, after the parallel ones: any other
/// test that opens a song adds it to the recent list and writes the settings file in the middle.
/// </summary>
[CollectionDefinition("AppSettings", DisableParallelization = true)]
public sealed class AppSettingsCollection;
