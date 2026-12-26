namespace MidiLyricEditor.Models;

// ── JSON deserialization targets ──────────────────────────────────────────────
// Property names are lowercase to match the JSON schema directly.
// System.Text.Json maps them without any custom options.

public class LyricsFile
{
    public Metadata?       metadata  { get; set; }
    public List<Syllable>? syllables { get; set; }
}

public class Metadata
{
    public string original_file  { get; set; } = "";
    public double total_duration { get; set; }
}

public class Syllable
{
    public double start    { get; set; }
    public double duration { get; set; }
    public string text     { get; set; } = "";
}
