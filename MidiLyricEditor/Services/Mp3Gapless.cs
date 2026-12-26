using System.IO;
using NAudio.Wave;

namespace MidiLyricEditor.Services;

/// <summary>
/// Opens an .mp3 so it starts on the same sample as in the games. YARG and Clone Hero decode with
/// BASS, which reads the file's gapless header (the Xing/Info frame and its LAME delay) and drops
/// that silent header frame plus the encoder delay. Windows' decoder ignores the header and plays
/// them as silence, so without this every .mp3 that has one (most of them) sounds 30–60 ms later in
/// the editor than in the game: notes that look right here land late there, and the time measured
/// when aligning two recordings is off by the difference between their headers.
/// Measured sample by sample against YARG's own bass.dll on 24 songs of the user's library:
/// no header → identical; "Info" (CBR, ffmpeg/LAME) → Windows plays the header frame, so it is
/// <c>frame + encoder delay</c> late; "Xing" (VBR) → Windows already skips that frame, only the
/// encoder delay is late; "VBRI" (Fraunhofer) → its delay counts the decoder's 529 samples, which
/// Windows already drops.
/// </summary>
public static class Mp3Gapless
{
    /// <summary>Gapless information of an .mp3, in samples at <see cref="SampleRate"/>.</summary>
    public readonly record struct Header(string Tag, int SampleRate, int HeaderFrameSamples, int EncoderDelay, int Padding)
    {
        /// <summary>Samples at the start that Windows plays and the games don't.</summary>
        public int Skip => Tag switch
        {
            "Info" => HeaderFrameSamples + EncoderDelay,
            "Xing" => EncoderDelay,
            "VBRI" => Math.Max(0, EncoderDelay - DecoderDelay),
            _ => 0,
        };
    }

    /// <summary>The MP3 decoder's own delay, which every decoder (Windows' too) already removes.</summary>
    public const int DecoderDelay = 529;

    /// <summary>Opens the file trimmed the way the games play it.</summary>
    public static WaveStream Open(string path)
    {
        var reader = new AudioFileReader(path);
        var header = ReadHeader(path);
        if (header is not { Skip: > 0 } h) return reader;
        long frames = (long)Math.Round(h.Skip * (double)reader.WaveFormat.SampleRate / h.SampleRate);
        return new TrimmedWaveStream(reader, frames * reader.WaveFormat.BlockAlign);
    }

    /// <summary>The Xing/Info (or VBRI) header of the first frame, or null when the file has none.</summary>
    public static Header? ReadHeader(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var head = new byte[10];
            if (fs.Read(head, 0, 10) < 10) return null;
            long start = 0;
            if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
            {
                int size = (head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14 | (head[8] & 0x7F) << 7 | (head[9] & 0x7F);
                start = 10 + size + ((head[5] & 0x10) != 0 ? 10 : 0);
            }
            fs.Position = start;
            var buf = new byte[64 * 1024];
            int n = fs.Read(buf, 0, buf.Length);
            return Parse(buf.AsSpan(0, n));
        }
        catch { return null; }
    }

    private static readonly int[] Mpeg1Rates = [44100, 48000, 32000];

    /// <summary>Reads the first frame after the ID3 tag.</summary>
    public static Header? Parse(ReadOnlySpan<byte> data)
    {
        // the first frame sync (some tags leave a few zero bytes before it)
        int f = -1;
        for (int i = 0; i + 4 <= data.Length && i < 4096; i++)
            if (data[i] == 0xFF && (data[i + 1] & 0xE0) == 0xE0 && ((data[i + 1] >> 1) & 3) == 1 && ((data[i + 2] >> 2) & 3) != 3)
            { f = i; break; }
        if (f < 0) return null;

        int version = (data[f + 1] >> 3) & 3;               // 3 = MPEG-1, 2 = MPEG-2, 0 = MPEG-2.5
        bool mpeg1 = version == 3;
        int rate = Mpeg1Rates[(data[f + 2] >> 2) & 3] / (mpeg1 ? 1 : version == 2 ? 2 : 4);
        bool mono = (data[f + 3] >> 6) == 3;
        int frameSamples = mpeg1 ? 1152 : 576;
        int sideInfo = mpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17);

        int x = f + 4 + sideInfo;
        if (x + 8 <= data.Length && (Is(data, x, "Xing") || Is(data, x, "Info")))
        {
            uint flags = (uint)(data[x + 4] << 24 | data[x + 5] << 16 | data[x + 6] << 8 | data[x + 7]);
            int p = x + 8;
            if ((flags & 1) != 0) p += 4;                   // frames
            if ((flags & 2) != 0) p += 4;                   // bytes
            if ((flags & 4) != 0) p += 100;                 // seek table
            if ((flags & 8) != 0) p += 4;                   // quality
            // the LAME extension (also written by ffmpeg as "Lavc…"): delay and padding, 12 bits each
            int delay = 0, padding = 0;
            if (p + 24 <= data.Length && IsEncoderTag(data.Slice(p, 4)))
            {
                int d = data[p + 21] << 4 | data[p + 22] >> 4;
                int pad = (data[p + 22] & 0x0F) << 8 | data[p + 23];
                if (d <= 4096 && pad <= 4096) { delay = d; padding = pad; }
            }
            return new Header(Is(data, x, "Xing") ? "Xing" : "Info", rate, frameSamples, delay, padding);
        }
        if (f + 36 + 8 <= data.Length && Is(data, f + 36, "VBRI"))
        {
            int d = data[f + 36 + 6] << 8 | data[f + 36 + 7];
            return new Header("VBRI", rate, frameSamples, d <= 4096 ? d : 0, 0);
        }
        return null;
    }

    private static bool Is(ReadOnlySpan<byte> data, int at, string tag)
    {
        for (int i = 0; i < tag.Length; i++)
            if (data[at + i] != tag[i]) return false;
        return true;
    }

    private static bool IsEncoderTag(ReadOnlySpan<byte> four)
    {
        foreach (var b in four)
            if (b < 0x20 || b > 0x7E) return false;
        return true;
    }
}

/// <summary>A stream that starts <c>skipBytes</c> into another one (what the game never plays).</summary>
public sealed class TrimmedWaveStream : WaveStream
{
    private readonly WaveStream _source;
    private readonly long _skip;
    /// <summary>Bytes still to throw away: from the very start it reads past them instead of seeking (seeks in an .mp3 are not sample-exact).</summary>
    private long _pending;

    public TrimmedWaveStream(WaveStream source, long skipBytes)
    {
        _source = source;
        _skip = skipBytes;
        _pending = source.Position == 0 ? skipBytes : 0;
        if (_pending == 0) source.Position = skipBytes;
    }

    public override WaveFormat WaveFormat => _source.WaveFormat;
    public override long Length => Math.Max(0, _source.Length - _skip);

    public override long Position
    {
        get => Math.Max(0, _source.Position + _pending - _skip);
        set
        {
            if (value <= 0)
            {
                _source.Position = 0;
                _pending = _skip;
            }
            else
            {
                _source.Position = value + _skip;
                _pending = 0;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        while (_pending > 0)
        {
            int read = _source.Read(buffer, offset, (int)Math.Min(count, _pending));
            if (read <= 0) return 0;
            _pending -= read;
        }
        return _source.Read(buffer, offset, count);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _source.Dispose();
        base.Dispose(disposing);
    }
}
