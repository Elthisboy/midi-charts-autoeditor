using System.IO;
using System.Text.Json;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Exports a list of <see cref="Note"/> objects to the JSON lyrics format
/// consumed by <see cref="JsonLyricsImporter"/>.
///
/// Usage:
/// <code>
/// JsonLyricsExporter.Export(path, notes, songPath, songDurationMs);
/// </code>
///
/// Timing is stored in seconds in the JSON file; this exporter divides the
/// internal millisecond values by 1000 before writing.
/// </summary>
public static class JsonLyricsExporter
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Converts <paramref name="notes"/> to syllables and writes a JSON lyrics
    /// file to <paramref name="path"/>.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="notes">Notes to export (milliseconds internally).</param>
    /// <param name="originalFile">Value written to <c>metadata.original_file</c>.</param>
    /// <param name="totalDurationMs">Song length in milliseconds; written as seconds.</param>
    public static void Export(
        string path,
        List<Note> notes,
        string originalFile,
        double totalDurationMs)
    {
        var file = new LyricsFile
        {
            metadata = new Metadata
            {
                original_file  = originalFile ?? "",
                total_duration = totalDurationMs / 1000.0,
            },
            syllables = ConvertToSyllables(notes),
        };

        string json = JsonSerializer.Serialize(file, _jsonOptions);
        File.WriteAllText(path, json, System.Text.Encoding.UTF8);
    }

    // ── Conversion ────────────────────────────────────────────────────────────

    private static List<Syllable> ConvertToSyllables(List<Note> notes)
    {
        var syllables = new List<Syllable>(notes.Count);

        foreach (var n in notes)
        {
            // Mirror the importer's guard: skip degenerate or empty notes.
            if (n.Duration <= 0 || string.IsNullOrEmpty(n.Text))
                continue;

            syllables.Add(new Syllable
            {
                // Internal ms → JSON seconds.
                start    = n.Start    / 1000.0,
                duration = n.Duration / 1000.0,
                text     = n.Text,
            });
        }

        return syllables;
    }
}
