using MidiLyricEditor.Services;
using System.Windows.Media;

namespace MidiLyricEditor.Models;

/// <summary>Static metadata and display configuration for each voice.</summary>
public static class VoiceConfig
{
    /// <summary>MIDI track names per YARG / Clone Hero convention.</summary>
    public static readonly IReadOnlyDictionary<VoiceId, string[]> TrackNames = new Dictionary<VoiceId, string[]>
    {
        [VoiceId.Main]     = ["PART VOCALS", "Vocals"],
        [VoiceId.Harmony1] = ["HARM1", "PART HARM1"],
        [VoiceId.Harmony2] = ["HARM2", "PART HARM2"],
        [VoiceId.Harmony3] = ["HARM3", "PART HARM3"],
    };

    public static string GetPrimaryTrackName(VoiceId voice) => voice switch
    {
        VoiceId.Harmony1 => "HARM1",
        VoiceId.Harmony2 => "HARM2",
        VoiceId.Harmony3 => "HARM3",
        _                => "PART VOCALS",
    };

    public static string GetLabel(VoiceId voice) => voice switch
    {
        VoiceId.Main     => L.T("V0 — Voz principal (PART VOCALS)"),
        VoiceId.Harmony1 => L.T("V1 — Armonía 1 (HARM1)"),
        VoiceId.Harmony2 => L.T("V2 — Armonía 2 (HARM2)"),
        VoiceId.Harmony3 => L.T("V3 — Armonía 3 (HARM3)"),
        _                => "?",
    };

    public static string GetShortLabel(VoiceId voice) => voice switch
    {
        VoiceId.Main     => "V0",
        VoiceId.Harmony1 => "V1",
        VoiceId.Harmony2 => "V2",
        VoiceId.Harmony3 => "V3",
        _                => "V?",
    };

    /// <summary>Theme colour per voice (highway, grid, piano roll).</summary>
    public static Color GetColor(VoiceId voice) => voice switch
    {
        VoiceId.Main     => Color.FromRgb(0, 180, 255),    // blue
        VoiceId.Harmony1 => Color.FromRgb(255, 80, 80),    // red
        VoiceId.Harmony2 => Color.FromRgb(255, 200, 50),   // gold
        VoiceId.Harmony3 => Color.FromRgb(90, 220, 130),   // green
        _                => Colors.White,
    };

    public static Color GetTintColor(VoiceId voice, byte alpha = 30)
    {
        var c = GetColor(voice);
        return Color.FromArgb(alpha, c.R, c.G, c.B);
    }
}
