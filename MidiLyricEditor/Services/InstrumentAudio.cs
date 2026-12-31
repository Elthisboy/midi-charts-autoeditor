using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Mute / solo of a set of audio stems, on top of the mixer (same state, so the mixer
/// window, the instrument list and the vocal editor always agree). Instances are
/// shared: <see cref="Vocals"/>, <see cref="Backing"/> and one per instrument via
/// <see cref="InstrumentAudio.For"/>.
/// </summary>
public sealed class StemSetAudio : INotifyPropertyChanged
{
    private readonly Func<string, bool> _match;

    public StemSetAudio(string title, Func<string, bool> match)
    {
        Title = title;
        _match = match;
        AudioMixer.Changed += RaiseAll;
    }

    /// <summary>The vocal stems (vocals.ogg, vocals_1.ogg, vocals_2.ogg).</summary>
    public static StemSetAudio Vocals { get; } = new(L.T("Voz"), n => n.StartsWith("vocals", StringComparison.OrdinalIgnoreCase));

    /// <summary>Everything that is not a vocal stem nor an AI-separated voice: the band.</summary>
    public static StemSetAudio Backing { get; } = new(L.T("Música"), n => !n.StartsWith("vocals", StringComparison.OrdinalIgnoreCase) && !AudioMixer.IsAiStem(n));

    /// <summary>The voice the AI separated as the lead singer (lead.wav of the vocal generator).</summary>
    public static StemSetAudio AiLead { get; } = new(L.T("Principal (IA)"), n => n.Equals("lead", StringComparison.OrdinalIgnoreCase));
    /// <summary>The backing vocals / second singer the AI separated (backing.wav).</summary>
    public static StemSetAudio AiBacking { get; } = new(L.T("Coros (IA)"), n => n.Equals("backing", StringComparison.OrdinalIgnoreCase));

    public string Title { get; }

    private IEnumerable<MixerChannel> Channels => AudioMixer.Channels.Where(c => _match(c.Name));

    public bool HasAudio => Channels.Any();

    /// <summary>Tooltip text: which stems are controlled.</summary>
    public string StemLabel => HasAudio
        ? L.X("{0} — pistas: {1}", Title, string.Join(", ", Channels.Select(c => c.Name + (AudioMixer.IsAiStem(c.Name) ? ".wav" : ".ogg"))))
        : L.F($"{Title} — esta canción no tiene esa pista de audio");

    /// <summary>The files, for the foot of a channel («guitar.ogg», «4 pistas»).</summary>
    public string FileLabel => Channels.ToList() switch
    {
        [] => L.T("sin pista propia"),
        [var one] => one.Name + (AudioMixer.IsAiStem(one.Name) ? ".wav" : ".ogg"),
        var many => L.F($"{many.Count} pistas"),
    };

    public bool IsMuted
    {
        get => HasAudio && Channels.All(c => c.IsMuted);
        set { foreach (var c in Channels) c.IsMuted = value; OnPropertyChanged(); }
    }

    public bool IsSolo
    {
        get => HasAudio && Channels.All(c => c.IsSolo);
        set { foreach (var c in Channels) c.IsSolo = value; OnPropertyChanged(); }
    }

    /// <summary>Positive form of <see cref="IsMuted"/>: checked = you hear it (for «listen to this» buttons).</summary>
    public bool IsOn
    {
        get => HasAudio && !IsMuted;
        set { IsMuted = !value; OnPropertyChanged(); }
    }

    /// <summary>Group fader (linear 0–1): the loudest channel of the group; setting it moves them all.</summary>
    public float Volume
    {
        get => HasAudio ? Channels.Max(c => c.Volume) : 1f;
        set { foreach (var c in Channels) c.Volume = value; OnPropertyChanged(); OnPropertyChanged(nameof(VolumeLabel)); }
    }
    public string VolumeLabel => $"{Math.Round(Volume * 100)} %";

    private void RaiseAll()
    {
        OnPropertyChanged(nameof(HasAudio));
        OnPropertyChanged(nameof(StemLabel));
        OnPropertyChanged(nameof(FileLabel));
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsSolo));
        OnPropertyChanged(nameof(Volume));
        OnPropertyChanged(nameof(VolumeLabel));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The audio stems of each instrument (Clone Hero conventions):
/// Guitar → guitar.ogg, Bass → bass.ogg / rhythm.ogg, Drums → drums*.ogg, Keys → keys.ogg.
/// </summary>
public static class InstrumentAudio
{
    private static readonly Dictionary<InstrumentType, StemSetAudio> Cache = [];
    private static readonly Dictionary<InstrumentType, StemSetAudio> AiCache = [];

    public static StemSetAudio For(InstrumentType instrument)
    {
        if (!Cache.TryGetValue(instrument, out var a))
        {
            var names = StemNamesFor(instrument);
            a = new StemSetAudio(instrument.ToString(), n => names.Contains(n, StringComparer.OrdinalIgnoreCase));
            Cache[instrument] = a;
        }
        return a;
    }

    /// <summary>The stem the chart generator separated for this instrument (strum_drums.wav…).</summary>
    public static StemSetAudio AiFor(InstrumentType instrument)
    {
        if (!AiCache.TryGetValue(instrument, out var a))
        {
            var name = AiStemName(instrument);
            a = new StemSetAudio(MixerChannel.StemLabel(name), n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            AiCache[instrument] = a;
        }
        return a;
    }

    /// <summary>Mixer channel name of the stem the chart generator separates for this instrument.</summary>
    public static string AiStemName(InstrumentType t) => "strum_" + t switch
    {
        InstrumentType.Guitar => "guitar",
        InstrumentType.Bass   => "bass",
        InstrumentType.Drums  => "drums",
        InstrumentType.Keys   => "keys",
        _ => "other",
    };

    /// <summary>The files the chart generator writes in the song's work folder (those that exist).</summary>
    public static string[] GeneratedStems(string workDir)
    {
        string[] names = ["strum_drums", "strum_bass", "strum_guitar", "strum_keys", "strum_other"];
        return names.Select(n => Path.Combine(workDir, n + ".wav")).Where(File.Exists).ToArray();
    }

    public static string[] StemNamesFor(InstrumentType t) => t switch
    {
        InstrumentType.Guitar => ["guitar"],
        InstrumentType.Bass   => ["bass", "rhythm"],
        InstrumentType.Drums  => ["drums", "drums_1", "drums_2", "drums_3", "drums_4"],
        InstrumentType.Keys   => ["keys"],
        _ => [],
    };

    /// <summary>
    /// The loaded audio file that best shows this instrument: its own stem, else the one the generator
    /// separated, else the song mix, else the first file.
    /// </summary>
    public static string? WaveformPathFor(InstrumentType t, IReadOnlyList<string> audioPaths)
        => PickWaveformPath([.. StemNamesFor(t), AiStemName(t)], audioPaths);

    /// <summary>The vocal stem for the vocal editor, else the song mix, else the first file.</summary>
    public static string? VocalWaveformPath(IReadOnlyList<string> audioPaths)
        => PickWaveformPath(["vocals", "vocals_1", "vocals_2"], audioPaths);

    private static string? PickWaveformPath(string[] preferred, IReadOnlyList<string> audioPaths)
    {
        string Name(string p) => Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
        foreach (var stem in preferred)
        {
            var hit = audioPaths.FirstOrDefault(p => Name(p) == stem);
            if (hit is not null) return hit;
        }
        return audioPaths.FirstOrDefault(p => Name(p) == "song") ?? audioPaths.FirstOrDefault();
    }
}
