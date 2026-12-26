using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// Tracks per-voice UI state: mute, solo, visibility, color.
/// </summary>
public class VoiceViewModel : INotifyPropertyChanged
{
    private bool _isMuted;
    private bool _isSolo;
    private bool _hasData;

    public VoiceViewModel(VoiceId id)
    {
        Id = id;
        Label = VoiceConfig.GetLabel(id);
        ShortLabel = VoiceConfig.GetShortLabel(id);
        Color = new SolidColorBrush(VoiceConfig.GetColor(id));
        Color.Freeze();
        TintColor = new SolidColorBrush(VoiceConfig.GetTintColor(id, 40));
        TintColor.Freeze();
    }

    public VoiceId Id { get; }
    public string Label { get; }
    public string ShortLabel { get; }
    public SolidColorBrush Color { get; }
    public SolidColorBrush TintColor { get; }

    /// <summary>True if this voice has any events loaded from the MIDI file.</summary>
    public bool HasData
    {
        get => _hasData;
        set { _hasData = value; OnPropertyChanged(); }
    }

    /// <summary>Muted voices are hidden from playback highlight and highway.</summary>
    public bool IsMuted
    {
        get => _isMuted;
        set { _isMuted = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsVisible)); }
    }

    /// <summary>When any voice is solo'd, only solo'd voices are visible.</summary>
    public bool IsSolo
    {
        get => _isSolo;
        set { _isSolo = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsVisible)); }
    }

    /// <summary>
    /// Effective visibility: visible if not muted, and if any voice is solo'd,
    /// only solo'd voices are visible. Computed by VoiceManager.
    /// </summary>
    public bool IsVisible => !_isMuted;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
