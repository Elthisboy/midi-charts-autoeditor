using System.IO;
using System.Text.Json;

namespace MidiLyricEditor.Services;

/// <summary>
/// The pitch the singer actually sings, as the AI engine hears it (torchcrepe): one reading every
/// 10 ms with a confidence and a level, cached by the engine as <c>f0_*.json</c> in the song's work
/// folder. The piano roll draws it behind the notes so the melody can be seen, not only heard.
/// </summary>
public sealed class PitchTrack
{
    /// <summary>Milliseconds between readings (10 ms in every cache the engine writes).</summary>
    public double HopMs { get; private init; } = 10;

    /// <summary>MIDI pitch of each reading; NaN where nobody is singing.</summary>
    public float[] Midi { get; private init; } = [];

    /// <summary>What this curve is: «Voz principal», «Coros»…</summary>
    public string Label { get; private init; } = "";

    public bool IsEmpty => Midi.Length == 0;
    public double DurationMs => Midi.Length * HopMs;

    /// <summary>
    /// Reads one of the engine's f0 caches. A reading counts as singing when the detector is sure
    /// enough (conf) and there is actually sound (dB over the file's own peak), the same rule the
    /// harmony builder uses.
    /// </summary>
    public static PitchTrack? Load(string jsonPath, string label, double minConf = 0.45, double dbBelowPeak = 34)
    {
        try
        {
            if (!File.Exists(jsonPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            var root = doc.RootElement;
            double hop = root.TryGetProperty("hop_ms", out var h) ? h.GetDouble() : 10;
            double peak = root.TryGetProperty("peak_db", out var p) ? p.GetDouble() : 0;
            if (!root.TryGetProperty("hz", out var hz) || hz.ValueKind != JsonValueKind.Array) return null;
            root.TryGetProperty("conf", out var conf);
            root.TryGetProperty("db", out var db);

            int n = hz.GetArrayLength();
            var midi = new float[n];
            double floorDb = peak - dbBelowPeak;
            for (int i = 0; i < n; i++)
            {
                double f = hz[i].GetDouble();
                double c = conf.ValueKind == JsonValueKind.Array ? conf[i].GetDouble() : 1;
                double lvl = db.ValueKind == JsonValueKind.Array ? db[i].GetDouble() : 0;
                midi[i] = f > 20 && c >= minConf && lvl >= floorDb
                    ? (float)(69.0 + 12.0 * Math.Log2(f / 440.0))
                    : float.NaN;
            }
            return new PitchTrack { HopMs = hop, Midi = midi, Label = label };
        }
        catch (Exception ex)
        {
            AppLog.Write($"pitch track ({jsonPath}): {ex.Message}");
            return null;
        }
    }

    private int Index(double ms) => (int)Math.Round(ms / HopMs);

    /// <summary>Pitch at that moment, NaN when nobody sings.</summary>
    public float At(double ms)
    {
        int i = Index(ms);
        return i >= 0 && i < Midi.Length ? Midi[i] : float.NaN;
    }

    /// <summary>Average of the readings inside a pixel column (for drawing); NaN when there are none.</summary>
    public float Average(double fromMs, double toMs)
    {
        int a = Math.Max(0, Index(fromMs)), b = Math.Min(Midi.Length - 1, Index(toMs));
        double sum = 0; int count = 0;
        for (int i = a; i <= b; i++)
            if (!float.IsNaN(Midi[i])) { sum += Midi[i]; count++; }
        return count > 0 ? (float)(sum / count) : float.NaN;
    }

    /// <summary>
    /// The pitch of a note: the median of what is sung inside it, ignoring the attack (the first
    /// 15 %, where the voice slides in). NaN when the singer is not there.
    /// </summary>
    public double MedianOf(double startMs, double endMs)
    {
        double skip = Math.Min(60, (endMs - startMs) * 0.15);
        int a = Math.Max(0, Index(startMs + skip)), b = Math.Min(Midi.Length - 1, Index(endMs));
        if (b < a) return double.NaN;
        var vals = new List<float>(b - a + 1);
        for (int i = a; i <= b; i++)
            if (!float.IsNaN(Midi[i])) vals.Add(Midi[i]);
        if (vals.Count < 3) return double.NaN;
        vals.Sort();
        return vals[vals.Count / 2];
    }

    /// <summary>How much of a span is actually sung (0–1): tells a real note from a gap.</summary>
    public double VoicedShare(double startMs, double endMs)
    {
        int a = Math.Max(0, Index(startMs)), b = Math.Min(Midi.Length - 1, Index(endMs));
        if (b <= a) return 0;
        int voiced = 0;
        for (int i = a; i <= b; i++) if (!float.IsNaN(Midi[i])) voiced++;
        return (double)voiced / (b - a + 1);
    }

    /// <summary>
    /// Start and end of the sung run around <paramref name="ms"/>, within <paramref name="searchMs"/>.
    /// Used to snap a note onto what is really sung. Null when there is no voice nearby.
    /// </summary>
    public (double StartMs, double EndMs)? RunAround(double ms, double searchMs = 400)
    {
        int i = Index(ms), lo = Math.Max(0, Index(ms - searchMs)), hi = Math.Min(Midi.Length - 1, Index(ms + searchMs));
        if (i < 0 || i >= Midi.Length) return null;
        if (float.IsNaN(Midi[i]))
        {
            // look for the closest voiced frame inside the search window
            int best = -1;
            for (int d = 1; d <= hi - lo; d++)
            {
                if (i - d >= lo && !float.IsNaN(Midi[i - d])) { best = i - d; break; }
                if (i + d <= hi && !float.IsNaN(Midi[i + d])) { best = i + d; break; }
            }
            if (best < 0) return null;
            i = best;
        }
        int s = i, e = i;
        const int gap = 5;                                   // 50 ms of silence still counts as the same run
        while (s > 0 && (!float.IsNaN(Midi[s - 1]) || AnyVoiced(s - gap, s - 1))) s--;
        while (e < Midi.Length - 1 && (!float.IsNaN(Midi[e + 1]) || AnyVoiced(e + 1, e + gap))) e++;
        return (s * HopMs, (e + 1) * HopMs);
    }

    private bool AnyVoiced(int a, int b)
    {
        a = Math.Max(0, a); b = Math.Min(Midi.Length - 1, b);
        for (int i = a; i <= b; i++) if (!float.IsNaN(Midi[i])) return true;
        return false;
    }
}
