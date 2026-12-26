namespace MidiLyricEditor.Models;

/// <summary>
/// One sung note with its lyric — the single source of truth for vocal data.
/// The lyrics grid, the highway and the piano roll are all views over these.
/// Times are in milliseconds; conversion to MIDI ticks happens on save.
/// </summary>
public class VocalNote
{
    public double StartMs { get; set; }
    public double EndMs { get; set; }
    public int MidiPitch { get; set; } = 60;
    public string Text { get; set; } = "";

    /// <summary>Which voice this note belongs to.</summary>
    public VoiceId Voice { get; set; } = VoiceId.Main;

    /// <summary>Note-on velocity (1–127). Preserved from the file; 100 for new notes.</summary>
    public int Velocity { get; set; } = 100;

    /// <summary>Original start tick when read from the file; -1 for notes created in the editor.</summary>
    public long SourceTick { get; set; } = -1;
    public long SourceEndTick { get; set; } = -1;
    public double SourceStartMs { get; set; } = double.NaN;
    public double SourceEndMs { get; set; } = double.NaN;

    public double DurationMs => EndMs - StartMs;

    public VocalNote Clone() => new()
    {
        StartMs = StartMs, EndMs = EndMs, MidiPitch = MidiPitch,
        Text = Text, Voice = Voice, Velocity = Velocity,
        SourceTick = SourceTick, SourceEndTick = SourceEndTick,
        SourceStartMs = SourceStartMs, SourceEndMs = SourceEndMs,
    };
}
