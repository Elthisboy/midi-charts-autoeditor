using System.IO;
using NAudio.MediaFoundation;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OggVorbisEncoder;

namespace MidiLyricEditor.Services;

/// <summary>One audio file in, one audio file out: cut, pad, fade and (if needed) retime.</summary>
public sealed class AudioEditOptions
{
    public required string Source { get; init; }

    /// <summary>Where to write it. The extension decides the format: .ogg (Vorbis) or .wav.</summary>
    public required string Destination { get; init; }

    /// <summary>Time cut from the front. Negative = that much silence added before the audio.</summary>
    public double StartMs { get; init; }

    /// <summary>Keep the audio up to this point (null = to its end).</summary>
    public double? EndMs { get; init; }

    /// <summary>Fade in at the cut so it does not click.</summary>
    public double FadeInMs { get; init; } = 15;

    /// <summary>Fade out before the end cut (a second or two sounds like an ending, not like a hang-up).</summary>
    public double FadeOutMs { get; init; }

    /// <summary>1 = as it is; 1.004 = played 0,4 % faster, to match a master that runs slower.</summary>
    public double Speed { get; init; } = 1.0;

    /// <summary>
    /// Vorbis VBR quality. Only up to <see cref="AudioEdit.MaxQuality"/>: above that the managed
    /// encoder's tunings are broken (see there).
    /// </summary>
    public float Quality { get; init; } = AudioEdit.MaxQuality;
}

public sealed record AudioEditResult(string Path, double DurationMs, long Bytes, int SampleRate, int Channels);

/// <summary>
/// Reads any audio the machine can decode (.ogg, .mp3, .wav, .flac, .m4a, .wma) and writes it back
/// cut, padded and faded — as Ogg Vorbis, the format Clone Hero, YARG and this editor all play.
/// The encoder is managed code (OggVorbisEncoder), so nothing external has to be installed.
/// </summary>
public static class AudioEdit
{
    /// <summary>Everything that can be opened here (.opus needs the AI engine's converter first).</summary>
    public static readonly string[] ReadableExtensions = [".ogg", ".mp3", ".wav", ".flac", ".m4a", ".aac", ".wma", ".aiff", ".aif"];

    public static bool CanRead(string path) => ReadableExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Vorbis accepts other rates, but the setup templates of the encoder stop here.</summary>
    private const int MaxRate = 48000, MinRate = 8000;

    /// <summary>
    /// The highest Vorbis quality this encoder can be trusted with (≈ 160 kbps in stereo).
    /// Measured on a two-tone signal: up to 0,5 the noise floor keeps going down (−50 dB at 0,1,
    /// −60 dB at 0,5), and from 0,6 up the managed port's tunings fall apart — the second tone
    /// loses 5 to 20 dB and the noise floor jumps to −22 dB, which in music comes out as bursts of
    /// distortion. Asking for "more quality" made the audio worse, so the knob stops here; for a
    /// copy with no loss at all the caller writes a .wav instead.
    /// </summary>
    public const float MaxQuality = 0.5f;

    public static AudioEditResult Run(AudioEditOptions o, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        using var reader = OpenReader(o.Source);
        ISampleProvider chain = reader.ToSampleProvider();
        int channels = chain.WaveFormat.Channels;
        if (channels > 2)
        {
            var multi = new MultiplexingSampleProvider([chain], 2);
            multi.ConnectInputToOutput(0, 0);
            multi.ConnectInputToOutput(1, 1);
            chain = multi;
            channels = 2;
        }

        int sourceRate = chain.WaveFormat.SampleRate;
        if (Math.Abs(o.Speed - 1.0) > 1e-6)
            chain = new WdlResamplingSampleProvider(new SpoofRate(chain, (int)Math.Round(sourceRate * o.Speed)), sourceRate);
        int rate = Math.Clamp(sourceRate, MinRate, MaxRate);
        if (rate != sourceRate) chain = new WdlResamplingSampleProvider(chain, rate);

        // the length a decoder reports can be rounded (Media Foundation gives whole seconds for
        // .flac), so it is only used as an estimate: without an end cut the file is read to its end
        double sourceMs = reader.TotalTime.TotalMilliseconds / Math.Max(0.01, o.Speed);
        double startMs = Math.Max(0, o.StartMs);
        long skip = Frames(startMs, rate);
        long pad = Frames(Math.Max(0, -o.StartMs), rate);
        long fadeIn = Frames(Math.Max(0, o.FadeInMs), rate);
        long fadeOut = Frames(Math.Max(0, o.FadeOutMs), rate);
        long rest = Math.Max(1, Frames(Math.Max(0, sourceMs - startMs), rate));
        long keep = o.EndMs is { } endMs ? Math.Max(1, Frames(Math.Max(0, endMs - startMs), rate))
                  : fadeOut > 0 ? rest                     // a fade needs to know where the end is
                  : long.MaxValue;
        long expected = keep == long.MaxValue ? rest : keep;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.Destination))!);
        var temp = o.Destination + ".tmp";
        if (File.Exists(temp)) File.Delete(temp);

        long written = 0;
        bool wav = Path.GetExtension(o.Destination).Equals(".wav", StringComparison.OrdinalIgnoreCase);
        AppLog.Write($"audioedit: {Path.GetFileName(o.Source)} ({reader.GetType().Name}, {rate} Hz, {channels} ch, {sourceMs:0} ms) " +
                     $"→ {Path.GetFileName(o.Destination)} inicio {o.StartMs:0.##} ms, fin {(o.EndMs?.ToString("0.##") ?? "-")}, salta {skip} muestras");
        using (ISink sink = wav ? new WavSink(temp, rate, channels) : new OggSink(temp, rate, channels, o.Quality))
        {
            const int block = 4096;
            var buffer = new float[block * channels];

            // drop the head
            for (long left = skip * channels; left > 0;)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(buffer.Length, left);
                int got = chain.Read(buffer, 0, want - want % channels);
                if (got <= 0) break;
                left -= got;
            }

            // silence in front
            if (pad > 0)
            {
                Array.Clear(buffer);
                for (long left = pad; left > 0;)
                {
                    int frames = (int)Math.Min(block, left);
                    sink.Write(buffer, frames);
                    left -= frames;
                }
            }

            // the part that stays
            while (written < keep)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(block, keep - written) * channels;
                int got = chain.Read(buffer, 0, want);
                if (got <= 0) break;
                int frames = got / channels;
                ApplyFade(buffer, frames, channels, written, keep, fadeIn, fadeOut);
                sink.Write(buffer, frames);
                written += frames;
                progress?.Report(Math.Min(1.0, written / (double)expected));
            }
        }

        if (File.Exists(o.Destination)) File.Delete(o.Destination);
        File.Move(temp, o.Destination);
        double duration = TryDurationMs(o.Destination) ?? (pad + written) * 1000.0 / rate;
        return new AudioEditResult(o.Destination, duration, new FileInfo(o.Destination).Length, rate, channels);
    }

    /// <summary>Length of an audio file in ms, or null when it cannot be read.</summary>
    public static double? TryDurationMs(string path)
    {
        try
        {
            using var reader = OpenReader(path);
            var ms = reader.TotalTime.TotalMilliseconds;
            return ms > 0 ? ms : null;
        }
        catch { return null; }
    }

    /// <summary>Opens anything the machine can decode; Windows Media Foundation covers .flac / .m4a / .wma.</summary>
    public static WaveStream OpenReader(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".ogg": return new VorbisWaveReader(path);
            case ".mp3": return Mp3Gapless.Open(path);       // starts where the games start it
            case ".wav":
            case ".aiff":
            case ".aif": return new AudioFileReader(path);
            default:
                try { MediaFoundationApi.Startup(); } catch { /* already up */ }
                return new MediaFoundationReader(path);
        }
    }

    private static long Frames(double ms, int rate) => (long)Math.Round(ms * rate / 1000.0);

    private static void ApplyFade(float[] buffer, int frames, int channels, long written, long keep, long fadeIn, long fadeOut)
    {
        if (fadeIn <= 0 && fadeOut <= 0) return;
        for (int f = 0; f < frames; f++)
        {
            long at = written + f;
            float gain = 1f;
            if (fadeIn > 0 && at < fadeIn) gain = (float)(at / (double)fadeIn);
            if (fadeOut > 0 && at > keep - fadeOut) gain = Math.Min(gain, (float)Math.Max(0, (keep - at) / (double)fadeOut));
            if (gain >= 1f) continue;
            for (int c = 0; c < channels; c++) buffer[f * channels + c] *= gain;
        }
    }

    /// <summary>Tells the resampler a different sample rate than the source really has: a speed change.</summary>
    private sealed class SpoofRate(ISampleProvider source, int rate) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Math.Max(1, rate), source.WaveFormat.Channels);
        public int Read(float[] buffer, int offset, int count) => source.Read(buffer, offset, count);
    }

    private interface ISink : IDisposable
    {
        /// <summary>Interleaved samples, <paramref name="frames"/> frames from the start of the buffer.</summary>
        void Write(float[] interleaved, int frames);
    }

    private sealed class WavSink : ISink
    {
        private readonly WaveFileWriter _writer;
        private readonly int _channels;

        public WavSink(string path, int rate, int channels)
        {
            _channels = channels;
            _writer = new WaveFileWriter(path, new WaveFormat(rate, 16, channels));
        }

        public void Write(float[] interleaved, int frames)
        {
            int n = frames * _channels;
            for (int i = 0; i < n; i++) _writer.WriteSample(Math.Clamp(interleaved[i], -1f, 1f));
        }

        public void Dispose() => _writer.Dispose();
    }

    /// <summary>Ogg Vorbis, VBR, straight from the float samples.</summary>
    private sealed class OggSink : ISink
    {
        private readonly Stream _out;
        private readonly OggStream _ogg;
        private readonly ProcessingState _state;
        private readonly int _channels;
        private float[][] _planar;
        private readonly int _tailFrames;
        private bool _closed;
        private uint _noise = 1;

        public OggSink(string path, int rate, int channels, float quality)
        {
            _channels = channels;
            _planar = Planar(channels, 4096);
            var info = VorbisInfo.InitVariableBitRate(channels, rate, Math.Clamp(quality, 0.1f, MaxQuality));
            _out = File.Create(path);
            _ogg = new OggStream(Random.Shared.Next(1, int.MaxValue));
            var comments = new Comments();
            comments.AddTag("ENCODER", "MidiLyricEditor");
            _ogg.PacketIn(HeaderPacketBuilder.BuildInfoPacket(info));
            _ogg.PacketIn(HeaderPacketBuilder.BuildCommentsPacket(comments));
            _ogg.PacketIn(HeaderPacketBuilder.BuildBooksPacket(info));
            Flush(force: true);                       // the headers get pages of their own
            _state = ProcessingState.Create(info);

            // The encoder swallows half a long block at the very beginning (1024 samples at 44,1 kHz):
            // that much silence goes in first, so the music still starts exactly at second 0 and the
            // chart stays in sync with it.
            int lead = Math.Max(0, info.CodecSetup.BlockSizes[1] / 2);
            _tailFrames = Math.Max(1, info.CodecSetup.BlockSizes[1]);
            AppLog.Write($"audioedit: vorbis {rate} Hz {channels} ch bloques {info.CodecSetup.BlockSizes[0]}/{info.CodecSetup.BlockSizes[1]}, silencio de entrada {lead}");
            if (lead > 0) Write(new float[lead * channels], lead);
        }

        public void Write(float[] interleaved, int frames)
        {
            if (frames <= 0) return;
            if (_planar[0].Length < frames) _planar = Planar(_channels, frames);
            for (int c = 0; c < _channels; c++)
            {
                var lane = _planar[c];
                // A decoded lossy file overshoots ±1 (a loud master can reach 1,25): asking the
                // encoder to store that makes it overshoot far more — peaks of 1,7 that the game
                // clips into distortion. What a sound card would play is what gets encoded.
                for (int f = 0; f < frames; f++) 
                {
                    float v = Math.Clamp(interleaved[f * _channels + c], -1f, 1f);
                    // the encoder divides by the energy of the block and overflows on sound that is almost
                    // nothing (a stem that has just gone quiet): 100 dB down, below a CD's last bit, keeps it going
                    _noise = _noise * 1664525 + 1013904223;
                    lane[f] = (float.IsFinite(v) ? v : 0f) + ((_noise >> 16) - 32768f) * 3e-10f;
                }
            }
            _state.WriteData(_planar, frames);
            Drain();
        }

        public void Dispose()
        {
            if (!_closed)
            {
                _closed = true;
                // the encoder's last block never comes out: a moment of silence takes its place
                Write(new float[_tailFrames * _channels], _tailFrames);
                _state.WriteEndOfStream();
                Drain();
                Flush(force: true);
            }
            _out.Dispose();
        }

        private void Drain()
        {
            while (!_ogg.Finished && _state.PacketOut(out var packet))
            {
                _ogg.PacketIn(packet);
                Flush(force: false);
            }
        }

        private void Flush(bool force)
        {
            // no Finished check here: it makes the stream skip pages and half the audio is lost
            while (_ogg.PageOut(out var page, force))
            {
                _out.Write(page.Header, 0, page.Header.Length);
                _out.Write(page.Body, 0, page.Body.Length);
            }
        }

        private static float[][] Planar(int channels, int frames)
        {
            var planar = new float[channels][];
            for (int c = 0; c < channels; c++) planar[c] = new float[frames];
            return planar;
        }
    }
}
