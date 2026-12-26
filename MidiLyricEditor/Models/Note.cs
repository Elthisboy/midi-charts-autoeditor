namespace MidiLyricEditor.Models;

/// <summary>
/// A single timed lyric syllable ready for playback and rendering.
/// <see cref="Start"/> and <see cref="Duration"/> are in <b>milliseconds</b>,
/// matching the rest of the system (converted from seconds during import).
/// </summary>
public class Note
{
    public double Start    { get; set; }
    public double Duration { get; set; }
    public double End      => Start + Duration;
    public string Text     { get; set; } = "";
}
