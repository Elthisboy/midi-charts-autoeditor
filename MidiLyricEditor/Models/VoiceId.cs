namespace MidiLyricEditor.Models;

/// <summary>
/// Identifies a vocal voice. Maps to YARG / Clone Hero / Rock Band track names:
///   V0 = PART VOCALS (lead), V1 = HARM1, V2 = HARM2, V3 = HARM3.
/// In YARG harmonies, HARM1 is normally a copy of the lead; HARM2/HARM3 are the
/// second and third singers.
/// </summary>
public enum VoiceId
{
    Main     = 0,
    Harmony1 = 1,
    Harmony2 = 2,
    Harmony3 = 3,
}

public static class VoiceIds
{
    public static readonly VoiceId[] All = [VoiceId.Main, VoiceId.Harmony1, VoiceId.Harmony2, VoiceId.Harmony3];
    public static readonly VoiceId[] Harmonies = [VoiceId.Harmony1, VoiceId.Harmony2, VoiceId.Harmony3];
    public static bool IsHarmony(this VoiceId v) => v != VoiceId.Main;
}
