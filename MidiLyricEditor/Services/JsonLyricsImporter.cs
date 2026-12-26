using System.IO;
using System.Text.Json;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Imports a JSON lyrics file and returns a flat list of timed <see cref="Note"/> objects.
///
/// Usage:
/// <code>
/// List&lt;Note&gt; notes = JsonLyricsImporter.Import(path);
/// </code>
///
/// The JSON schema expects seconds for timing values; this importer converts them
/// to milliseconds so callers receive values consistent with the rest of the system.
/// </summary>
public static class JsonLyricsImporter
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Reads and deserializes the JSON file at <paramref name="path"/>,
    /// then converts every valid syllable into a <see cref="Note"/>.
    /// Returns an empty list on any failure (missing file, malformed JSON, null sections).
    /// </summary>
    public static List<Note> Import(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return [];

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (IOException)
        {
            return [];
        }

        LyricsFile? file;
        try
        {
            file = JsonSerializer.Deserialize<LyricsFile>(json, _jsonOptions);
        }
        catch (JsonException)
        {
            return [];
        }

        if (file?.syllables is not { Count: > 0 } syllables)
            return [];

        return ConvertToNotes(syllables);
    }

    // ── Conversion ────────────────────────────────────────────────────────────

    private static List<Note> ConvertToNotes(List<Syllable> syllables)
    {
        var notes = new List<Note>(syllables.Count);

        foreach (var s in syllables)
        {
            // Skip degenerate entries that would produce invisible notes.
            if (s.duration <= 0) continue;

            notes.Add(new Note
            {
                // JSON timing is in seconds; multiply by 1000 to get milliseconds.
                Start    = s.start    * 1000.0,
                Duration = s.duration * 1000.0,
                Text     = s.text ?? "",
            });
        }

        return notes;
    }
}
