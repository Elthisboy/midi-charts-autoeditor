using System.IO;
using NAudio.Wave;

namespace MidiLyricEditor.Services;

/// <summary>
/// Downsampled waveform peak data for rendering.
/// Each element is a (min, max) pair normalized to [-1, 1].
/// </summary>
public record WaveformData(float[] Mins, float[] Maxs, TimeSpan Duration);

public static class WaveformService
{
    private const int TargetPeaks = 2000;

    /// <summary>
    /// Reads an audio file and returns downsampled peak data.
    /// Opens its own reader — independent of the playback stream.
    /// </summary>
    public static WaveformData GeneratePeaks(string filePath, int peakCount = TargetPeaks)
    {
        using var reader = CreateReader(filePath);
        var provider = reader.ToSampleProvider();
        var format = provider.WaveFormat;
        int channels = format.Channels;

        // Read all samples into memory (mono-mixed)
        var allSamples = new List<float>();
        var buffer = new float[format.SampleRate * channels]; // 1 second chunks
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < read; i += channels)
            {
                float mixed = 0;
                for (int ch = 0; ch < channels && i + ch < read; ch++)
                    mixed += buffer[i + ch];
                allSamples.Add(mixed / channels);
            }
        }

        int totalSamples = allSamples.Count;
        if (totalSamples == 0)
            return new WaveformData([], [], reader.TotalTime);

        int actualPeaks = Math.Min(peakCount, totalSamples);
        var mins = new float[actualPeaks];
        var maxs = new float[actualPeaks];
        int samplesPerPeak = Math.Max(1, totalSamples / actualPeaks);

        for (int p = 0; p < actualPeaks; p++)
        {
            int start = p * samplesPerPeak;
            int end = Math.Min(start + samplesPerPeak, totalSamples);
            float min = float.MaxValue, max = float.MinValue;

            for (int s = start; s < end; s++)
            {
                float v = allSamples[s];
                if (v < min) min = v;
                if (v > max) max = v;
            }

            mins[p] = min;
            maxs[p] = max;
        }

        return new WaveformData(mins, maxs, reader.TotalTime);
    }

    private static readonly Dictionary<string, WaveformData> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Peaks of a file, decoded once per app run. Calls <paramref name="onLoaded"/> on the
    /// calling thread's dispatcher — immediately when cached, otherwise when the decode finishes.
    /// </summary>
    public static void LoadCached(string path, Action<WaveformData> onLoaded)
    {
        lock (Cache)
            if (Cache.TryGetValue(path, out var hit)) { onLoaded(hit); return; }

        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        Task.Run(() => GeneratePeaks(path)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) { AppLog.Error("waveform " + path, t.Exception!); return; }
            lock (Cache) Cache[path] = t.Result;
            dispatcher.BeginInvoke(() => onLoaded(t.Result));
        });
    }

    /// <summary>
    /// Drops what was decoded for these files (or for everything): the peaks of a file that was
    /// replaced on disk are no longer its peaks.
    /// </summary>
    public static void Forget(IEnumerable<string>? paths = null)
    {
        lock (Cache)
        {
            if (paths is null) { Cache.Clear(); return; }
            foreach (var path in paths) Cache.Remove(path);
        }
    }

    /// <summary>Opens a decoder for an audio file (ogg / mp3 / wav). Caller disposes.</summary>
    public static WaveStream OpenReader(string filePath) => CreateReader(filePath);

    private static WaveStream CreateReader(string filePath) => AudioEdit.OpenReader(filePath);
}
