using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MidiLyricEditor.Models;

/// <summary>What a marker span on an instrument track means in the game.</summary>
public enum PhraseKind
{
    /// <summary>Star Power / Overdrive phrase (MIDI note 116): hitting every note in it charges the meter.</summary>
    StarPower,
    /// <summary>Solo section (note 103): the game shows the percentage and gives a bonus.</summary>
    Solo,
    /// <summary>Drum activation fill (notes 120–124): where the drummer can activate Star Power.</summary>
    DrumFill,
}

/// <summary>A marker span (star power, solo, drum fill) on an instrument track; shared by all difficulties.</summary>
public class InstrumentPhrase : INotifyPropertyChanged
{
    private double _startMs, _endMs;
    private PhraseKind _kind;

    public PhraseKind Kind { get => _kind; set { _kind = value; OnPropertyChanged(); } }
    public double StartMs { get => _startMs; set { _startMs = Math.Max(0, value); OnPropertyChanged(); } }
    public double EndMs { get => _endMs; set { _endMs = Math.Max(0, value); OnPropertyChanged(); } }
    public double DurationMs => Math.Max(0, _endMs - _startMs);

    /// <summary>Original ticks / ms when read from the file (-1 / NaN for new phrases).</summary>
    public long SourceStartTick { get; set; } = -1;
    public long SourceEndTick { get; set; } = -1;
    public double SourceStartMs { get; set; } = double.NaN;
    public double SourceEndMs { get; set; } = double.NaN;

    public bool Contains(double ms) => ms >= _startMs && ms < _endMs;
    public bool Overlaps(double startMs, double endMs) => startMs < _endMs && endMs > _startMs;

    public InstrumentPhrase Clone() => new()
    {
        Kind = Kind, StartMs = StartMs, EndMs = EndMs,
        SourceStartTick = SourceStartTick, SourceEndTick = SourceEndTick, SourceStartMs = SourceStartMs, SourceEndMs = SourceEndMs,
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
