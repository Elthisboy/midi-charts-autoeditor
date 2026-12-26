using System.ComponentModel;
using System.Runtime.CompilerServices;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

public enum LyricHighlight { None, Previous, Current, Next }

/// <summary>
/// One row in the lyrics grid — a view over a <see cref="VocalNote"/>.
/// Editing the time moves the note (duration preserved); editing the text
/// changes the note's lyric. The note is the single source of truth.
/// </summary>
public class LyricEntryViewModel : INotifyPropertyChanged
{
    private LyricHighlight _highlight;

    public LyricEntryViewModel(VocalNote note)
    {
        Note = note;
    }

    public VocalNote Note { get; }

    /// <summary>Start time in ms — used for sorting and playback tracking.</summary>
    public double StartMs => Note.StartMs;

    public double EndMs => Note.EndMs;

    /// <summary>"M:SS.mmm". Setting it moves the note keeping its duration.</summary>
    public string FormattedTime
    {
        get => MidiLyricService.FormatMs(Note.StartMs);
        set
        {
            if (!TryParseMs(value, out var ms)) { OnPropertyChanged(); return; }   // reject, refresh display
            SetStartMs(ms);
        }
    }

    public void SetStartMs(double ms)
    {
        double dur = Math.Max(10, Note.EndMs - Note.StartMs);
        Note.StartMs = Math.Max(0, ms);
        Note.EndMs   = Note.StartMs + dur;
        OnPropertyChanged(nameof(FormattedTime));
        OnPropertyChanged(nameof(StartMs));
        OnPropertyChanged(nameof(EndMs));
        OnPropertyChanged(nameof(DurationLabel));
    }

    public string Text
    {
        get => Note.Text;
        set { Note.Text = value ?? ""; OnPropertyChanged(); }
    }

    public int Pitch
    {
        get => Note.MidiPitch;
        set { Note.MidiPitch = Math.Clamp(value, 0, 127); OnPropertyChanged(); OnPropertyChanged(nameof(PitchLabel)); }
    }

    public string PitchLabel => PitchName(Note.MidiPitch);

    public string DurationLabel => $"{Note.EndMs - Note.StartMs:F0}";

    public LyricHighlight Highlight
    {
        get => _highlight;
        set { _highlight = value; OnPropertyChanged(); }
    }

    /// <summary>Which voice this note belongs to (V0, V1, V2).</summary>
    public VoiceId Voice
    {
        get => Note.Voice;
        set { Note.Voice = value; OnPropertyChanged(); OnPropertyChanged(nameof(VoiceLabel)); }
    }

    /// <summary>Short display label for the voice column.</summary>
    public string VoiceLabel => VoiceConfig.GetShortLabel(Note.Voice);

    /// <summary>Re-fires every bound property — call after the underlying note was mutated elsewhere.</summary>
    public void RefreshAll()
    {
        OnPropertyChanged(nameof(FormattedTime));
        OnPropertyChanged(nameof(StartMs));
        OnPropertyChanged(nameof(EndMs));
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Pitch));
        OnPropertyChanged(nameof(PitchLabel));
        OnPropertyChanged(nameof(DurationLabel));
        OnPropertyChanged(nameof(Voice));
        OnPropertyChanged(nameof(VoiceLabel));
    }

    private static readonly string[] NoteNames =
        ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    public static string PitchName(int pitch) =>
        $"{NoteNames[((pitch % 12) + 12) % 12]}{pitch / 12 - 1}";

    /// <summary>Parses "M:SS.mmm" (also accepts "SS.mmm" or plain ms). Returns false on bad input.</summary>
    public static bool TryParseMs(string? s, out double ms)
    {
        ms = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();

        var parts = s.Split(':');
        if (parts.Length == 2
            && int.TryParse(parts[0], out var min)
            && double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var sec))
        {
            ms = min * 60_000.0 + sec * 1000.0;
            return ms >= 0;
        }
        if (parts.Length == 1
            && double.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var v))
        {
            // "12.345" → seconds; "12345" → ms
            ms = s.Contains('.') ? v * 1000.0 : v;
            return ms >= 0;
        }
        return false;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
