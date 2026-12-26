using NAudio.Wave;

namespace MidiLyricEditor.Services;

/// <summary>
/// Plays slower (or faster) without moving the pitch, so a fast line can be charted syllable by
/// syllable. WSOLA: the sound is cut into overlapping windows that are laid down at a different
/// rate, and before each one it looks for the offset (± ~10 ms) whose waveform best continues the
/// previous window — that search is what keeps it from sounding metallic.
///
/// At speed 1 it hands the audio through untouched, so nothing is lost while playing normally.
/// </summary>
public sealed class SpeedSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _win;         // window, in frames
    private readonly int _half;        // half a window: the hop of the finished audio
    private readonly int _seek;        // how far to look for the best match, in frames
    private readonly float[] _window;  // Hann

    private float[] _in;               // input frames (interleaved)
    private int _inFrames;
    private double _readPos;           // analysis position inside _in, in frames
    private double _prevUsed = -1;     // where the previous window was taken from

    private readonly float[] _tail;    // second half of the previous window, waiting to be added
    private readonly float[] _ready;   // finished audio, half a window at a time
    private int _readyCount, _readyRead;

    private volatile float _speed = 1f;

    public SpeedSampleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
        _channels = WaveFormat.Channels;
        int rate = WaveFormat.SampleRate;
        _win = Math.Max(256, rate / 20 / 2 * 2);   // ≈ 50 ms, even
        _half = _win / 2;
        _seek = Math.Max(64, rate / 100);          // ≈ 10 ms
        _window = new float[_win];
        for (int i = 0; i < _win; i++) _window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / _win));
        _in = new float[(_win * 4 + _seek * 2) * _channels];
        _tail = new float[_half * _channels];
        _ready = new float[_half * _channels];
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>1 = normal; 0.5 = half speed with the same pitch. Clamped to 0.25–2.</summary>
    public float Speed
    {
        get => _speed;
        set
        {
            float v = Math.Clamp(value, 0.25f, 2f);
            if (Math.Abs(v - _speed) < 0.001f) return;
            bool wasNormal = IsNormal(_speed);
            _speed = v;
            if (wasNormal || IsNormal(v)) Reset();   // entering or leaving passthrough: start clean
        }
    }

    private static bool IsNormal(float s) => s is >= 0.999f and <= 1.001f;

    /// <summary>Throws away what is half-processed (on seek, stop or a speed change).</summary>
    public void Reset()
    {
        _inFrames = 0; _readPos = 0; _prevUsed = -1;
        _readyCount = 0; _readyRead = 0;
        Array.Clear(_tail);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        float speed = _speed;
        if (IsNormal(speed) && _readyRead >= _readyCount) return _source.Read(buffer, offset, count);

        int framesWanted = count / _channels;
        int written = 0;
        while (written < framesWanted)
        {
            if (_readyRead >= _readyCount && !FillOneWindow(speed)) break;
            int take = Math.Min(framesWanted - written, _readyCount - _readyRead);
            Array.Copy(_ready, _readyRead * _channels, buffer, offset + written * _channels, take * _channels);
            _readyRead += take;
            written += take;
        }
        return written * _channels;
    }

    /// <summary>Lays one window down (overlap-add); false when the source has nothing left.</summary>
    private bool FillOneWindow(float speed)
    {
        if (!EnsureInput((int)_readPos + _win + _seek + 2)) return false;
        int pos = BestOffset((int)_readPos);
        if (pos + _win >= _inFrames) return false;

        for (int f = 0; f < _half; f++)
        {
            int a = (pos + f) * _channels, b = (pos + _half + f) * _channels, o = f * _channels;
            for (int c = 0; c < _channels; c++)
            {
                _ready[o + c] = _tail[o + c] + _in[a + c] * _window[f];
                _tail[o + c] = _in[b + c] * _window[_half + f];
            }
        }
        _readyCount = _half;
        _readyRead = 0;
        _prevUsed = pos;
        _readPos += _half * speed;
        TrimInput();
        return true;
    }

    /// <summary>WSOLA: the offset near the nominal position that best continues the previous window.</summary>
    private int BestOffset(int nominal)
    {
        int last = Math.Max(0, _inFrames - _win - 1);
        if (_prevUsed < 0) return Math.Clamp(nominal, 0, last);
        int template = (int)_prevUsed + _half;
        if (template + _win >= _inFrames) return Math.Clamp(nominal, 0, last);

        int lo = Math.Max(0, nominal - _seek), hi = Math.Min(last, nominal + _seek);
        if (hi <= lo) return Math.Clamp(nominal, 0, last);

        double best = double.NegativeInfinity;
        int bestPos = Math.Clamp(nominal, lo, hi);
        for (int p = lo; p <= hi; p += 8)                 // coarse search: plenty at 44 kHz
        {
            double sum = 0;
            for (int f = 0; f < _win; f += 16)            // and a coarse correlation, first channel only
                sum += _in[(template + f) * _channels] * _in[(p + f) * _channels];
            if (sum > best) { best = sum; bestPos = p; }
        }
        return bestPos;
    }

    private bool EnsureInput(int frames)
    {
        if (_inFrames >= frames) return true;
        if (_in.Length < frames * _channels) Array.Resize(ref _in, frames * _channels * 2);
        while (_inFrames < frames)
        {
            int want = Math.Min(_win * 2, frames - _inFrames) * _channels;
            int read = _source.Read(_in, _inFrames * _channels, want);
            if (read <= 0) return false;                  // end of the song
            _inFrames += read / _channels;
        }
        return true;
    }

    /// <summary>Drops the input that is already behind the analysis position.</summary>
    private void TrimInput()
    {
        int keepFrom = (int)Math.Max(0, Math.Min(_readPos, _prevUsed < 0 ? _readPos : _prevUsed) - _seek - 1);
        if (keepFrom < _win * 2) return;
        int keep = _inFrames - keepFrom;
        Array.Copy(_in, keepFrom * _channels, _in, 0, keep * _channels);
        _inFrames = keep;
        _readPos -= keepFrom;
        if (_prevUsed >= 0) _prevUsed -= keepFrom;
    }
}
