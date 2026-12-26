using System.IO;
using MidiLyricEditor.Services;
using NAudio.Wave;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>.mp3 files start on the same sample as in YARG / Clone Hero (BASS).</summary>
public class Mp3GaplessTests
{
    /// <summary>The first frame of an MPEG-1 Layer III stereo file at 44.1 kHz with a Xing/Info header.</summary>
    private static byte[] Frame(string tag, int delay, int padding, string encoder = "LAME3.100")
    {
        var data = new byte[600];
        data[0] = 0xFF; data[1] = 0xFB; data[2] = 0x90; data[3] = 0x64;     // MPEG-1 L3, 128 kbps, 44.1 kHz, joint stereo
        int x = 4 + 32;
        if (tag == "VBRI")
        {
            "VBRI"u8.CopyTo(data.AsSpan(36));
            data[36 + 4] = 0; data[36 + 5] = 1;
            data[36 + 6] = (byte)(delay >> 8); data[36 + 7] = (byte)delay;
            return data;
        }
        System.Text.Encoding.ASCII.GetBytes(tag).CopyTo(data, x);
        data[x + 7] = 0x0F;                                                  // frames, bytes, toc, quality
        int p = x + 8 + 4 + 4 + 100 + 4;
        System.Text.Encoding.ASCII.GetBytes(encoder).CopyTo(data, p);
        data[p + 21] = (byte)(delay >> 4);
        data[p + 22] = (byte)((delay & 0x0F) << 4 | padding >> 8);
        data[p + 23] = (byte)padding;
        return data;
    }

    [Theory]
    [InlineData("Info", 576, 1728)]       // CBR (ffmpeg / LAME): Windows plays the header frame and the delay
    [InlineData("Xing", 576, 576)]        // VBR: Windows already skips the header frame
    [InlineData("VBRI", 2353, 1824)]      // Fraunhofer: its delay includes the decoder's 529 samples
    public void The_samples_to_skip_depend_on_the_kind_of_header(string tag, int delay, int skip)
    {
        var h = Mp3Gapless.Parse(Frame(tag, delay, 900));
        Assert.NotNull(h);
        Assert.Equal(44100, h!.Value.SampleRate);
        Assert.Equal(skip, h.Value.Skip);
    }

    [Fact]
    public void A_file_without_a_header_is_left_alone()
    {
        var data = Frame("Info", 576, 0);
        data[36] = (byte)'X'; data[37] = (byte)'X';
        Assert.Null(Mp3Gapless.Parse(data));
        Assert.Null(Mp3Gapless.Parse(new byte[100]));
    }

    [Fact]
    public void An_ffmpeg_tag_is_read_like_a_lame_one()
    {
        var h = Mp3Gapless.Parse(Frame("Info", 576, 1828, "Lavc60.31"))!.Value;
        Assert.Equal(576, h.EncoderDelay);
        Assert.Equal(1828, h.Padding);
    }

    [Fact]
    public void The_trimmed_stream_starts_later_and_seeks_in_its_own_time()
    {
        var format = new WaveFormat(1000, 16, 1);
        var bytes = new byte[2000];
        for (int i = 0; i < 1000; i++) BitConverter.GetBytes((short)i).CopyTo(bytes, i * 2);
        using var trimmed = new TrimmedWaveStream(new RawSourceWaveStream(new MemoryStream(bytes), format), 100 * 2);

        Assert.Equal(900 * 2, trimmed.Length);
        var buf = new byte[4];
        trimmed.Read(buf, 0, 4);
        Assert.Equal(100, BitConverter.ToInt16(buf, 0));
        Assert.Equal(4, trimmed.Position);

        trimmed.Position = 50 * 2;
        trimmed.Read(buf, 0, 2);
        Assert.Equal(150, BitConverter.ToInt16(buf, 0));

        trimmed.Position = 0;
        trimmed.Read(buf, 0, 2);
        Assert.Equal(100, BitConverter.ToInt16(buf, 0));
    }
}
