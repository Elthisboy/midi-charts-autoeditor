namespace MidiLyricEditor.Models;

public class LyricEntry
{
    public long AbsoluteTime { get; set; }
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatted timestamp for display (e.g. "1:23.456").
    /// Set by the service layer after tempo-based conversion.
    /// </summary>
    public string FormattedTime { get; set; } = string.Empty;

    /// <summary>
    /// Which vocal voice this event belongs to.
    /// Default = Main (V0) for backward compatibility.
    /// </summary>
    public VoiceId Voice { get; set; } = VoiceId.Main;
}
