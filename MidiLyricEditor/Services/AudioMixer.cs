using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MidiLyricEditor.Services;

/// <summary>One channel strip of the mixer: a stem file (song, vocals, guitar…).</summary>
public sealed class MixerChannel : INotifyPropertyChanged
{
    private float _volume = 1f;
    private bool _isMuted;
    private bool _isSolo;

    public MixerChannel(string name)
    {
        Name = name;
        Label = StemLabel(name);
    }

    /// <summary>Stem file name without extension, lower case ("vocals").</summary>
    public string Name { get; }

    /// <summary>Spanish display name ("Voz").</summary>
    public string Label { get; }

    /// <summary>Linear fader position 0–1 (a square curve is applied for the ear).</summary>
    public float Volume
    {
        get => _volume;
        set
        {
            value = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(value - _volume) < 0.0001f) return;
            _volume = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(VolumeLabel));
            AudioMixer.RaiseChanged();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set { if (_isMuted == value) return; _isMuted = value; OnPropertyChanged(); AudioMixer.RaiseChanged(); }
    }

    public bool IsSolo
    {
        get => _isSolo;
        set { if (_isSolo == value) return; _isSolo = value; OnPropertyChanged(); AudioMixer.RaiseChanged(); }
    }

    public string VolumeLabel => $"{Math.Round(_volume * 100)} %";

    /// <summary>True when another channel's solo silences this one.</summary>
    public bool IsDimmedBySolo => !_isSolo && AudioMixer.AnySolo;

    internal void NotifySoloState() => OnPropertyChanged(nameof(IsDimmedBySolo));

    public void Reset()
    {
        _volume = 1f; _isMuted = false; _isSolo = false;
        OnPropertyChanged(nameof(Volume)); OnPropertyChanged(nameof(VolumeLabel));
        OnPropertyChanged(nameof(IsMuted)); OnPropertyChanged(nameof(IsSolo));
    }

    public static string StemLabel(string name) => name.ToLowerInvariant() switch
    {
        "song"    => L.T("Canción"),
        "vocals"  => L.T("Voz"),
        "vocals_1" => L.T("Voz 1"),
        "vocals_2" => L.T("Voz 2"),
        "guitar"  => L.T("Guitarra"),
        "bass"    => L.T("Bajo"),
        "rhythm"  => L.T("Ritmo"),
        "drums"   => L.T("Batería"),
        "drums_1" => L.T("Bombo"),
        "drums_2" => L.T("Caja"),
        "drums_3" => L.T("Toms"),
        "drums_4" => L.T("Platillos"),
        "keys"    => L.T("Teclado"),
        "crowd"   => L.T("Público"),
        "lead"    => L.T("Principal (IA)"),
        "backing" => L.T("Coros (IA)"),
        "strum_drums"  => L.T("Batería (IA)"),
        "strum_bass"   => L.T("Bajo (IA)"),
        "strum_guitar" => L.T("Guitarra (IA)"),
        "strum_keys"   => L.T("Teclado (IA)"),
        "strum_other"  => L.T("Otros (IA)"),
        _         => name,
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Application-wide mixer state (mute / solo / volume per stem). Every
/// <see cref="AudioPlaybackService"/> — the main window and the secondary editors,
/// which open the same stems — applies these gains, so all windows sound the same.
/// </summary>
public static class AudioMixer
{
    public static ObservableCollection<MixerChannel> Channels { get; } = [];

    /// <summary>Raised on the UI thread whenever any channel changes.</summary>
    public static event Action? Changed;

    public static bool AnySolo => Channels.Any(c => c.IsSolo);

    private static float _masterVolume = 1f;
    private static bool _masterMuted;

    /// <summary>Master fader (linear 0–1) shared by every player: main window and editors.</summary>
    public static float MasterVolume
    {
        get => _masterVolume;
        set { value = Math.Clamp(value, 0f, 1f); if (Math.Abs(value - _masterVolume) < 0.0001f) return; _masterVolume = value; Changed?.Invoke(); }
    }

    public static bool MasterMuted
    {
        get => _masterMuted;
        set { if (_masterMuted == value) return; _masterMuted = value; Changed?.Invoke(); }
    }

    internal static void RaiseChanged()
    {
        foreach (var c in Channels) c.NotifySoloState();
        Changed?.Invoke();
    }

    /// <summary>
    /// Makes the channel list match the loaded stems. Channels that keep their name keep
    /// their settings (reloading the same song, or opening a secondary editor).
    /// </summary>
    public static void Configure(IEnumerable<string> stemNames)
    {
        var names = stemNames.Select(n => n.ToLowerInvariant()).Distinct().ToList();
        for (int i = Channels.Count - 1; i >= 0; i--)
            if (!names.Contains(Channels[i].Name)) Channels.RemoveAt(i);
        foreach (var n in names)
            if (Find(n) is null) Channels.Add(new MixerChannel(n));
        // keep the same order as the stems
        for (int i = 0; i < names.Count; i++)
        {
            int at = Channels.IndexOf(Find(names[i])!);
            if (at != i) Channels.Move(at, i);
        }
        RaiseChanged();
    }

    public static MixerChannel? Find(string name)
    {
        name = name.ToLowerInvariant();
        return Channels.FirstOrDefault(c => c.Name == name);
    }

    /// <summary>
    /// A stem the generators separated inside the song's work folder: the voices of the vocal generator
    /// (lead.wav / backing.wav) and the instruments of the chart generator (strum_drums.wav…).
    /// They are not part of the song, so they never count as «Música» and they start muted.
    /// </summary>
    public static bool IsAiStem(string name) =>
        name.Equals("lead", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("backing", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("strum_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds a channel for an extra stem an editor loads (the AI-separated voices) without touching
    /// the song's own channels; AI voices start muted so the song sounds as before until asked for.
    /// </summary>
    public static MixerChannel Ensure(string name)
    {
        var ch = Find(name);
        if (ch is not null) return ch;
        ch = new MixerChannel(name.ToLowerInvariant());
        if (IsAiStem(name)) ch.IsMuted = true;
        Channels.Add(ch);
        RaiseChanged();
        return ch;
    }

    /// <summary>Gain (0–1, perceptual) to apply to a stem right now.</summary>
    public static float GainFor(string name)
    {
        var ch = Find(name);
        // a generated stem whose channel is gone (the song was reloaded while an editor had it open)
        // stays silent instead of jumping to full volume over the song
        if (ch is null) return IsAiStem(name) ? 0f : 1f;
        if (ch.IsMuted) return 0f;
        if (AnySolo && !ch.IsSolo) return 0f;
        return ch.Volume * ch.Volume;
    }

    public static void ResetAll()
    {
        foreach (var c in Channels) c.Reset();
        RaiseChanged();
    }
}
