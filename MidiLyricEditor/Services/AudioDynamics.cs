using NAudio.Wave;

namespace MidiLyricEditor.Services;

/// <summary>
/// A volume control that glides to a new level over a few milliseconds instead of jumping:
/// a jump in the middle of a waveform is a click, and dragging a fader makes a train of them.
/// </summary>
public sealed class SmoothVolumeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly float _step;      // per frame, towards the target (one-pole, ≈ 10 ms)
    private volatile float _target;
    private float _gain;

    public SmoothVolumeSampleProvider(ISampleProvider source, float volume = 1f)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        _step = 1f - MathF.Exp(-1f / (0.010f * source.WaveFormat.SampleRate));
        _target = _gain = volume;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>Linear gain the output glides to.</summary>
    public float Volume
    {
        get => _target;
        set => _target = Math.Max(0f, value);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        float target = _target, g = _gain;
        if (g == target)
        {
            if (g != 1f)
                for (int i = offset; i < offset + n; i++) buffer[i] *= g;
            return n;
        }
        for (int i = offset; i < offset + n; i += _channels)
        {
            g += (target - g) * _step;
            if (Math.Abs(target - g) < 1e-5f) g = target;
            for (int c = 0; c < _channels && i + c < offset + n; c++) buffer[i + c] *= g;
        }
        _gain = g;
        return n;
    }
}

/// <summary>
/// Last stage before the device: a look-ahead peak limiter. The stems of a song are mastered to
/// be played one by one, so their sum easily goes past full scale (+3 dB and more). Instead of
/// bending each loud sample (which crunches and sounds metallic), it sees a peak coming
/// <see cref="LookaheadMs"/> early and turns the whole sound down smoothly just enough for it to
/// fit under <see cref="Ceiling"/>, then lets it back up. Below the ceiling the audio is untouched,
/// only delayed by the look-ahead.
/// </summary>
public sealed class PeakLimiterSampleProvider : ISampleProvider
{
    public const float Ceiling = 0.9f;      // ≈ −0.9 dBFS: room for the device's own conversion
    public const double LookaheadMs = 5;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _look;             // look-ahead, in frames (the min window and the ramp)
    private readonly float _release;        // per frame, back towards 1 (≈ 150 ms)

    private readonly float[] _delay;        // the last _look - 1 frames, interleaved
    private int _delayPos;

    // sliding minimum of the needed gain over the last _look frames (monotonic queue)
    private readonly float[] _minVal;
    private readonly long[] _minAt;
    private int _minHead, _minCount;

    // running average of that minimum over the last _look frames: the smooth attack ramp
    private readonly float[] _ramp;
    private int _rampPos;
    private double _rampSum;

    private long _frame;
    private float _gain = 1f;
    private float[] _scratch = [];

    public PeakLimiterSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        int rate = source.WaveFormat.SampleRate;
        _look = Math.Max(2, (int)Math.Round(rate * LookaheadMs / 1000));
        _release = 1f - MathF.Exp(-1f / (0.150f * rate));
        _delay = new float[(_look - 1) * _channels];
        _minVal = new float[_look];
        _minAt = new long[_look];
        _ramp = new float[_look];
        Reset();
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>How late the limited audio comes out, in milliseconds.</summary>
    public double DelayMs => 1000.0 * (_look - 1) / _source.WaveFormat.SampleRate;

    /// <summary>Forgets the audio in flight (on a seek: what is queued belongs to the old position).</summary>
    public void Reset()
    {
        Array.Clear(_delay);
        _delayPos = 0;
        _minHead = _minCount = 0;
        Array.Fill(_ramp, 1f);
        _rampPos = 0;
        _rampSum = _look;
        _frame = 0;
        _gain = 1f;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_scratch.Length < count) _scratch = new float[count];
        int n = _source.Read(_scratch, 0, count);
        n -= n % _channels;
        int dl = _delay.Length;
        for (int i = 0; i < n; i += _channels)
        {
            // 1. the gain this incoming frame needs to stay under the ceiling
            float peak = 0;
            for (int c = 0; c < _channels; c++) peak = Math.Max(peak, Math.Abs(_scratch[i + c]));
            float need = peak > Ceiling ? Ceiling / peak : 1f;

            // 2. the lowest need in the look-ahead window
            while (_minCount > 0 && _minVal[(_minHead + _minCount - 1) % _look] >= need) _minCount--;
            int tail = (_minHead + _minCount) % _look;
            _minVal[tail] = need; _minAt[tail] = _frame; _minCount++;
            if (_minAt[_minHead] <= _frame - _look) { _minHead = (_minHead + 1) % _look; _minCount--; }
            float held = _minVal[_minHead];

            // 3. averaged over the window: reaches the lowest need exactly when that frame comes out
            _rampSum += held - _ramp[_rampPos];
            _ramp[_rampPos] = held;
            _rampPos = (_rampPos + 1) % _look;
            float smooth = (float)(_rampSum / _look);

            // 4. down at once (already smooth), back up slowly
            _gain = smooth < _gain ? smooth : _gain + (smooth - _gain) * _release;

            // 5. the frame that entered _look - 1 frames ago goes out with that gain
            for (int c = 0; c < _channels; c++)
            {
                float x = _scratch[i + c];
                float y = dl == 0 ? x : _delay[_delayPos + c];
                if (dl > 0) _delay[_delayPos + c] = x;
                y *= _gain;
                buffer[offset + i + c] = Math.Clamp(y, -1f, 1f);
            }
            if (dl > 0) _delayPos = (_delayPos + _channels) % dl;
            _frame++;
            // keep the running sum honest over a long song
            if ((_frame & 0xFFFF) == 0) { double s = 0; foreach (var v in _ramp) s += v; _rampSum = s; }
        }
        return n;
    }
}
