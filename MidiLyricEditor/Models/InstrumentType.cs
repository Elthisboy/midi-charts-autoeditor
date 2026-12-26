using System.Windows.Media;

namespace MidiLyricEditor.Models;

public enum InstrumentType { Guitar, Bass, Drums, Keys }

/// <summary>Chart difficulty level, matching Clone Hero / YARG convention.</summary>
public enum Difficulty { Easy, Medium, Hard, Expert }

/// <summary>Static metadata: lane names, lane colours, and note colour per instrument.</summary>
public static class InstrumentMeta
{
    public static string[] LaneNames(InstrumentType t) => t switch
    {
        InstrumentType.Guitar => ["Verde", "Rojo", "Amarillo", "Azul", "Naranja"],
        InstrumentType.Bass   => ["Verde", "Rojo", "Amarillo", "Azul", "Naranja"],
        // pro drums (MIDI 96–100): kick, red (snare), yellow, blue, green — yellow / blue / green are a cymbal
        // or, with a tom marker, a tom; the 6th lane only exists in five-lane charts
        InstrumentType.Drums  => ["Bombo", "Rojo (caja)", "Amarillo", "Azul", "Verde", "5.º pad"],
        InstrumentType.Keys   => ["Verde", "Rojo", "Amarillo", "Azul", "Naranja"],
        _                     => ["Carril 1"],
    };

    /// <summary>Name shown in the track list and in the messages (the UI is in Spanish).</summary>
    public static string DisplayName(InstrumentType t) => t switch
    {
        InstrumentType.Guitar => "Guitarra",
        InstrumentType.Bass   => "Bajo",
        InstrumentType.Drums  => "Batería",
        InstrumentType.Keys   => "Teclado",
        _                     => t.ToString(),
    };

    /// <summary>Accent colour used to fill notes for a given instrument.</summary>
    public static Color NoteColor(InstrumentType t) => t switch
    {
        InstrumentType.Guitar => Color.FromRgb( 30, 160, 230),  // blue
        InstrumentType.Bass   => Color.FromRgb(220, 120,  20),  // orange
        InstrumentType.Drums  => Color.FromRgb(210,  50,  50),  // red
        InstrumentType.Keys   => Color.FromRgb(160,  80, 220),  // purple
        _                     => Color.FromRgb(150, 150, 150),
    };

    /// <summary>
    /// Per-lane accent colours used in YARG (game-style vertical) mode.
    /// Guitar/Bass/Keys follow the standard GH/RB colour scheme.
    /// Drums follow pro drums as YARG / Rock Band show them: Kick=Orange, Red, Yellow, Blue, Green (MIDI
    /// 96–100; before v1.17 blue and green were swapped here), Purple for a five-lane chart's 5th pad.
    /// </summary>
    public static Color[] YargLaneColors(InstrumentType t) => t switch
    {
        InstrumentType.Guitar or InstrumentType.Bass or InstrumentType.Keys =>
        [
            Color.FromRgb( 60, 205,  95),   // Green
            Color.FromRgb(235,  70,  80),   // Red
            Color.FromRgb(245, 205,  50),   // Yellow
            Color.FromRgb( 60, 130, 245),   // Blue
            Color.FromRgb(245, 140,  50),   // Orange
        ],
        InstrumentType.Drums =>
        [
            Color.FromRgb(245, 140,  50),   // Orange  (Kick)
            Color.FromRgb(235,  70,  80),   // Red     (snare)
            Color.FromRgb(245, 205,  50),   // Yellow
            Color.FromRgb( 60, 130, 245),   // Blue
            Color.FromRgb( 60, 205,  95),   // Green
            Color.FromRgb(170,  90, 235),   // Purple  (5th pad, five-lane charts)
        ],
        _ => [Color.FromRgb(150, 150, 150)],
    };

    /// <summary>Lighter tint used for selected notes.</summary>
    public static Color NoteColorSelected(InstrumentType t) => t switch
    {
        InstrumentType.Guitar => Color.FromRgb( 90, 200, 255),
        InstrumentType.Bass   => Color.FromRgb(255, 175,  60),
        InstrumentType.Drums  => Color.FromRgb(255, 100, 100),
        InstrumentType.Keys   => Color.FromRgb(200, 140, 255),
        _                     => Color.FromRgb(200, 200, 200),
    };
}
