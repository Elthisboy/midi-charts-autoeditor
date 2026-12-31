namespace MidiLyricEditor.Services;

/// <summary>
/// How a replacement audio sits against the one the chart was made with.
/// <paramref name="OffsetMs"/> positive = the new file starts later (it has more silence or a longer
/// intro): cut that much off its front, or move the chart the same amount later.
/// </summary>
public sealed record AudioAlignResult(double OffsetMs, double Confidence, double DriftPercent, double ReferenceMs, double CandidateMs)
{
    /// <summary>The new master runs at a different speed (another transfer, a PAL rip…), enough to be heard by the end.</summary>
    public bool HasDrift => Math.Abs(DriftPercent) > 1e-6;

    /// <summary>What the two recordings are to each other (Unknown for clips under a minute).</summary>
    public RecordingKind Kind { get; init; }

    /// <summary>The stretches that line up, each with its own offset (more than one = something was cut or added).</summary>
    public IReadOnlyList<RecordingSection> Sections { get; init; } = [];

    /// <summary>One offset (and speed) puts the whole song in place, measured window by window.</summary>
    public bool Trusted => Kind == RecordingKind.Same;

    /// <summary>Speed the new audio needs so it matches the old one again.</summary>
    public double SpeedFix => HasDrift ? 1.0 + DriftPercent / 100.0 : 1.0;

    public string ConfidenceLabel => Confidence switch
    {
        >= 0.75 => L.T("muy fiable"),
        >= 0.45 => L.T("fiable"),
        >= 0.2 => L.T("dudoso"),
        _ => L.T("poco fiable"),
    };
}

/// <summary>
/// Lines up two recordings of the same song by their loudness shape. From a minute up the job is
/// <see cref="RecordingMatch"/>'s (window by window: offset, speed, edits, another song); shorter clips
/// correlate the whole envelopes at every shift. The offset is always the one at the very start:
/// candidate time = offset + speed · reference time.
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

        var match = RecordingMatch.Compare(reference, candidate, ct);
        if (match.Kind is RecordingKind.Same or RecordingKind.Edited)
            return new AudioAlignResult(match.OffsetMs, match.Kind == RecordingKind.Same ? match.Share : Math.Min(0.4, match.Share),
                                        (match.Speed - 1) * 100, refMs, candMs) { Kind = match.Kind, Sections = match.Sections };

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

        // nothing lines up: the best guess is still shown, but never as something to trust
        if (match.Kind == RecordingKind.Different)
            return new AudioAlignResult(offsetMs, Math.Min(confidence, 0.1), 0, refMs, candMs) { Kind = match.Kind };
        return new AudioAlignResult(offsetMs, confidence, 0, refMs, candMs);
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
