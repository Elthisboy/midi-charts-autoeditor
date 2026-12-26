using MidiLyricEditor.Services;
using NAudio.Wave;
using Xunit;

namespace MidiLyricEditor.Tests;

public class AudioDynamicsTests
{
    private const int Rate = 44100;

    /// <summary>A stereo sine of the given amplitude, as a sample provider.</summary>
    private sealed class Sine(float amp, double hz = 220) : ISampleProvider
    {
        private long _n;
        public float Amp { get; set; } = amp;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i += 2, _n++)
                buffer[offset + i] = buffer[offset + i + 1] = Amp * (float)Math.Sin(2 * Math.PI * hz * _n / Rate);
            return count;
        }
    }

    private static float[] Take(ISampleProvider p, int frames)
    {
        var buf = new float[frames * 2];
        int done = 0;
        while (done < buf.Length) done += p.Read(buf, done, Math.Min(882, buf.Length - done));   // device-sized blocks
        return buf;
    }

    [Fact]
    public void Limiter_leaves_audio_under_the_ceiling_untouched()
    {
        var lim = new PeakLimiterSampleProvider(new Sine(0.8f));
        var outp = Take(lim, Rate);
        var dry = Take(new Sine(0.8f), Rate);
        int delay = (int)Math.Round(lim.DelayMs * Rate / 1000);
        for (int f = delay; f < Rate; f++)
            Assert.Equal(dry[(f - delay) * 2], outp[f * 2], 6);
    }

    [Fact]
    public void Limiter_keeps_a_loud_sum_under_the_ceiling_without_bending_the_wave()
    {
        var src = new Sine(1.6f);
        var lim = new PeakLimiterSampleProvider(src);
        var outp = Take(lim, Rate * 2);
        Assert.All(outp, x => Assert.True(Math.Abs(x) <= PeakLimiterSampleProvider.Ceiling + 1e-5f, $"{x}"));

        // after it settles it is the same sine, just quieter: a plain gain, no clipping of the tops
        var dry = Take(new Sine(1.6f), Rate * 2);
        int delay = (int)Math.Round(lim.DelayMs * Rate / 1000);
        double gain = PeakLimiterSampleProvider.Ceiling / 1.6;
        for (int f = Rate; f < Rate * 2; f++)
            Assert.Equal(dry[(f - delay) * 2] * gain, outp[f * 2], 2);
    }

    [Fact]
    public void Limiter_recovers_after_a_loud_moment()
    {
        var src = new Sine(1.6f);
        var lim = new PeakLimiterSampleProvider(src);
        Take(lim, Rate / 2);
        src.Amp = 0.5f;
        var outp = Take(lim, Rate * 2);
        // a second later it plays the quiet part at full level again
        float peak = outp.Skip(outp.Length - Rate).Max(Math.Abs);
        Assert.InRange(peak, 0.49f, 0.51f);
    }

    [Fact]
    public void Volume_glides_instead_of_jumping()
    {
        var vol = new SmoothVolumeSampleProvider(new ConstantOne(), 0f);   // DC in: the output is the gain itself
        vol.Volume = 1f;
        var outp = Take(vol, Rate / 10);
        for (int f = 1; f < Rate / 10; f++)
            Assert.True(outp[f * 2] - outp[(f - 1) * 2] < 0.01f, "a step jumps");
        Assert.InRange(outp[^1], 0.99f, 1.0f);   // there within ~50 ms
    }

    private sealed class ConstantOne : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
        public int Read(float[] buffer, int offset, int count) { Array.Fill(buffer, 1f, offset, count); return count; }
    }
}
