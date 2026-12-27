using System.IO;
using MidiLyricEditor.Services;
using NAudio.Wave;
using Xunit;

namespace MidiLyricEditor.Tests;

public class AudioQualityTests
{
    private static WaveStream Stream(float[] mono, int rate, int channels = 2)
    {
        var data = new float[mono.Length * channels];
        for (int i = 0; i < mono.Length; i++)
            for (int c = 0; c < channels; c++) data[i * channels + c] = mono[i];
        var bytes = new byte[data.Length * 4];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        return new RawSourceWaveStream(new MemoryStream(bytes), WaveFormat.CreateIeeeFloatWaveFormat(rate, channels));
    }

    private static float[] Noise(int n, double gain, int seed = 1)
    {
        var r = new Random(seed);
        var x = new float[n];
        for (int i = 0; i < n; i++) x[i] = (float)((r.NextDouble() * 2 - 1) * gain);
        return x;
    }

    /// <summary>Windowed-sinc low pass (Blackman, 511 taps): what a low-bitrate encoder does to the treble.</summary>
    private static float[] LowPass(float[] x, double cutoffHz, int rate)
    {
        const int taps = 511;
        var h = new double[taps];
        double fc = cutoffHz / rate;
        for (int i = 0; i < taps; i++)
        {
            int m = i - taps / 2;
            double sinc = m == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * m) / (Math.PI * m);
            double w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (taps - 1));
            h[i] = sinc * w;
        }
        var y = new float[x.Length];
        for (int i = 0; i < x.Length; i++)
        {
            double s = 0;
            for (int k = 0; k < taps; k++) { int j = i - k; if (j >= 0) s += h[k] * x[j]; }
            y[i] = (float)s;
        }
        return y;
    }

    [Fact]
    public void Full_range_audio_is_good()
    {
        using var s = Stream(Noise(44100 * 8, 0.3), 44100);
        var q = AudioQuality.Analyze(s, null, 0);
        Assert.Equal(AudioQualityLevel.Good, q.Level);
        Assert.Null(q.CutoffHz);
    }

    [Fact]
    public void The_youtube_16_khz_cut_is_not_flagged()
    {
        using var s = Stream(LowPass(Noise(44100 * 8, 0.3), 16_000, 44100), 44100);
        var q = AudioQuality.Analyze(s, null, 0);
        Assert.Equal(AudioQualityLevel.Good, q.Level);
        Assert.InRange(q.CutoffHz ?? 0, 15_500, 16_500);
    }

    [Fact]
    public void A_low_bitrate_cut_is_bad()
    {
        using var s = Stream(LowPass(Noise(44100 * 8, 0.3), 9_000, 44100), 44100);
        var q = AudioQuality.Analyze(s, null, 0);
        Assert.Equal(AudioQualityLevel.Bad, q.Level);
        Assert.InRange(q.CutoffHz ?? 0, 8_500, 9_500);
        Assert.Contains("agudos cortados", q.Summary);
    }

    [Fact]
    public void A_14_khz_cut_is_fair()
    {
        using var s = Stream(LowPass(Noise(44100 * 8, 0.3), 14_000, 44100), 44100);
        Assert.Equal(AudioQualityLevel.Fair, AudioQuality.Analyze(s, null, 0).Level);
    }

    [Fact]
    public void Low_sample_rate_clipping_quiet_and_short_audio_are_bad()
    {
        using (var s = Stream(Noise(22050 * 8, 0.3), 22050))
            Assert.Contains("frecuencia de muestreo baja", AudioQuality.Analyze(s, null, 0).Summary);

        var loud = Noise(44100 * 8, 3.0);
        for (int i = 0; i < loud.Length; i++) loud[i] = Math.Clamp(loud[i], -1f, 1f);
        using (var s = Stream(loud, 44100))
            Assert.Contains("saturado", AudioQuality.Analyze(s, null, 0).Summary);

        using (var s = Stream(Noise(44100 * 8, 0.005), 44100))
            Assert.Contains("volumen muy bajo", AudioQuality.Analyze(s, null, 0).Summary);

        using (var s = Stream(Noise(44100 * 8, 0.3), 44100))
        {
            var q = AudioQuality.Analyze(s, null, lyricsEndMs: 60_000);
            Assert.True(q.IsBad);
            Assert.Contains("acaba antes que la letra", q.Summary);
        }
    }

    private static WaveStream Stereo(Func<int, (float L, float R)> f)
    {
        var bytes = new byte[44100 * 8 * 8];
        var data = new float[44100 * 8 * 2];
        for (int i = 0; i < data.Length / 2; i++) (data[2 * i], data[2 * i + 1]) = f(i);
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        return new RawSourceWaveStream(new MemoryStream(bytes), WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
    }

    [Fact]
    public void Channel_faults_and_hidden_clipping_are_found()
    {
        var x = Noise(44100 * 8, 0.3);
        var y = Noise(44100 * 8, 0.3, seed: 2);
        using (var s = Stereo(i => (x[i], -x[i]))) Assert.Contains("contrafase", AudioQuality.Analyze(s, null, 0).Summary);
        using (var s = Stereo(i => (0, x[i]))) Assert.Contains("canal derecho", AudioQuality.Analyze(s, null, 0).Summary);
        using (var s = Stereo(i => (x[i], x[i])))
        {
            var q = AudioQuality.Analyze(s, null, 0);
            Assert.True(q.IsMono);
            Assert.Equal(AudioQualityLevel.Good, q.Level);                 // worth a note, not a fault
        }
        using (var s = Stereo(i => (x[i], y[i]))) Assert.False(AudioQuality.Analyze(s, null, 0).IsMono);
        // clipped at full scale, then turned down
        using (var s = Stereo(i => (Math.Clamp(x[i] * 12, -1, 1) * 0.8f, Math.Clamp(y[i] * 12, -1, 1) * 0.8f)))
            Assert.Contains("saturado", AudioQuality.Analyze(s, null, 0).Summary);
    }

    /// <summary>NVorbis fails when it jumps to some positions of good files.</summary>
    private sealed class Tripping(WaveStream inner, int every) : WaveStream
    {
        private int _jumps;
        public override WaveFormat WaveFormat => inner.WaveFormat;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set { _jumps++; inner.Position = value; } }
        public override int Read(byte[] buffer, int offset, int count) =>
            _jumps % every == 0 ? throw new IndexOutOfRangeException() : inner.Read(buffer, offset, count);
    }

    [Fact]
    public void A_few_positions_that_cannot_be_read_do_not_condemn_the_file()
    {
        using (var s = new Tripping(Stream(Noise(44100 * 8, 0.3), 44100), every: 10))
            Assert.Equal(AudioQualityLevel.Good, AudioQuality.Analyze(s, null, 0).Level);
        using (var s = new Tripping(Stream(Noise(44100 * 8, 0.3), 44100), every: 1))
            Assert.ThrowsAny<Exception>(() => AudioQuality.Analyze(s, null, 0));
    }

    [Fact]
    public void Two_files_are_compared_in_what_got_worse()
    {
        using var a = Stream(Noise(44100 * 8, 0.3), 44100);
        using var b = Stream(LowPass(Noise(44100 * 8, 0.3), 11_000, 44100), 44100);
        var good = AudioQuality.Analyze(a, null, 0);
        var bad = AudioQuality.Analyze(b, null, 0);
        Assert.NotEmpty(good.WorseIn(bad));
        Assert.Empty(bad.WorseIn(good));
    }

    [Fact]
    public void A_missing_file_is_reported_not_thrown()
    {
        var q = AudioQuality.Analyze(Path.Combine(Path.GetTempPath(), "no-such-audio-" + Guid.NewGuid() + ".mp3"));
        Assert.True(q.IsBad);
    }
}
