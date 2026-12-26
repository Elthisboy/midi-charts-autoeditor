namespace MidiLyricEditor.Services;

/// <summary>
/// How a replacement audio sits against the one the chart was made with.
/// <paramref name="OffsetMs"/> positive = the new file starts later (it has more silence or a longer
/// intro): cut that much off its front, or move the chart the same amount later.
/// </summary>
public sealed record AudioAlignResult(double OffsetMs, double Confidence, double DriftPercent, double ReferenceMs, double CandidateMs)
{
    /// <summary>The new master runs at a different speed (a different edit, a PAL rip…).</summary>
    public bool HasDrift => Math.Abs(DriftPercent) >= 0.05;

    /// <summary>Speed the new audio needs so it matches the old one again.</summary>
    public double SpeedFix => HasDrift ? 1.0 + DriftPercent / 100.0 : 1.0;

    public string ConfidenceLabel => Confidence switch
    {
        >= 0.75 => "muy fiable",
        >= 0.45 => "fiable",
        >= 0.2 => "dudoso",
        _ => "poco fiable",
    };
}

/// <summary>
/// Lines up two recordings of the same song by their loudness shape: the envelopes are correlated
/// at every possible shift and the best one wins. Correlating two windows — one near the start and
/// one near the end — also shows whether the new file runs at a different speed.
/// </summary>
public static class AudioAlign
{
    /// <summary>Resolution of the envelopes (ms per step).</summary>
    public const int StepMs = 5;

    /// <summary>The coarse pass works on this many ms per step, then the peak is refined.</summary>
    private const int CoarseStepMs = 20;

    /// <summary>Loudness envelope of one file, or of several stems summed into one (the song's mix).</summary>
    public static float[] Envelope(IReadOnlyList<string> paths)
    {
        var parts = new List<float[]>();
        foreach (var path in paths)
        {
            try { parts.Add(VocalSync.Envelope(path)); }
            catch (Exception ex) { AppLog.Write($"align: {path}: {ex.Message}"); }
        }
        if (parts.Count == 0) return [];
        if (parts.Count == 1) return parts[0];

        int length = parts.Max(p => p.Length);
        var sum = new float[length];
        foreach (var part in parts)
            for (int i = 0; i < part.Length; i++) sum[i] += part[i];
        float top = sum.Length > 0 ? sum.Max() : 0f;
        if (top > 1e-6f)
            for (int i = 0; i < sum.Length; i++) sum[i] /= top;
        return sum;
    }

    /// <summary>
    /// Offset of <paramref name="candidate"/> against the song's current audio.
    /// <paramref name="searchMs"/> caps how far apart they are allowed to be.
    /// </summary>
    public static AudioAlignResult Estimate(IReadOnlyList<string> reference, string candidate, double searchMs = 30_000, CancellationToken ct = default)
    {
        var a = Envelope(reference);
        ct.ThrowIfCancellationRequested();
        var b = Envelope([candidate]);
        return Estimate(a, b, searchMs, ct);
    }

    /// <summary>Same, on envelopes already measured (what the tests and the batch use).</summary>
    public static AudioAlignResult Estimate(float[] reference, float[] candidate, double searchMs = 30_000, CancellationToken ct = default)
    {
        double refMs = reference.Length * (double)StepMs, candMs = candidate.Length * (double)StepMs;
        if (reference.Length < 50 || candidate.Length < 50) return new AudioAlignResult(0, 0, 0, refMs, candMs);

        int factor = CoarseStepMs / StepMs;
        var ca = Shrink(reference, factor);
        var cb = Shrink(candidate, factor);
        int maxLag = (int)Math.Min(Math.Max(1, searchMs / CoarseStepMs), Math.Max(ca.Length, cb.Length));

        var (coarseLag, confidence) = Best(ca, cb, -maxLag, maxLag, 1, ct);
        double coarseMs = coarseLag * (double)CoarseStepMs;

        // refine at full resolution around the peak
        int centre = (int)Math.Round(coarseMs / StepMs);
        int span = CoarseStepMs / StepMs * 2;
        var (fineLag, _) = Best(reference, candidate, centre - span, centre + span, 1, ct);
        double offsetMs = fineLag * (double)StepMs;

        double drift = Drift(reference, candidate, offsetMs, ct);
        return new AudioAlignResult(offsetMs, confidence, drift, refMs, candMs);
    }

    /// <summary>
    /// Speed difference in percent: the offset measured one quarter into the song against the one
    /// measured three quarters in. Positive = the new file runs slower (it drags behind).
    /// </summary>
    private static double Drift(float[] reference, float[] candidate, double offsetMs, CancellationToken ct)
    {
        int lag0 = (int)Math.Round(offsetMs / StepMs);
        int window = 60_000 / StepMs;                       // a minute of music per probe
        int usable = Math.Min(reference.Length, candidate.Length - lag0);
        if (usable < window * 2) return 0;

        int firstAt = Math.Max(0, usable / 4 - window / 2);
        int lastAt = Math.Min(usable - window, usable * 3 / 4 - window / 2);
        if (lastAt - firstAt < window) return 0;

        int slack = 2000 / StepMs;
        var (early, ec) = Best(Slice(reference, firstAt, window), candidate, lag0 + firstAt - slack, lag0 + firstAt + slack, 1, ct);
        var (late, lc) = Best(Slice(reference, lastAt, window), candidate, lag0 + lastAt - slack, lag0 + lastAt + slack, 1, ct);
        if (ec < 0.15 || lc < 0.15) return 0;

        double spanMs = (lastAt - firstAt) * (double)StepMs;
        double deltaMs = (late - lastAt - (early - firstAt)) * (double)StepMs;
        double drift = deltaMs / spanMs * 100.0;
        return Math.Abs(drift) < 0.02 ? 0 : Math.Clamp(drift, -10, 10);
    }

    private static float[] Slice(float[] source, int from, int count)
    {
        var slice = new float[Math.Min(count, Math.Max(0, source.Length - from))];
        Array.Copy(source, from, slice, 0, slice.Length);
        return slice;
    }

    private static float[] Shrink(float[] source, int factor)
    {
        if (factor <= 1) return source;
        var small = new float[source.Length / factor];
        for (int i = 0; i < small.Length; i++)
        {
            float sum = 0;
            for (int k = 0; k < factor; k++) sum += source[i * factor + k];
            small[i] = sum / factor;
        }
        return small;
    }

    /// <summary>
    /// The lag (in steps) where <paramref name="b"/> best matches <paramref name="a"/>, plus how far
    /// the winner stands out from the rest (0–1). Correlation is mean-removed, so a loud master does
    /// not beat a quiet one.
    /// </summary>
    private static (int Lag, double Confidence) Best(float[] a, float[] b, int fromLag, int toLag, int step, CancellationToken ct)
    {
        if (a.Length == 0 || b.Length == 0) return (0, 0);
        double ma = Mean(a), mb = Mean(b);
        double sa = Deviation(a, ma), sb = Deviation(b, mb);
        if (sa < 1e-6 || sb < 1e-6) return (0, 0);

        double best = double.NegativeInfinity, sum = 0, sumSq = 0;
        int bestLag = 0, count = 0;
        for (int lag = fromLag; lag <= toLag; lag += Math.Max(1, step))
        {
            ct.ThrowIfCancellationRequested();
            int from = Math.Max(0, -lag);
            int to = Math.Min(a.Length, b.Length - lag);
            int n = to - from;
            if (n < 20) continue;
            double acc = 0;
            for (int i = from; i < to; i++) acc += (a[i] - ma) * (b[i + lag] - mb);
            double score = acc / (n * sa * sb) * (n / (double)Math.Min(a.Length, b.Length));
            sum += score; sumSq += score * score; count++;
            if (score > best) { best = score; bestLag = lag; }
        }
        if (count == 0) return (0, 0);
        double mean = sum / count;
        double sd = count > 1 ? Math.Sqrt(Math.Max(0, sumSq / count - mean * mean)) : 0;
        double confidence = sd > 1e-9 ? Math.Clamp((best - mean) / (sd * 5.0), 0, 1) : (best > 0.5 ? 1 : 0);
        return (bestLag, confidence);
    }

    private static double Mean(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x;
        return v.Length > 0 ? sum / v.Length : 0;
    }

    private static double Deviation(float[] v, double mean)
    {
        double sum = 0;
        foreach (var x in v) sum += (x - mean) * (x - mean);
        return v.Length > 0 ? Math.Sqrt(sum / v.Length) : 0;
    }
}
