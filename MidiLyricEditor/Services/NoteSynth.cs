using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MidiLyricEditor.Services;

/// <summary>One note the synth plays: absolute song time, MIDI pitch.</summary>
public readonly record struct SynthNote(double StartMs, double EndMs, int Midi);

/// <summary>
/// A soft synth voice (sine with a little second harmonic, short attack, short release) that
/// renders a note list in lock-step with the song: it sits as one more input of the stem mixer, so
/// it follows the transport exactly (the mixer pulls every input the same number of frames).
/// The position is reset on seek / stop by the player; the notes are swapped as a whole (an
/// immutable array) so the audio thread never sees a half-edited list.
/// </summary>
public sealed class NoteSynthProvider : ISampleProvider
{
    private SynthNote[] _notes = [];
    private long _frame;                     // current song position in frames
    private readonly int _rate, _channels;
    private volatile float _volume = 0.6f;

    public NoteSynthProvider(WaveFormat format)
    {
        WaveFormat = format;
        _rate = format.SampleRate;
        _channels = format.Channels;
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>Linear 0–1 (a square curve is applied, like the stems).</summary>
    public float Volume { get => _volume; set => _volume = Math.Clamp(value, 0f, 1f); }

    public void SetNotes(IEnumerable<SynthNote> notes) =>
        Interlocked.Exchange(ref _notes, notes.Where(n => n.EndMs > n.StartMs).OrderBy(n => n.StartMs).ToArray());

    public double PositionMs
    {
        get => Interlocked.Read(ref _frame) * 1000.0 / _rate;
        set => Interlocked.Exchange(ref _frame, (long)(Math.Max(0, value) / 1000.0 * _rate));
    }

    private const double AttackS = 0.008, ReleaseS = 0.04;

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / _channels;
        long start = Interlocked.Read(ref _frame);
        Array.Clear(buffer, offset, count);
        var notes = _notes;
        float gain = _volume * _volume * 0.28f;
        if (notes.Length > 0 && gain > 0)
        {
            double t0 = start / (double)_rate, t1 = (start + frames) / (double)_rate;
            // notes are sorted by start; the window is small, a linear scan over the overlap is fine
            foreach (var n in notes)
            {
                double ns = n.StartMs / 1000.0, ne = n.EndMs / 1000.0 + ReleaseS;
                if (ne <= t0) continue;
                if (ns >= t1) break;
                double freq = 440.0 * Math.Pow(2.0, (n.Midi - 69) / 12.0);
                double w = 2 * Math.PI * freq;
                double noteEnd = n.EndMs / 1000.0;
                for (int f = 0; f < frames; f++)
                {
                    double t = (start + f) / (double)_rate;
                    if (t < ns || t >= ne) continue;
                    double env = t < ns + AttackS ? (t - ns) / AttackS
                               : t > noteEnd ? Math.Max(0, 1 - (t - noteEnd) / ReleaseS)
                               : 1.0;
                    double ph = w * (t - ns);
                    float s = (float)((Math.Sin(ph) + 0.25 * Math.Sin(2 * ph) + 0.08 * Math.Sin(3 * ph)) * env * gain);
                    int b = offset + f * _channels;
                    for (int c = 0; c < _channels; c++) buffer[b + c] += s;
                }
            }
        }
        Interlocked.Add(ref _frame, frames);
        return count;
    }
}

/// <summary>
/// The metronome: a short blip on every beat (higher on the first beat of the bar), rendered like
/// the note synth as one more input of the mixer, so it stays locked to the song.
/// </summary>
public sealed class MetronomeProvider : ISampleProvider
{
    private double[] _beats = [];
    private bool[] _accent = [];
    private long _frame;
    private readonly int _rate, _channels;
    private volatile float _volume = 0.5f;

    public MetronomeProvider(WaveFormat format)
    {
        WaveFormat = format;
        _rate = format.SampleRate;
        _channels = format.Channels;
    }

    public WaveFormat WaveFormat { get; }
    public float Volume { get => _volume; set => _volume = Math.Clamp(value, 0f, 1f); }

    /// <summary>Beat times in ms and whether each one starts a bar.</summary>
    public void SetBeats(IEnumerable<(double Ms, bool Bar)> beats)
    {
        var list = beats.OrderBy(b => b.Ms).ToArray();
        Interlocked.Exchange(ref _beats, list.Select(b => b.Ms).ToArray());
        Interlocked.Exchange(ref _accent, list.Select(b => b.Bar).ToArray());
    }

    public double PositionMs
    {
        get => Interlocked.Read(ref _frame) * 1000.0 / _rate;
        set => Interlocked.Exchange(ref _frame, (long)(Math.Max(0, value) / 1000.0 * _rate));
    }

    private const double ClickS = 0.035;

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / _channels;
        long start = Interlocked.Read(ref _frame);
        Array.Clear(buffer, offset, count);
        var beats = _beats; var accent = _accent;
        float gain = _volume * _volume * 0.5f;
        if (beats.Length > 0 && gain > 0)
        {
            double t0 = start / (double)_rate, t1 = (start + frames) / (double)_rate;
            for (int i = 0; i < beats.Length; i++)
            {
                double bs = beats[i] / 1000.0;
                if (bs + ClickS <= t0) continue;
                if (bs >= t1) break;
                double freq = i < accent.Length && accent[i] ? 1760 : 1175;
                for (int f = 0; f < frames; f++)
                {
                    double t = (start + f) / (double)_rate - bs;
                    if (t < 0 || t >= ClickS) continue;
                    double env = 1 - t / ClickS;
                    float s = (float)(Math.Sin(2 * Math.PI * freq * t) * env * env * gain);
                    int b = offset + f * _channels;
                    for (int c = 0; c < _channels; c++) buffer[b + c] += s;
                }
            }
        }
        Interlocked.Add(ref _frame, frames);
        return count;
    }
}

/// <summary>
/// Plays single notes on demand (the piano keys of the roll, a selected note): its own small output
/// that stays open while the editor is, silent when idle, so a click sounds at once even when the
/// song is not playing.
/// </summary>
public sealed class NotePreviewPlayer : IDisposable
{
    private readonly MixingSampleProvider _mixer;
    private readonly IWavePlayer _out;
    private bool _disposed;

    public NotePreviewPlayer()
    {
        _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)) { ReadFully = true };
        _out = new WaveOutEvent { DesiredLatency = 80 };
        _out.Init(_mixer);
        _out.Play();
    }

    public float Volume { get; set; } = 0.6f;

    /// <summary>Sounds a MIDI note for <paramref name="ms"/> milliseconds (several may overlap).</summary>
    public void Play(int midi, double ms = 350)
    {
        if (_disposed) return;
        double freq = 440.0 * Math.Pow(2.0, (midi - 69) / 12.0);
        var tone = new ToneProvider(_mixer.WaveFormat, freq, ms / 1000.0, Volume * Volume * 0.28f);
        _mixer.AddMixerInput((ISampleProvider)tone);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _out.Stop(); _out.Dispose(); } catch { /* device already gone */ }
    }

    private sealed class ToneProvider(WaveFormat format, double freq, double seconds, float gain) : ISampleProvider
    {
        private long _frame;
        public WaveFormat WaveFormat => format;

        public int Read(float[] buffer, int offset, int count)
        {
            int ch = format.Channels, rate = format.SampleRate;
            int frames = count / ch;
            long total = (long)(seconds * rate);
            int written = 0;
            for (int f = 0; f < frames && _frame < total; f++, _frame++)
            {
                double t = _frame / (double)rate;
                double env = t < 0.008 ? t / 0.008 : t > seconds - 0.06 ? Math.Max(0, (seconds - t) / 0.06) : 1.0;
                double ph = 2 * Math.PI * freq * t;
                float s = (float)((Math.Sin(ph) + 0.25 * Math.Sin(2 * ph) + 0.08 * Math.Sin(3 * ph)) * env * gain);
                for (int c = 0; c < ch; c++) buffer[offset + f * ch + c] = s;
                written += ch;
            }
            return written;          // 0 once the tone is over: the mixer drops it
        }
    }
}
