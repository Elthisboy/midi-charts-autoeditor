using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MidiLyricEditor.Services;

/// <summary>
/// Identifies an audio output device for UI binding.
/// </summary>
public record AudioDeviceInfo(string Id, string Name, bool IsDefault);

/// <summary>
/// Known Clone Hero / YARG stem file names, in priority order for waveform display.
/// </summary>
public static class StemNames
{
    public static readonly string[] All =
        ["vocals", "song", "guitar", "bass", "rhythm", "drums", "drums_1", "drums_2", "drums_3", "drums_4",
         "keys", "crowd"];

    /// <summary>
    /// Discovers all playable stem files in a folder.
    /// Returns empty if no stems found.
    /// </summary>
    public static List<string> DiscoverStems(string folder)
    {
        var stems = new List<string>();

        foreach (var name in All)
        {
            var ogg = Path.Combine(folder, name + ".ogg");
            var mp3 = Path.Combine(folder, name + ".mp3");
            var wav = Path.Combine(folder, name + ".wav");

            if (File.Exists(ogg)) stems.Add(ogg);
            else if (File.Exists(mp3)) stems.Add(mp3);
            else if (File.Exists(wav)) stems.Add(wav);
        }

        return stems;
    }

    /// <summary>
    /// Returns song.ogg (or .mp3/.wav) as single-file fallback, or null.
    /// </summary>
    public static string? FindSongFallback(string folder)
    {
        var ogg = Path.Combine(folder, "song.ogg");
        if (File.Exists(ogg)) return ogg;

        var mp3 = Path.Combine(folder, "song.mp3");
        if (File.Exists(mp3)) return mp3;

        var wav = Path.Combine(folder, "song.wav");
        if (File.Exists(wav)) return wav;

        return null;
    }
}

/// <summary>
/// Sums the stems into one stereo stream. Unlike NAudio's MixingSampleProvider it never
/// drops a stem that reached its end: a shorter stem (or every stem after the song was
/// played through) keeps being read, so seeking back makes it audible again. The mix
/// reports end-of-stream only when every stem is silent, which stops the player.
/// </summary>
public sealed class StemMixer : ISampleProvider
{
    private readonly List<ISampleProvider> _sources;
    private float[] _scratch = [];

    public StemMixer(List<ISampleProvider> sources, WaveFormat format)
    {
        _sources = sources;
        WaveFormat = format;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        Array.Clear(buffer, offset, count);
        if (_scratch.Length < count) _scratch = new float[count];
        int max = 0;
        foreach (var src in _sources)
        {
            int n = src.Read(_scratch, 0, count);
            for (int i = 0; i < n; i++) buffer[offset + i] += _scratch[i];
            if (n > max) max = n;
        }
        // Zero-pad the stems that already ended so every stem stays in lock-step.
        return max == 0 ? 0 : count;
    }
}

/// <summary>
/// Serialises the audio thread's reads with seeks from the UI thread: a seek that lands
/// in the middle of a decode leaves the Vorbis decoder in a bad state (garbled sound).
/// </summary>
public sealed class LockedSampleProvider(ISampleProvider source, object gate) : ISampleProvider
{
    public WaveFormat WaveFormat => source.WaveFormat;
    public int Read(float[] buffer, int offset, int count)
    {
        lock (gate) return source.Read(buffer, offset, count);
    }
}

public class AudioPlaybackService : IDisposable
{
    /// <summary>Held while the audio thread decodes and while the UI thread seeks / rewinds.</summary>
    private readonly object _streamGate = new();
    private IWavePlayer? _player;
    private MMDeviceEnumerator? _enumerator;

    // ── Single-file mode ──────────────────────────────────────────────
    private WaveStream? _waveStream;
    private string? _loadedFilePath;

    // ── Multi-stem mode ───────────────────────────────────────────────
    private readonly List<WaveStream> _stemStreams = [];
    private string[]? _loadedStemPaths;

    // ── Per-stem gain (mixer) ─────────────────────────────────────────
    // One volume per stem, before the mixer; driven by AudioMixer. It glides, so a fader never clicks.
    private readonly List<(string Name, SmoothVolumeSampleProvider Vol)> _stemGains = [];

    // ── Note synth (the editors play a voice's notes as tones) ─────────
    private NoteSynthProvider? _synth;
    private SynthNote[] _synthNotes = [];
    private float _synthVolume = 0.6f;
    private SpeedSampleProvider? _stretch;
    private float _speed = 1f;
    private MetronomeProvider? _click;
    private (double Ms, bool Bar)[] _beats = [];
    private float _clickVolume;              // 0 = metronome off

    /// <summary>The notes the synth plays along with the song (empty = silent).</summary>
    public void SetSynthNotes(IEnumerable<SynthNote> notes)
    {
        _synthNotes = notes.ToArray();
        _synth?.SetNotes(_synthNotes);
    }

    /// <summary>Synth fader, linear 0–1.</summary>
    public float SynthVolume
    {
        get => _synthVolume;
        set { _synthVolume = Math.Clamp(value, 0f, 1f); if (_synth is not null) _synth.Volume = _synthVolume; }
    }

    private NoteSynthProvider MakeSynth(WaveFormat format)
    {
        _synth = new NoteSynthProvider(format) { Volume = _synthVolume };
        _synth.SetNotes(_synthNotes);
        return _synth;
    }

    /// <summary>
    /// Playing speed without touching the pitch: 1 normal, 0.5 half. The stems are pulled at the
    /// slower rate, so the clock, the synth and the metronome stay in step with what is heard.
    /// </summary>
    public float PlaybackSpeed
    {
        get => _speed;
        set { _speed = Math.Clamp(value, 0.25f, 2f); if (_stretch is not null) _stretch.Speed = _speed; }
    }

    private ISampleProvider WithSpeed(ISampleProvider source)
    {
        _stretch = new SpeedSampleProvider(source) { Speed = _speed };
        return _stretch;
    }

    /// <summary>Beats of the song for the metronome (ms, and whether each one starts a bar).</summary>
    public void SetBeats(IEnumerable<(double Ms, bool Bar)> beats)
    {
        _beats = beats.ToArray();
        _click?.SetBeats(_beats);
    }

    /// <summary>Metronome level; 0 turns it off.</summary>
    public float ClickVolume
    {
        get => _clickVolume;
        set { _clickVolume = Math.Clamp(value, 0f, 1f); if (_click is not null) _click.Volume = _clickVolume; }
    }

    private MetronomeProvider MakeClick(WaveFormat format)
    {
        _click = new MetronomeProvider(format) { Volume = _clickVolume };
        _click.SetBeats(_beats);
        return _click;
    }

    public AudioPlaybackService()
    {
        AudioMixer.Changed += ApplyStemGains;
    }

    /// <summary>Who owns this player ("vocals", "midi", "instrument") — for the log.</summary>
    public string Owner { get; set; } = "?";

    private DateTime _lastSeekLog;
    private int _seeksSinceLog;

    private void ApplyStemGains()
    {
        foreach (var (name, vol) in _stemGains)
            vol.Volume = AudioMixer.GainFor(name);
        ApplyVolume();
    }

    private static string StemName(string path) => Path.GetFileNameWithoutExtension(path).ToLowerInvariant();

    // ── Master volume ─────────────────────────────────────────────────
    // Sits after the mixer, before the limiter and WasapiOut.
    // Volume is the single place that controls perceived loudness.
    private SmoothVolumeSampleProvider? _volumeProvider;
    private PeakLimiterSampleProvider? _limiter;

    /// <summary>
    /// Master fader, linear 0–1, shared by every player of the app through
    /// <see cref="AudioMixer.MasterVolume"/> so the editors sound like the main window.
    /// A perceptual (square) curve is applied internally.
    /// </summary>
    public float Volume
    {
        get => AudioMixer.MasterVolume;
        set => AudioMixer.MasterVolume = value;
    }

    /// <summary>Silences output without touching the fader (shared across windows too).</summary>
    public bool IsMuted
    {
        get => AudioMixer.MasterMuted;
        set => AudioMixer.MasterMuted = value;
    }

    /// <summary>Perceptual gain sent to the hardware: v², or 0 when muted.</summary>
    private static float ComputeGain() => AudioMixer.MasterMuted ? 0f : AudioMixer.MasterVolume * AudioMixer.MasterVolume;

    private void ApplyVolume()
    {
        if (_volumeProvider is not null)
            _volumeProvider.Volume = ComputeGain();
    }

    /// <summary>
    /// The primary stream used for time tracking (longest duration).
    /// In single-file mode this is _waveStream. In stem mode, the longest stem.
    /// </summary>
    private WaveStream? PrimaryStream => _loadedStemPaths is not null
        ? (_stemStreams.Count > 0 ? _stemStreams[0] : null)
        : _waveStream;

    /// <summary>
    /// Selected device ID (MMDevice.ID). Null = system default.
    /// </summary>
    public string? SelectedDeviceId { get; set; }

    public bool IsLoaded  => PrimaryStream is not null;
    public bool IsPlaying => _player?.PlaybackState == PlaybackState.Playing;
    public TimeSpan TotalTime => PrimaryStream?.TotalTime ?? TimeSpan.Zero;

    /// <summary>
    /// Compensated playback position: stream.CurrentTime minus the WasapiOut
    /// buffer period.
    ///
    /// Why: NAudio's fill thread writes <see cref="WasapiLatencyMs"/> of audio
    /// into the hardware buffer ahead of time, so stream.CurrentTime (the read
    /// cursor) is always WasapiLatencyMs ahead of what the DAC is actually
    /// converting to sound. Without compensation the visual highway races ahead
    /// of the audio by that amount.
    ///
    /// Clamped to zero so seeks never produce a negative display value.
    /// </summary>
    public TimeSpan CurrentTime
    {
        get
        {
            var raw = PrimaryStream?.CurrentTime ?? TimeSpan.Zero;
            if (raw == TimeSpan.Zero) return TimeSpan.Zero;
            double compensatedMs = raw.TotalMilliseconds - OutputDelayMs;
            return compensatedMs > 0
                ? TimeSpan.FromMilliseconds(compensatedMs)
                : TimeSpan.Zero;
        }
    }

    /// <summary>Number of stems currently loaded (0 = single file or not loaded).</summary>
    public int StemCount => _loadedStemPaths?.Length ?? 0;

    /// <summary>Names of loaded stems, for status display.</summary>
    public string[] LoadedStemNames => _loadedStemPaths?
        .Select(p => Path.GetFileNameWithoutExtension(p))
        .ToArray() ?? [];

    /// <summary>
    /// Fired on the thread-pool when playback reaches end-of-file or an error occurs.
    /// Suppressed during device reload to prevent spurious stop events.
    /// </summary>
    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    private bool _suppressStopEvent;

    // ── Device enumeration ────────────────────────────────────────────

    /// <summary>
    /// Lists active audio output devices. The system default is marked.
    /// </summary>
    public static List<AudioDeviceInfo> GetOutputDevices()
    {
        using var enumerator = new MMDeviceEnumerator();

        string? defaultId = null;
        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = defaultDevice.ID;
        }
        catch { /* no default device available */ }

        var devices = new List<AudioDeviceInfo>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            devices.Add(new AudioDeviceInfo(device.ID, device.FriendlyName, device.ID == defaultId));
            device.Dispose();
        }

        return devices;
    }

    // ── Load (single file) ────────────────────────────────────────────

    public void Load(string filePath)
    {
        Stop();
        Cleanup();

        _loadedFilePath = filePath;
        _loadedStemPaths = null;

        _waveStream = CreateReader(filePath);
        AppLog.Write($"audio[{Owner}]: loaded {Path.GetFileName(filePath)} ({_waveStream.TotalTime:m\\:ss})");

        ISampleProvider chain = _waveStream.ToSampleProvider();
        if (chain.WaveFormat.Channels == 1)
            chain = new MonoToStereoSampleProvider(chain);

        var stemVol = new SmoothVolumeSampleProvider(chain, AudioMixer.GainFor(StemName(filePath)));
        _stemGains.Add((StemName(filePath), stemVol));

        var single = new StemMixer([stemVol, MakeSynth(stemVol.WaveFormat), MakeClick(stemVol.WaveFormat)], stemVol.WaveFormat);
        _volumeProvider = new SmoothVolumeSampleProvider(WithSpeed(single), ComputeGain());
        InitPlayer(Output(_volumeProvider));
    }

    // ── Load (multi-stem) ─────────────────────────────────────────────

    /// <summary>
    /// Loads multiple audio stems and mixes them into a single output.
    /// All stems are played through one WasapiOut — they share the same
    /// transport clock, so they cannot drift relative to each other.
    ///
    /// Architecture:
    ///   stem1.ogg ──► VorbisWaveReader ──► ToSampleProvider ──► (stereo) ──┐
    ///   stem2.ogg ──► VorbisWaveReader ──► ToSampleProvider ──► (stereo) ──┤
    ///   stem3.ogg ──► VorbisWaveReader ──► ToSampleProvider ──► (stereo) ──┤
    ///                                                                      ▼
    ///                                                       MixingSampleProvider
    ///                                                              │
    ///                                                       SampleToWaveProvider
    ///                                                              │
    ///                                                          WasapiOut
    ///
    /// Key sync guarantee: MixingSampleProvider reads exactly N samples
    /// from each input on every Read() call from the single WasapiOut.
    /// There is no per-stem thread or timer — one shared audio clock.
    /// </summary>
    public void LoadStems(string[] stemPaths)
    {
        if (stemPaths.Length == 0)
            throw new ArgumentException("No stems provided.", nameof(stemPaths));

        // Single file? Use the simpler path.
        if (stemPaths.Length == 1)
        {
            Load(stemPaths[0]);
            return;
        }

        Stop();
        Cleanup();

        _loadedFilePath = null;
        _loadedStemPaths = stemPaths;

        // Open all stems
        WaveFormat? targetFormat = null;
        var providers = new List<ISampleProvider>();

        foreach (var path in stemPaths)
        {
            var stream = CreateReader(path);
            _stemStreams.Add(stream);

            ISampleProvider sp = stream.ToSampleProvider();

            // Ensure stereo
            if (sp.WaveFormat.Channels == 1)
                sp = new MonoToStereoSampleProvider(sp);

            // All stems must share the same sample rate for MixingSampleProvider.
            // Clone Hero stems are always 44100 Hz stereo, but handle mismatches
            // by resampling to the first stem's rate.
            targetFormat ??= sp.WaveFormat;

            if (sp.WaveFormat.SampleRate != targetFormat.SampleRate)
                sp = new WdlResamplingSampleProvider(sp, targetFormat.SampleRate);

            // Mixer channel: mute / solo / fader for this stem
            var stemVol = new SmoothVolumeSampleProvider(sp, AudioMixer.GainFor(StemName(path)));
            _stemGains.Add((StemName(path), stemVol));
            providers.Add(stemVol);
        }

        // Sort _stemStreams so the longest is first (used as PrimaryStream for time tracking)
        var longest = _stemStreams.OrderByDescending(s => s.TotalTime.Ticks).First();
        _stemStreams.Remove(longest);
        _stemStreams.Insert(0, longest);

        // Mix all stems into one output (never drops a stem that reached its end), plus the note synth
        providers.Add(MakeSynth(targetFormat!));
        providers.Add(MakeClick(targetFormat!));
        var mixer = new StemMixer(providers, targetFormat!);
        AppLog.Write($"audio[{Owner}]: {stemPaths.Length} stems loaded ({string.Join(", ", stemPaths.Select(StemName))})");

        // Master volume sits here — after mixing, before the device.
        // One node controls all stems at once.
        _volumeProvider = new SmoothVolumeSampleProvider(WithSpeed(mixer), ComputeGain());
        InitPlayer(Output(_volumeProvider));
    }

    /// <summary>The end of every chain: the limiter (loud sums of stems never clip), read under the seek lock.</summary>
    private IWaveProvider Output(ISampleProvider mix)
    {
        _limiter = new PeakLimiterSampleProvider(mix);
        return new SampleToWaveProvider(new LockedSampleProvider(_limiter, _streamGate));
    }

    // ── Transport ─────────────────────────────────────────────────────

    /// <summary>
    /// Reinitializes audio output on the current SelectedDeviceId.
    /// Always pauses — the caller decides whether to resume.
    /// Preserves playback position. Suppresses the spurious PlaybackStopped
    /// from the old player's Stop() so the ViewModel stays in control.
    /// No-op if no file is loaded.
    /// </summary>
    public void ReloadOnCurrentDevice()
    {
        if (_loadedFilePath is null && _loadedStemPaths is null) return;

        var position = CurrentTime;

        _suppressStopEvent = true;
        try
        {
            if (_loadedStemPaths is not null)
                LoadStems(_loadedStemPaths);
            else
                Load(_loadedFilePath!);

            Seek(position);
        }
        finally
        {
            _suppressStopEvent = false;
        }
    }

    public void Play()
    {
        if (_player is null) { AppLog.Write("audio: Play() with no player"); return; }
        AppLog.Write($"audio[{Owner}]: play at {GetFormattedTime()} (state {_player.PlaybackState})");
        _player.Play();
    }

    public void Pause()
    {
        if (_player is null) return;
        AppLog.Write($"audio[{Owner}]: pause at {GetFormattedTime()}");
        _player.Pause();
    }

    /// <summary>True when the position sits at (or past) the end of the audio.</summary>
    public bool IsAtEnd => IsLoaded && CurrentTime >= TotalTime - TimeSpan.FromMilliseconds(OutputDelayMs + 30);

    public void TogglePlayPause()
    {
        if (_player is null) return;

        if (IsPlaying)
            Pause();
        else
            Play();
    }

    public void Seek(TimeSpan position)
    {
        // seeks are frequent while scrubbing: log at most once per second, with a count
        _seeksSinceLog++;
        if ((DateTime.Now - _lastSeekLog).TotalSeconds >= 1)
        {
            AppLog.Write($"audio[{Owner}]: seek to {position:m\\:ss\\.fff} ({_seeksSinceLog} seeks, playing={IsPlaying})");
            _lastSeekLog = DateTime.Now; _seeksSinceLog = 0;
        }
        // In stem mode, seek ALL streams to the same position.
        // This is critical — if only the primary stream seeks, the
        // mixer would read stale positions from the other streams.
        lock (_streamGate)
        {
            if (_synth is not null) _synth.PositionMs = Math.Max(0, position.TotalMilliseconds);
            if (_click is not null) _click.PositionMs = Math.Max(0, position.TotalMilliseconds);
            _stretch?.Reset();
            _limiter?.Reset();
            if (_loadedStemPaths is not null)
            {
                foreach (var stream in _stemStreams)
                {
                    var clamped = position < TimeSpan.Zero ? TimeSpan.Zero
                        : position > stream.TotalTime ? stream.TotalTime
                        : position;
                    stream.CurrentTime = clamped;
                }
            }
            else if (_waveStream is not null)
            {
                var clamped = position < TimeSpan.Zero ? TimeSpan.Zero
                            : position > _waveStream.TotalTime ? _waveStream.TotalTime
                            : position;
                _waveStream.CurrentTime = clamped;
            }
        }
    }

    /// <summary>
    /// Closes the audio files and leaves the player empty: needed before the song's audio is
    /// replaced or cut on disk, because Windows will not let an open file be moved.
    /// </summary>
    public void Unload()
    {
        Stop();
        Cleanup();
        _loadedFilePath = null;
        _loadedStemPaths = null;
        AppLog.Write($"audio[{Owner}]: unloaded");
    }

    public void Stop()
    {
        if (_player is null) return;
        _player.Stop();

        // Reset all streams to beginning
        lock (_streamGate)
        {
            if (_synth is not null) _synth.PositionMs = 0;
            if (_click is not null) _click.PositionMs = 0;
            _stretch?.Reset();
            _limiter?.Reset();
            if (_loadedStemPaths is not null)
            {
                foreach (var stream in _stemStreams)
                    stream.Position = 0;
            }
            else if (_waveStream is not null)
            {
                _waveStream.Position = 0;
            }
        }
    }

    /// <summary>
    /// Returns the current playback position formatted as M:SS.mmm
    /// (same format used by lyric timestamps).
    /// </summary>
    public string GetFormattedTime()
    {
        var t = CurrentTime;
        return $"{(int)t.TotalMinutes}:{t.Seconds:D2}.{t.Milliseconds:D3}";
    }

    // ── Player initialization ─────────────────────────────────────────

    /// <summary>
    /// WasapiOut buffer period. NAudio fills this many milliseconds of audio
    /// ahead of the hardware cursor, so stream.CurrentTime leads the actual
    /// play position by up to this amount. Keep it small to reduce visual lag,
    /// but not below ~50ms in shared mode or you risk dropouts on slow systems.
    /// </summary>
    private const int WasapiLatencyMs = 100;

    /// <summary>How far the decoders run ahead of what is heard: the device buffer plus the limiter's look-ahead.</summary>
    private static double OutputDelayMs => WasapiLatencyMs + PeakLimiterSampleProvider.LookaheadMs;

    private void InitPlayer(IWaveProvider outputProvider)
    {
        _enumerator = new MMDeviceEnumerator();
        var device = ResolveDevice(_enumerator);

        _player = device is not null
            ? new WasapiOut(device, AudioClientShareMode.Shared, true, WasapiLatencyMs)
            : new WasapiOut(AudioClientShareMode.Shared, true, WasapiLatencyMs);

        _player.PlaybackStopped += OnPlaybackStopped;
        _player.Init(outputProvider);
    }

    // ── Device resolution ─────────────────────────────────────────────

    private MMDevice? ResolveDevice(MMDeviceEnumerator enumerator)
    {
        if (SelectedDeviceId is null)
            return null;

        try
        {
            var device = enumerator.GetDevice(SelectedDeviceId);
            if (device.State == DeviceState.Active)
                return device;

            device.Dispose();
        }
        catch
        {
            // Device unplugged / ID invalid — fall back to default.
        }

        return null;
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private static WaveStream CreateReader(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".ogg" => new VorbisWaveReader(filePath),
            ".mp3" => Mp3Gapless.Open(filePath),
            _ => new AudioFileReader(filePath)
        };
    }

    // ── Cleanup ───────────────────────────────────────────────────────

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_suppressStopEvent) return;
        if (e.Exception is not null) AppLog.Error($"audio[{Owner}]: playback stopped", e.Exception);
        else AppLog.Write($"audio[{Owner}]: playback stopped at {GetFormattedTime()} (end of stream)");
        PlaybackStopped?.Invoke(this, e);
    }

    private void Cleanup()
    {
        if (_player is not null)
        {
            _player.PlaybackStopped -= OnPlaybackStopped;
            _player.Dispose();
            _player = null;
        }

        _waveStream?.Dispose();
        _waveStream = null;

        foreach (var stream in _stemStreams)
            stream.Dispose();
        _stemStreams.Clear();
        _stemGains.Clear();

        // Enumerator must outlive WasapiOut (COM ref safety).
        _enumerator?.Dispose();
        _enumerator = null;
    }

    public void Dispose()
    {
        AudioMixer.Changed -= ApplyStemGains;
        Stop();
        Cleanup();
        GC.SuppressFinalize(this);
    }
}
