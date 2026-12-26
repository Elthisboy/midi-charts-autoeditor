using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MidiLyricEditor.Models;

/// <summary>
/// One instrument track — owns its notes (split by difficulty) and display state.
/// </summary>
public class InstrumentTrack : INotifyPropertyChanged
{
    private bool       _isVisible        = true;
    private bool       _isActive;
    private Difficulty _activeDifficulty = Difficulty.Expert;

    public InstrumentType Instrument { get; }

    /// <summary>Display name shown in the track list (e.g. «Guitarra»).</summary>
    public string Name { get; }

    /// <summary>Lane label strings for this instrument (read-only metadata).</summary>
    public string[] LaneNames { get; }

    public int LaneCount => LaneNames.Length;

    /// <summary>
    /// All notes keyed by difficulty.  Each value is a live <see cref="ObservableCollection{T}"/>
    /// so the lane control can subscribe to all four independently.
    /// </summary>
    public Dictionary<Difficulty, ObservableCollection<InstrumentNote>> NotesByDifficulty { get; } =
        Enum.GetValues<Difficulty>().ToDictionary(d => d, _ => new ObservableCollection<InstrumentNote>());

    /// <summary>
    /// Notes for the currently active difficulty.
    /// Bindings (e.g. the track-list note-count label) use this property.
    /// Changes when <see cref="ActiveDifficulty"/> is set.
    /// </summary>
    public ObservableCollection<InstrumentNote> Notes => NotesByDifficulty[_activeDifficulty];

    /// <summary>Star power / solo / drum-fill spans of the track (one set for every difficulty).</summary>
    public ObservableCollection<InstrumentPhrase> Phrases { get; } = [];

    /// <summary>The phrases as they were read from the file (kind + ticks); markers are rewritten only when they differ.</summary>
    public string SourcePhraseKey { get; set; } = "";

    public IEnumerable<InstrumentPhrase> PhrasesOf(PhraseKind kind) => Phrases.Where(p => p.Kind == kind);

    /// <summary>
    /// Which difficulty is currently displayed and edited.
    /// Changing this also fires <see cref="PropertyChanged"/> for <c>Notes</c>
    /// so the lane control's <c>OnTrackPropChanged</c> triggers a repaint.
    /// </summary>
    public Difficulty ActiveDifficulty
    {
        get => _activeDifficulty;
        set
        {
            if (_activeDifficulty == value) return;
            _activeDifficulty = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Notes));
        }
    }

    /// <summary>Whether this track is rendered in the grid.</summary>
    public bool IsVisible
    {
        get => _isVisible;
        set { _isVisible = value; OnPropertyChanged(); }
    }

    /// <summary>Whether this track receives edits (only one track is active at a time).</summary>
    public bool IsActive
    {
        get => _isActive;
        set { _isActive = value; OnPropertyChanged(); }
    }

    public InstrumentTrack(InstrumentType instrument, string? name = null)
    {
        Instrument = instrument;
        Name       = name ?? InstrumentMeta.DisplayName(instrument);
        LaneNames  = InstrumentMeta.LaneNames(instrument);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
