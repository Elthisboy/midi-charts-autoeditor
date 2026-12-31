using System.IO;
using NAudio.Wave;

namespace MidiLyricEditor.Services;

public enum AudioQualityLevel { Unknown, Good, Fair, Bad }

/// <summary>What the quick look at a song's audio found (the batch flags the bad ones, it never skips them).</summary>
public sealed class AudioQualityReport
{
    public AudioQualityLevel Level { get; init; }
    /// <summary>One short reason per problem found, worst first («agudos cortados en 11 kHz», …).</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public double DurationMs { get; init; }
    /// <summary>Average bitrate of the file in kbps (size / length; 0 when not worth computing).</summary>
    public int Kbps { get; init; }
    /// <summary>Where the treble stops (Hz): lossy encoders cut it, the lower the worse; null = full range.</summary>
    public double? CutoffHz { get; init; }
    /// <summary>Share of samples stuck at full scale (0–1).</summary>
    public double ClippedShare { get; init; }
    /// <summary>Loudness of the whole song (dBFS, RMS of the sampled windows).</summary>
    public double RmsDb { get; init; }

    public bool IsBad => Level == AudioQualityLevel.Bad;
    public bool IsFair => Level == AudioQualityLevel.Fair;
    /// <summary>Worth knowing but not a defect on its own («mono», «re-codificado…»): they never change the level.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>Both channels carry the same sound (or there is only one).</summary>
    public bool IsMono { get; init; }
    /// <summary>The file weighs like a good copy, but the treble was already cut by an earlier, smaller encode.</summary>
    public bool IsUpscaled { get; init; }

    /// <summary>What is worse in <paramref name="other"/> than in this audio, as short phrases (empty = nothing).</summary>
    public List<string> WorseIn(AudioQualityReport other)
    {
        var worse = new List<string>();
        if (other.Level > Level && other.Problems.Count > 0) worse.Add(other.Problems[0]);
        double mine = CutoffHz ?? SampleRate / 2.0, theirs = other.CutoffHz ?? other.SampleRate / 2.0;
        if (theirs < mine - 1500 && theirs < 18_500) worse.Add(L.F($"menos agudos (hasta {theirs / 1000:0.#} kHz; el actual llega a {mine / 1000:0.#})"));
        if (other.IsMono && !IsMono) worse.Add(L.T("suena en mono y el actual en estéreo"));
        if (other.ClippedShare > 0.003 && other.ClippedShare > ClippedShare * 2) worse.Add(L.T("está más saturado"));
        return worse;
    }

    public string Summary => Problems.Count == 0 ? "" : string.Join(", ", Problems);
}

/// <summary>
/// A fast quality check of a song's audio, without decoding all of it: the header (sample rate, channels,
/// bitrate), the spectrum of ~48 short windows across the song (lossy encoders at a low bitrate cut the
/// treble with a sharp cliff: 48 kbps ≈ 8 kHz, 64 kbps ≈ 11 kHz, 128 kbps / YouTube ≈ 16 kHz),
/// clipping and loudness. Calibrated on karaoke downloads: the usual YouTube 16 kHz cut is «good»,
/// otherwise every karaoke would be flagged.
/// </summary>
public static class AudioQuality
{
    public const double BadCutoffHz = 13_000;
    public const double FairCutoffHz = 15_000;
    private const int N = 4096;
    private const int Windows = 48;

    public static AudioQualityReport Analyze(string path, double lyricsEndMs = 0)
    {
        try
        {
            using var reader = AudioEdit.OpenReader(path);
            return Analyze(reader, path, lyricsEndMs);
        }
        catch (Exception ex)
        {
            AppLog.Write($"audio quality {Path.GetFileName(path)}: {ex.Message}");
            return new AudioQualityReport { Level = AudioQualityLevel.Bad, Problems = [L.T("no se puede leer el audio")] };
        }
    }

    internal static AudioQualityReport Analyze(WaveStream reader, string? path, double lyricsEndMs)
    {
        var fmt = reader.WaveFormat;
        int rate = fmt.SampleRate, ch = Math.Max(1, fmt.Channels);
        double durMs = reader.TotalTime.TotalMilliseconds;
        var samples = reader.ToSampleProvider();
        long frames = (long)(reader.Length / Math.Max(1, fmt.BlockAlign));

        var power = new double[N / 2 + 1];
        var window = new double[N];
        for (int i = 0; i < N; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1));
        var buf = new float[N * ch];
        var re = new double[N];
        var im = new double[N];
        long clipped = 0, counted = 0;
        double sumSq = 0, left = 0, right = 0, cross = 0;
        var peaks = new List<(float Peak, int Flat)>();
        int used = 0, failed = 0;

        for (int w = 0; w < Windows && frames > N * 2; w++)
        {
            long at = (long)((0.05 + 0.9 * w / (Windows - 1.0)) * (frames - N));
            int got;
            try
            {
                reader.Position = at * fmt.BlockAlign;
                got = ReadFully(samples, buf);
            }
            // NVorbis trips over a few positions of files that are fine (1 in ~100 stems): try the next one
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidOperationException or InvalidDataException)
            {
                if (++failed > Windows / 3) throw;
                continue;
            }
            if (got < N * ch) continue;
            peaks.Add(FlatTops(buf, ch));
            for (int i = 0; i < N; i++)
            {
                if (ch >= 2)
                {
                    double l = buf[i * ch], r = buf[i * ch + 1];
                    left += l * l; right += r * r; cross += l * r;
                }
                double m = 0;
                for (int c = 0; c < ch; c++)
                {
                    float s = buf[i * ch + c];
                    if (Math.Abs(s) >= 0.999f) clipped++;
                    m += s;
                }
                m /= ch;
                sumSq += m * m;
                re[i] = m * window[i];
                im[i] = 0;
            }
            counted += (long)N * ch;
            Fft(re, im);
            for (int k = 0; k <= N / 2; k++) power[k] += re[k] * re[k] + im[k] * im[k];
            used++;
        }

        int kbps = 0;
        if (path is not null && durMs > 1000)
            try { kbps = (int)Math.Round((new FileInfo(path).Length - Id3Size(path)) * 8.0 / durMs); } catch { /* ignore */ }

        if (used == 0)
            return new AudioQualityReport
            {
                Level = AudioQualityLevel.Bad, Problems = [L.T("el audio está vacío o es demasiado corto")],
                SampleRate = rate, Channels = ch, DurationMs = durMs, Kbps = kbps,
            };

        double? cutoff = Cutoff(power, rate);
        // clipped and turned down afterwards: the tops are flat at the same height all along the song
        float ceiling = peaks.Max(p => p.Peak);
        double flat = counted == 0 ? 0 : peaks.Where(p => p.Peak >= ceiling * 0.995f).Sum(p => (double)p.Flat) / counted;
        double clipShare = Math.Max(counted == 0 ? 0 : clipped / (double)counted, flat);
        double rmsDb = 10 * Math.Log10(sumSq / (used * (double)N) + 1e-12);
        double frameCount = used * (double)N;
        double correlation = left > 0 && right > 0 ? cross / Math.Sqrt(left * right) : 0;
        double balanceDb = ch >= 2 ? Math.Abs(10 * Math.Log10((left + 1e-9) / (right + 1e-9))) : 0;
        bool deadChannel = ch >= 2 && balanceDb > 40 && Math.Max(left, right) / frameCount > 1e-6;
        bool opposite = ch >= 2 && !deadChannel && correlation < -0.9 && balanceDb < 6;
        if (opposite || deadChannel) rmsDb = 10 * Math.Log10(Math.Max(left, right) / frameCount + 1e-12);
        bool mono = ch == 1 || !deadChannel && correlation > 0.9999 && balanceDb < 0.5;
        string ext = path is null ? "" : Path.GetExtension(path).ToLowerInvariant();
        bool upscaled = cutoff is { } cut && cut < 17_000 && (ext == ".flac" || ext is ".mp3" or ".ogg" or ".m4a" && kbps >= 224);
        bool lossy = path is not null && Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".m4a" or ".aac" or ".wma";

        var bad = new List<string>();
        var fair = new List<string>();
        if (lyricsEndMs > 0 && durMs > 0 && durMs + 2000 < lyricsEndMs)
            bad.Add(L.F($"el audio acaba antes que la letra ({MidiLyricService.FormatMs(durMs)} de {MidiLyricService.FormatMs(lyricsEndMs)})"));
        if (rate < 32_000)
            bad.Add(L.F($"frecuencia de muestreo baja ({rate / 1000.0:0.#} kHz)"));
        else if (cutoff is { } c && c < BadCutoffHz)
            bad.Add(L.F($"agudos cortados en {c / 1000:0.#} kHz (muy comprimido)"));
        else if (cutoff is { } c2 && c2 < FairCutoffHz)
            fair.Add(L.F($"agudos cortados en {c2 / 1000:0.#} kHz"));
        if (clipShare > 0.01) bad.Add(L.F($"saturado ({clipShare * 100:0.#} % de muestras al máximo)"));
        else if (clipShare > 0.003) fair.Add(L.T("algo saturado"));
        if (opposite) bad.Add(L.T("canales en contrafase (en mono no se oye)"));
        if (deadChannel) bad.Add(L.F($"solo suena el canal {(left > right ? L.T("izquierdo") : L.T("derecho"))}"));
        if (rmsDb < -35) bad.Add(L.F($"volumen muy bajo ({rmsDb:0} dB)"));
        else if (rmsDb < -28) fair.Add(L.F($"volumen bajo ({rmsDb:0} dB)"));
        if (lossy && kbps > 0 && kbps < 96 && bad.Count == 0) fair.Add(L.F($"bitrate bajo ({kbps} kbps)"));

        var notes = new List<string>();
        if (mono) notes.Add(L.T("mono"));
        if (upscaled) notes.Add(L.F($"re-codificado desde una copia peor: pesa como una buena, pero los agudos acaban en {cutoff!.Value / 1000:0.#} kHz"));

        return new AudioQualityReport
        {
            Notes = notes, IsMono = mono, IsUpscaled = upscaled,
            Level = bad.Count > 0 ? AudioQualityLevel.Bad : fair.Count > 0 ? AudioQualityLevel.Fair : AudioQualityLevel.Good,
            Problems = [.. bad, .. fair],
            SampleRate = rate, Channels = ch, DurationMs = durMs, Kbps = kbps,
            CutoffHz = cutoff, ClippedShare = clipShare, RmsDb = rmsDb,
        };
    }

    /// <summary>The window's highest sample and how many samples sit in runs of three or more at that height (flat tops).</summary>
    private static (float Peak, int Flat) FlatTops(float[] buf, int ch)
    {
        float peak = 0;
        foreach (var s in buf) peak = Math.Max(peak, Math.Abs(s));
        if (peak < 0.1f) return (peak, 0);
        int flat = 0;
        for (int c = 0; c < ch; c++)
        {
            int run = 0;
            for (int i = c; i < buf.Length; i += ch)
            {
                if (Math.Abs(buf[i]) >= peak * 0.9995f) { run++; continue; }
                if (run >= 3) flat += run;
                run = 0;
            }
            if (run >= 3) flat += run;
        }
        return (peak, flat);
    }

    /// <summary>
    /// The treble cliff of a lossy encoder: the frequency (≥ 4 kHz) with the steepest drop over ±500 Hz of
    /// the smoothed spectrum, when that drop is ≥ 25 dB; null when the spectrum fades out naturally.
    /// </summary>
    internal static double? Cutoff(double[] power, int rate)
    {
        int bins = power.Length;
        double hz = rate / 2.0 / (bins - 1);
        var db = new double[bins];
        for (int k = 0; k < bins; k++) db[k] = 10 * Math.Log10(power[k] + 1e-20);
        int half = Math.Max(1, (int)(100 / hz));
        var sm = new double[bins];
        for (int k = 0; k < bins; k++)
        {
            int a = Math.Max(0, k - half), b = Math.Min(bins - 1, k + half);
            double s = 0;
            for (int j = a; j <= b; j++) s += db[j];
            sm[k] = s / (b - a + 1);
        }
        int step = Math.Max(1, (int)(500 / hz));
        double best = 0;
        int bestK = -1;
        for (int k = Math.Max(step, (int)(4000 / hz)); k + step < bins - (int)(500 / hz); k++)
        {
            double drop = sm[k - step] - sm[k + step];
            if (drop > best) { best = drop; bestK = k; }
        }
        return best >= 25 && bestK > 0 ? bestK * hz : null;
    }

    private static int ReadFully(ISampleProvider p, float[] buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = p.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static long Id3Size(string path)
    {
        using var f = File.OpenRead(path);
        var h = new byte[10];
        if (f.Read(h, 0, 10) < 10 || h[0] != 'I' || h[1] != 'D' || h[2] != '3') return 0;
        return ((h[6] & 0x7f) << 21 | (h[7] & 0x7f) << 14 | (h[8] & 0x7f) << 7 | (h[9] & 0x7f)) + 10;
    }

    /// <summary>In-place radix-2 FFT (length a power of two).</summary>
    internal static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                    double nr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr; cr = nr;
                }
            }
        }
    }
}
