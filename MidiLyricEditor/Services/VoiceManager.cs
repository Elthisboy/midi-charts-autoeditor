using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using MidiLyricEditor.Models;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor.Services;

/// <summary>
/// Voice editing modes.
/// </summary>
public enum VoiceMode
{
    /// <summary>Single voice (V0 only) — backward-compatible default.</summary>
    Single,

    /// <summary>Harmony mode — one voice visible at a time, selected by the V0/V1/V2 buttons.</summary>
    Harmony,

    /// <summary>All harmonies (V1, V2, V3) visible simultaneously.
    /// Events keep their own VoiceId; clicking a row makes it the active edit target.</summary>
    HarmonyDual
}

/// <summary>
/// Manages voice state: mode, active voice selection, filtering, linked editing,
/// and voice-level operations (duplicate, merge, mute/solo).
/// Lives inside MainViewModel and coordinates between the master Events collection
/// and the per-voice filtered views.
/// </summary>
public class VoiceManager : INotifyPropertyChanged
{
    private VoiceMode _mode = VoiceMode.Single;
    private VoiceId _activeVoice = VoiceId.Main;
    private bool _linkedEditing;

    public VoiceManager()
    {
        Voices =
        [
            new VoiceViewModel(VoiceId.Main),
            new VoiceViewModel(VoiceId.Harmony1),
            new VoiceViewModel(VoiceId.Harmony2),
            new VoiceViewModel(VoiceId.Harmony3),
        ];

        // Forward mute/solo changes to recalculate visibility
        foreach (var v in Voices)
            v.PropertyChanged += OnVoicePropertyChanged;
    }

    // ── Properties ────────────────────────────────────────────────────

    /// <summary>All four voice slots (index = (int)VoiceId).</summary>
    public VoiceViewModel[] Voices { get; }

    /// <summary>Current editing mode.</summary>
    public VoiceMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsHarmonyMode));
            OnPropertyChanged(nameof(IsDualMode));
            OnPropertyChanged(nameof(ModeLabel));
            ModeChanged?.Invoke();
        }
    }

    /// <summary>True for any mode that involves harmony tracks (Harmony or HarmonyDual).</summary>
    public bool IsHarmonyMode => _mode is VoiceMode.Harmony or VoiceMode.HarmonyDual;
    public bool IsDualMode    => _mode == VoiceMode.HarmonyDual;

    public string ModeLabel => _mode switch
    {
        VoiceMode.Single      => L.T("Única"),
        VoiceMode.Harmony     => L.T("Armonías"),
        VoiceMode.HarmonyDual => "V1+V2+V3",
        _                     => "Single"
    };

    /// <summary>The voice currently being edited/viewed.</summary>
    public VoiceId ActiveVoice
    {
        get => _activeVoice;
        set
        {
            if (_activeVoice == value) return;
            _activeVoice = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveVoiceLabel));
            ActiveVoiceChanged?.Invoke();
        }
    }

    public string ActiveVoiceLabel => VoiceConfig.GetShortLabel(_activeVoice);

    /// <summary>
    /// When true, edits to the active voice are mirrored to all visible voices.
    /// Useful for adjusting timing across all parts simultaneously.
    /// </summary>
    public bool LinkedEditing
    {
        get => _linkedEditing;
        set { _linkedEditing = value; OnPropertyChanged(); }
    }

    // ── Events ────────────────────────────────────────────────────────

    /// <summary>Raised when Mode changes — MainViewModel rebuilds filtered view.</summary>
    public event Action? ModeChanged;

    /// <summary>Raised when ActiveVoice changes — MainViewModel re-filters.</summary>
    public event Action? ActiveVoiceChanged;

    /// <summary>Raised when mute/solo changes — MainViewModel re-filters.</summary>
    public event Action? VisibilityChanged;

    // ── Query ─────────────────────────────────────────────────────────

    /// <summary>
    /// Returns whether an event with the given VoiceId should be visible
    /// given the current mode, active voice, and mute/solo state.
    /// </summary>
    public bool IsEventVisible(VoiceId voice)
    {
        switch (_mode)
        {
            case VoiceMode.Single:
                return voice == VoiceId.Main;

            case VoiceMode.Harmony:
                // Only the active voice, then fall through for mute/solo check
                if (voice != _activeVoice) return false;
                break;

            case VoiceMode.HarmonyDual:
                // V0 never shows in dual mode; V1+V2 both show (subject to mute/solo)
                if (voice == VoiceId.Main) return false;
                break;
        }

        // Shared mute/solo logic for Harmony and HarmonyDual
        bool anySolo = Voices.Any(v => v.IsSolo);
        var voiceVm = Voices[(int)voice];
        if (voiceVm.IsMuted) return false;
        if (anySolo && !voiceVm.IsSolo) return false;
        return true;
    }

    /// <summary>
    /// Returns whether the given voice is the one currently being edited.
    /// In dual mode both V1 and V2 qualify; otherwise only the active voice.
    /// </summary>
    public bool IsActiveVoice(VoiceId voice)
    {
        return _mode switch
        {
            VoiceMode.Single      => voice == VoiceId.Main,
            VoiceMode.HarmonyDual => voice != VoiceId.Main,
            _                     => voice == _activeVoice
        };
    }

    /// <summary>
    /// Returns all voices that should receive an edit operation.
    /// If linked editing is on, returns all visible voices; otherwise just the active one.
    /// </summary>
    public IEnumerable<VoiceId> GetEditTargetVoices()
    {
        if (_mode == VoiceMode.Single)
        {
            yield return VoiceId.Main;
            yield break;
        }

        if (_linkedEditing)
        {
            // Linked: return all currently visible voices
            foreach (var v in Voices)
                if (IsEventVisible(v.Id))
                    yield return v.Id;
        }
        else
        {
            // Non-linked: only the actively selected voice (click-to-select in dual mode)
            yield return _activeVoice;
        }
    }

    // ── Voice operations ──────────────────────────────────────────────

    /// <summary>
    /// Returns copies of every note of <paramref name="sourceVoice"/> re-tagged as
    /// <paramref name="targetVoice"/>. Caller adds them to the model.
    /// </summary>
    public static List<VocalNote> DuplicateVoice(
        IEnumerable<VocalNote> notes, VoiceId sourceVoice, VoiceId targetVoice)
    {
        return notes
            .Where(n => n.Voice == sourceVoice)
            .Select(n => { var c = n.Clone(); c.Voice = targetVoice; c.SourceTick = -1; return c; })
            .ToList();
    }

    /// <summary>Updates HasData on each voice based on current events.</summary>
    public void RefreshVoiceData(IEnumerable<LyricEntryViewModel> allEvents)
    {
        var counts = new int[4];
        foreach (var e in allEvents)
            counts[(int)e.Voice]++;

        for (int i = 0; i < 4; i++)
            Voices[i].HasData = counts[i] > 0;
    }

    // ── Internal ──────────────────────────────────────────────────────

    private void OnVoicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VoiceViewModel.IsMuted) or nameof(VoiceViewModel.IsSolo))
            VisibilityChanged?.Invoke();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
