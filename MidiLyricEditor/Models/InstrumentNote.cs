using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MidiLyricEditor.Models;

/// <summary>
/// A single note in an instrument track.
/// Lane is 0-based: 0 = top lane (e.g. Green for guitar, Kick for drums).
/// Fires PropertyChanged on every mutation so the lane control can redraw immediately.
/// </summary>
public class InstrumentNote : INotifyPropertyChanged
{
    private double           _startMs;
    private double           _durationMs = 250;
    private int              _velocity   = 100;
    private int              _lane;
    private bool             _isSelected;
    private bool             _isHopo;
    private bool             _isGhost;

    /// <summary>Note start time in milliseconds.</summary>
    public double StartMs
    {
        get => _startMs;
        set { _startMs = Math.Max(0, value); OnPropertyChanged(); OnPropertyChanged(nameof(EndMs)); }
    }

    /// <summary>Note duration in milliseconds (≥ 0; editors enforce their own minimum when dragging).</summary>
    public double DurationMs
    {
        get => _durationMs;
        set { _durationMs = Math.Max(0, value); OnPropertyChanged(); OnPropertyChanged(nameof(EndMs)); OnPropertyChanged(nameof(IsSustain)); }
    }

    public double EndMs => _startMs + _durationMs;

    /// <summary>True when DurationMs > 200 ms — qualifies as a sustained note.</summary>
    public bool IsSustain => _durationMs > 200.0;

    /// <summary>Hammer-On / Pull-Off flag (used in YARG mode display).</summary>
    public bool IsHopo
    {
        get => _isHopo;
        set { _isHopo = value; if (value) IsStrum = false; OnPropertyChanged(); }
    }

    /// <summary>HOPO state as loaded from the file; used to detect user changes on save.</summary>
    public bool SourceHopo { get; set; }

    /// <summary>
    /// Forced strum (MIDI marker base + 6): so close to the note before that the game would make it a
    /// HOPO by itself, but it has to be strummed. A note that <see cref="IsHopo"/> is never one.
    /// </summary>
    public bool IsStrum { get; set; }

    /// <summary>Strum state as loaded from the file; the markers are only rewritten when a note changed.</summary>
    public bool SourceStrum { get; set; }

    /// <summary>
    /// Pro drums: the yellow / blue / green pad (lanes 2–4) is a tom instead of a cymbal
    /// (MIDI tom markers 110–112). Ignored for other instruments and lanes.
    /// </summary>
    public bool IsTom
    {
        get => _isTom;
        set { _isTom = value; OnPropertyChanged(); }
    }
    private bool _isTom;

    /// <summary>Tom state as loaded from the file; markers are only rewritten when a note changed.</summary>
    public bool SourceTom { get; set; }

    /// <summary>Note-on velocity as loaded (100 for new notes). Drums: 1 = ghost, 127 = accent.</summary>
    public int Velocity
    {
        get => _velocity;
        set { _velocity = Math.Clamp(value, 1, 127); OnPropertyChanged(); }
    }

    /// <summary>Original ticks/ms when read from the file (-1 / NaN for editor-created notes).</summary>
    public long   SourceStartTick { get; set; } = -1;
    public long   SourceEndTick   { get; set; } = -1;
    public double SourceStartMs   { get; set; } = double.NaN;
    public double SourceEndMs     { get; set; } = double.NaN;

    /// <summary>Ghost note flag — rendered at reduced opacity in YARG mode.</summary>
    public bool IsGhost
    {
        get => _isGhost;
        set { _isGhost = value; OnPropertyChanged(); }
    }

    /// <summary>0-based lane index. 0 = topmost lane in the grid.</summary>
    public int Lane
    {
        get => _lane;
        set { _lane = Math.Max(0, value); OnPropertyChanged(); }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    // ── Transient hit-animation state ─────────────────────────────────
    // Not serialised, not cloned, not part of undo history.
    // IsHit is stamped by YargEditorViewModel.CheckHitNotes when the playhead
    // crosses this note.  OnAnimTick advances HitAnimProgress and clears IsHit
    // when the animation completes — OnRender never mutates these fields.

    /// <summary>True while the hit-pop animation is running.</summary>
    public bool IsHit { get; set; }

    /// <summary>
    /// Animation progress in [0, 1].  Advanced by the AnimationTicker at ~16 ms
    /// intervals; the renderer reads this value but never writes it.
    /// </summary>
    public double HitAnimProgress { get; set; }

    public InstrumentNote Clone() => new()
    {
        StartMs    = StartMs,
        DurationMs = DurationMs,
        Lane       = Lane,
        IsHopo     = IsHopo,
        SourceHopo = SourceHopo,
        IsStrum    = IsStrum,
        SourceStrum = SourceStrum,
        IsTom      = IsTom,
        SourceTom  = SourceTom,
        IsGhost    = IsGhost,
        Velocity   = Velocity,
        SourceStartTick = SourceStartTick, SourceEndTick = SourceEndTick,
        SourceStartMs   = SourceStartMs,   SourceEndMs   = SourceEndMs,
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
