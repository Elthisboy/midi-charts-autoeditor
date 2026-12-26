using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MidiLyricEditor.Models;

/// <summary>
/// Mutable note model for the interactive piano roll editor.
/// Unlike <see cref="VocalNote"/> (read from MIDI), this is designed for real-time editing:
/// every property fires PropertyChanged so the control can redraw on any mutation.
/// </summary>
public class PianoRollNote : INotifyPropertyChanged
{
    private VoiceId _voice = VoiceId.Main;
    private double  _startMs;
    private double  _durationMs = 250;
    private int     _pitch = 60;       // MIDI pitch: 60 = C4 (middle C)
    private string  _lyric = "";
    private bool    _isSelected;

    public VoiceId Voice
    {
        get => _voice;
        set { _voice = value; OnPropertyChanged(); }
    }

    public double StartMs
    {
        get => _startMs;
        set { _startMs = Math.Max(0, value); OnPropertyChanged(); OnPropertyChanged(nameof(EndMs)); }
    }

    /// <summary>Must be at least 10 ms.</summary>
    public double DurationMs
    {
        get => _durationMs;
        set { _durationMs = Math.Max(10, value); OnPropertyChanged(); OnPropertyChanged(nameof(EndMs)); }
    }

    public double EndMs => _startMs + _durationMs;

    /// <summary>MIDI pitch 0–127.</summary>
    public int Pitch
    {
        get => _pitch;
        set { _pitch = Math.Clamp(value, 0, 127); OnPropertyChanged(); }
    }

    public string Lyric
    {
        get => _lyric;
        set { _lyric = value ?? ""; OnPropertyChanged(); }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    /// <summary>Deep copy — IsSelected is not carried over.</summary>
    public PianoRollNote Clone() => new()
    {
        Voice      = Voice,
        StartMs    = StartMs,
        DurationMs = DurationMs,
        Pitch      = Pitch,
        Lyric      = Lyric,
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
