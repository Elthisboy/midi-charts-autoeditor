using NAudio.Wave;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace MidiLyricEditor.Services;

/// <summary>How the chart follows the audio.</summary>
public enum ResyncMode
{
    /// <summary>The same shift everywhere.</summary>
    Constant,
    /// <summary>A shift that grows steadily: the new recording runs a little faster or slower.</summary>
    Drift,
    /// <summary>The shift measured every few seconds, followed bit by bit.</summary>
    Follow,
}

/// <summary>A measured point: at <see cref="AtMs"/> (chart time now) the chart has to go <see cref="LagMs"/> later.</summary>
public sealed record ResyncPoint(double AtMs, double LagMs, double Score);

/// <summary>What the analysis found.</summary>
public sealed class ResyncAnalysis
{
    public bool FromAudio { get; init; }
    /// <summary>Points kept (in time order).</summary>
    public List<ResyncPoint> Points { get; init; } = [];
    /// <summary>Windows measured but not trusted (silence, no clear peak, far from their neighbours).</summary>
    public List<ResyncPoint> Rejected { get; init; } = [];
    public int Windows { get; init; }

    public double ConstantMs { get; init; }
    /// <summary>Drift model: lag = DriftA + DriftB · ms.</summary>
    public double DriftA { get; init; }
    public double DriftB { get; init; }
    /// <summary>Robust spread (ms) of the points around each model.</summary>
    public double SpreadConstant { get; init; }
    public double SpreadDrift { get; init; }
    public double SpreadFollow { get; init; }
    public ResyncMode Recommended { get; init; }
    /// <summary>Smoothed points used by <see cref="ResyncMode.Follow"/>.</summary>
    public List<ResyncPoint> Curve { get; init; } = [];

    /// <summary>Spread (ms) under which a model counts as a good fit for this kind of measure.</summary>
    public double Flat { get; init; } = 5;

    public bool Usable => Points.Count >= 3;

    /// <summary>
    /// Enough of the song agrees (at least 8 windows and 15 %) and the recommended model fits it:
    /// otherwise the recordings or the chart and the audio are too different to trust the result.
    /// </summary>
    public bool Reliable => Points.Count >= Math.Max(8, Windows * 0.15) && SpreadOf(Recommended) <= Flat * 1.5;

    /// <summary>How much later the chart has to go at chart time <paramref name="ms"/>.</summary>
    public double LagAt(ResyncMode mode, double ms) => mode switch
    {
        ResyncMode.Constant => ConstantMs,
        ResyncMode.Drift => DriftA + DriftB * ms,
        _ => Interpolate(Curve, ms),
    };

    public double SpreadOf(ResyncMode mode) => mode switch
    {
        ResyncMode.Constant => SpreadConstant,
        ResyncMode.Drift => SpreadDrift,
        _ => SpreadFollow,
    };

    private static double Interpolate(List<ResyncPoint> curve, double ms)
    {
        if (curve.Count == 0) return 0;
        if (ms <= curve[0].AtMs) return curve[0].LagMs;
        if (ms >= curve[^1].AtMs) return curve[^1].LagMs;
        int hi = curve.FindIndex(p => p.AtMs >= ms);
        var a = curve[hi - 1];
        var b = curve[hi];
        double f = (ms - a.AtMs) / Math.Max(1e-9, b.AtMs - a.AtMs);
        return a.LagMs + (b.LagMs - a.LagMs) * f;
    }
}

public sealed class ResyncResult
{
    public double LagStartMs { get; set; }
    public double LagEndMs { get; set; }
    public int TempoEvents { get; set; }
    public string Text => Math.Abs(LagEndMs - LagStartMs) < 1
        ? $"chart {LagStartMs:+0;-0;0} ms"
        : $"chart {LagStartMs:+0;-0;0} ms al principio, {LagEndMs:+0;-0;0} ms al final";
}

/// <summary>
/// Puts a chart back in time with its audio after the audio was replaced or cut.
///
/// Measuring: the song is cut into overlapping 12-second windows and each one is lined up on its
/// own, so a new recording that drifts or differs in a few places shows up as a shift that changes
/// along the song. With the old audio at hand (the copy kept when it was replaced) the two
/// recordings are compared, which is as exact as it gets; without it, the onsets of the chart's
/// notes are lined up with the onsets of the audio.
///
/// Applying: only the tempo map changes. Every event keeps its tick — notes stay on the grid,
/// HOPOs, sustains, phrases and sections stay as they were — and the tempo between breakpoints is
/// rescaled so each tick lands where the music now is.
/// </summary>
public static class ChartResync
{
    private const int Step = AudioAlign.StepMs;
    private const double WindowMs = 12_000, HopMs = 3_000, SearchMs = 2_000;

    /// <summary>
    /// How clearly a window has to peak (z-score over the lags it tried) to count. Chart windows only
    /// look ±250 ms around the chosen shift, where a clear peak stands out less than over ±2 s.
    /// </summary>
    internal static double ChartMinScore = 3.0;

    // ── Measuring ─────────────────────────────────────────────────────

    /// <summary>
    /// Compares the audio the chart was made for with the audio it has now.
    /// <paramref name="chartShiftMs"/>: how much later the chart is now than when it matched the old audio.
    /// </summary>
    public static ResyncAnalysis FromAudio(IReadOnlyList<string> oldAudio, IReadOnlyList<string> currentAudio, double chartShiftMs,
                                           CancellationToken ct = default)
    {
        var a = AudioAlign.Envelope(oldAudio);
        ct.ThrowIfCancellationRequested();
        var b = AudioAlign.Envelope(currentAudio);
        return FromEnvelopes(a, b, chartShiftMs, ct);
    }

    public static ResyncAnalysis FromEnvelopes(float[] oldEnv, float[] currentEnv, double chartShiftMs, CancellationToken ct = default)
    {
        double global = AudioAlign.Estimate(oldEnv, currentEnv, 30_000, ct).OffsetMs;
        var raw = LocalLags(oldEnv, currentEnv, global, ct);
        // old time o → chart time now o + shift; the music is at o + lag
        var points = raw.Select(p => p with { AtMs = p.AtMs + chartShiftMs, LagMs = p.LagMs - chartShiftMs }).ToList();
        return Build(points, raw.Count, fromAudio: true, minScore: 5.0, tolerance: 20, flat: 4);
    }

    /// <summary>Lines up the onsets of the chart's notes with the onsets of <paramref name="currentAudio"/>.</summary>
    public static ResyncAnalysis FromChart(MidiFile chart, IReadOnlyList<string> currentAudio, CancellationToken ct = default)
    {
        float[] audio = [];
        foreach (var path in currentAudio)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var o = AttackEnvelope(path);
                if (audio.Length < o.Length) Array.Resize(ref audio, o.Length);
                for (int i = 0; i < o.Length; i++) audio[i] += o[i];
            }
            catch (Exception ex) { AppLog.Write($"resync: {path}: {ex.Message}"); }
        }
        return FromChartOnsets(chart, audio, ct);
    }

    /// <summary>Same, on the audio's attack curve already measured (one value per <see cref="AudioAlign.StepMs"/>).</summary>
    public static ResyncAnalysis FromChartOnsets(MidiFile chart, float[] audio, CancellationToken ct = default)
    {
        var notes = ChartOnsets(chart, audio.Length);
        // A first look over ±8 s at a coarse step. Music repeats every beat, so the notes also fit
        // one or two beats off almost as well as in time, and the whole-song curve cannot tell them
        // apart. Every good peak (and no shift at all) is therefore tried window by window, each
        // window free to move only a fraction of a beat: the right one is the shift most of the song
        // agrees with; between two about as good, the smaller one.
        var coarseA = Shrink(notes, 4);
        var coarseB = Shrink(audio, 4);
        int range = 8000 / (Step * 4);
        var scores = CorrelationCurve(coarseA, coarseB, -range, range);
        double top = scores.Max();
        var candidates = Enumerable.Range(1, scores.Length - 2)
            .Where(k => scores[k] >= scores[k - 1] && scores[k] >= scores[k + 1] && scores[k] >= 0.8 * top)
            .OrderByDescending(k => scores[k]).Take(8)
            .Select(k => (k - range) * Step * 4.0)
            .Append(0.0).Distinct().ToList();

        ResyncAnalysis? best = null;
        double bestGlobal = 0;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var tried = Build(LocalLags(notes, audio, candidate, ct, searchMs: 250), 0, fromAudio: false, minScore: ChartMinScore, tolerance: 25, flat: 8);
            bool better = best is null
                || tried.Points.Count > best.Points.Count * 1.1
                || tried.Points.Count >= best.Points.Count * 0.9 && Math.Abs(candidate) < Math.Abs(bestGlobal) && tried.Points.Count > 0;
            if (better) { best = tried; bestGlobal = candidate; }
        }
        AppLog.Write($"resync: chart candidates {string.Join(" ", candidates.Select(c => $"{c:+0;-0;0}"))} → {bestGlobal:+0;-0;0} ms");
        var raw = LocalLags(notes, audio, bestGlobal, ct, searchMs: 250);
        return Build(raw, raw.Count, fromAudio: false, minScore: ChartMinScore, tolerance: 25, flat: 8);
    }

    /// <summary>
    /// Where the music attacks: the loudness of the signal's changes (a first difference, which
    /// favours drums, picking and consonants over held notes), as a rise per step on a log scale.
    /// Steps are exactly <see cref="AudioAlign.StepMs"/> long.
    /// </summary>
    public static float[] AttackEnvelope(string path)
    {
        using var reader = AudioEdit.OpenReader(path);
        var provider = reader.ToSampleProvider();
        int channels = provider.WaveFormat.Channels;
        double framesPerStep = provider.WaveFormat.SampleRate * Step / 1000.0;
        var buffer = new float[((int)Math.Ceiling(framesPerStep) + 1) * channels];
        var level = new List<float>();
        float last = 0;
        for (long step = 0; ; step++)
        {
            int want = (int)(Math.Round((step + 1) * framesPerStep) - Math.Round(step * framesPerStep)) * channels;
            int read = 0;
            while (read < want)
            {
                int n = provider.Read(buffer, read, want - read);
                if (n <= 0) break;
                read += n;
            }
            if (read <= 0) break;
            double sum = 0;
            int frames = read / channels;
            for (int i = 0; i < frames; i++)
            {
                float m = 0;
                for (int c = 0; c < channels; c++) m += buffer[i * channels + c];
                m /= channels;
                float d = m - last;
                last = m;
                sum += d * d;
            }
            level.Add(frames > 0 ? (float)Math.Sqrt(sum / frames) : 0f);
        }
        var env = level.ToArray();
        if (env.Length == 0) return env;
        var sorted = (float[])env.Clone();
        Array.Sort(sorted);
        float norm = Math.Max(1e-6f, sorted[(int)(sorted.Length * 0.95)]);
        for (int i = 0; i < env.Length; i++) env[i] = Math.Min(1f, env[i] / norm);
        return Onsets(env);
    }

    /// <summary>
    /// How much later <paramref name="current"/> is than <paramref name="before"/>: the shift most notes
    /// agree on (same track, same pitch), so later edits of a few notes do not matter.
    /// </summary>
    public static double ChartShift(MidiFile before, MidiFile current)
    {
        var a = NotesByKey(before);
        var b = NotesByKey(current);
        var votes = new Dictionary<int, int>();
        var diffs = new List<double>();
        foreach (var (key, times) in a)
        {
            if (!b.TryGetValue(key, out var other)) continue;
            foreach (var t in times.Take(400))
                foreach (var u in other.Take(400))
                {
                    double d = u - t;
                    if (Math.Abs(d) > 30_000) continue;
                    int bin = (int)Math.Round(d);
                    votes[bin] = votes.GetValueOrDefault(bin) + 1;
                    diffs.Add(d);
                }
        }
        if (votes.Count == 0) return 0;
        // the most voted shift, smoothed over ±2 ms, then the median of what agrees with it
        int best = votes.Keys.OrderByDescending(k => Enumerable.Range(-2, 5).Sum(o => votes.GetValueOrDefault(k + o))).First();
        var near = diffs.Where(d => Math.Abs(d - best) <= 3).OrderBy(d => d).ToList();
        return near.Count > 0 ? near[near.Count / 2] : best;
    }

    private static Dictionary<(string, int), List<double>> NotesByKey(MidiFile file)
    {
        var map = file.GetTempoMap();
        var result = new Dictionary<(string, int), List<double>>();
        foreach (var track in file.GetTrackChunks())
        {
            var name = track.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text ?? "";
            if (!name.StartsWith("PART", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("HARM", StringComparison.OrdinalIgnoreCase)) continue;
            long abs = 0;
            foreach (var e in track.Events)
            {
                abs += e.DeltaTime;
                if (e is NoteOnEvent on && on.Velocity > 0 && (int)on.NoteNumber is >= 36 and <= 102)
                {
                    var key = (name, (int)on.NoteNumber);
                    if (!result.TryGetValue(key, out var list)) result[key] = list = [];
                    list.Add(MidiTime.TicksToMs(map, abs));
                }
            }
        }
        return result;
    }

    /// <summary>Lag of <paramref name="b"/> against <paramref name="a"/> in every window of <paramref name="a"/> (AtMs = window centre in a).</summary>
    /// <summary>Pearson r of the whole of <paramref name="a"/> against <paramref name="b"/> at every lag (NaN-free: −1 where undefined).</summary>
    private static double[] CorrelationCurve(float[] a, float[] b, int lagFrom, int lagTo)
    {
        var result = new double[lagTo - lagFrom + 1];
        double ma = a.Average(x => (double)x), va = a.Sum(x => (x - ma) * (x - ma));
        for (int k = 0; k < result.Length; k++)
        {
            int lag = lagFrom + k;
            int from = Math.Max(0, -lag), to = Math.Min(a.Length, b.Length - lag);
            if (to - from < 50 || va < 1e-12) { result[k] = -1; continue; }
            double sb = 0, sbb = 0, sab = 0;
            for (int i = from; i < to; i++) { double y = b[i + lag]; sb += y; sbb += y * y; sab += (a[i] - ma) * y; }
            int n = to - from;
            double vb = sbb - sb * sb / n;
            result[k] = vb > 1e-12 ? sab / Math.Sqrt(va * vb) : -1;
        }
        return result;
    }

    private static List<ResyncPoint> LocalLags(float[] a, float[] b, double globalMs, CancellationToken ct, double searchMs = SearchMs)
    {
        int len = (int)(WindowMs / Step), hop = (int)(HopMs / Step), search = (int)(searchMs / Step);
        int g = (int)Math.Round(globalMs / Step);
        var points = new List<ResyncPoint>();
        for (int from = 0; from + len <= a.Length; from += hop)
        {
            ct.ThrowIfCancellationRequested();
            var (lag, z, r) = Correlate(a, from, len, b, g - search, g + search);
            if (double.IsNaN(z)) continue;
            points.Add(new ResyncPoint((from + len / 2.0) * Step, lag * Step, r > 0 ? z : 0));
        }
        return points;
    }

    /// <summary>Keeps the trustworthy points and fits the three models.</summary>
    private static ResyncAnalysis Build(List<ResyncPoint> raw, int windows, bool fromAudio, double minScore, double tolerance, double flat)
    {
        var strong = raw.Where(p => p.Score >= minScore).OrderBy(p => p.AtMs).ToList();
        var rejected = raw.Where(p => p.Score < minScore).ToList();

        if (!fromAudio && strong.Count > 0)
        {
            // notes against audio: a window can lock on the wrong beat, so only the shift most
            // windows agree on (±150 ms) counts; two recordings, instead, may truly differ in places
            var bins = strong.GroupBy(p => (int)Math.Round(p.LagMs / 20)).ToDictionary(g => g.Key, g => g.Count());
            int mode = bins.Keys.OrderByDescending(k => bins.GetValueOrDefault(k - 1) + bins[k] + bins.GetValueOrDefault(k + 1)).First();
            rejected.AddRange(strong.Where(p => Math.Abs(p.LagMs - mode * 20) > 150));
            strong = strong.Where(p => Math.Abs(p.LagMs - mode * 20) <= 150).ToList();
        }

        // far from what its neighbours say: a repeated chorus matched the wrong time, or noise
        var kept = new List<ResyncPoint>();
        for (int i = 0; i < strong.Count; i++)
        {
            var around = strong.Skip(Math.Max(0, i - 2)).Take(5).Select(p => p.LagMs).OrderBy(v => v).ToList();
            double median = around[around.Count / 2];
            if (Math.Abs(strong[i].LagMs - median) <= tolerance) kept.Add(strong[i]);
            else rejected.Add(strong[i]);
        }
        if (kept.Count < 3)
            return new ResyncAnalysis { FromAudio = fromAudio, Points = kept, Rejected = rejected, Windows = windows, Flat = flat };

        var lags = kept.Select(p => p.LagMs).ToList();
        double constant = Median(lags);

        // least squares line, then once more without the points far from it
        var (da, db) = Line(kept);
        var near = kept.Where(p => Math.Abs(p.LagMs - (da + db * p.AtMs)) <= Math.Max(tolerance / 2, 3 * Spread(kept.Select(q => q.LagMs - (da + db * q.AtMs))))).ToList();
        if (near.Count >= 3) (da, db) = Line(near);

        // follow: median of 3, then mean of 3
        var med = new List<ResyncPoint>();
        for (int i = 0; i < kept.Count; i++)
        {
            var w = kept.Skip(Math.Max(0, i - 1)).Take(i == 0 ? 2 : 3).Select(p => p.LagMs).OrderBy(v => v).ToList();
            med.Add(kept[i] with { LagMs = w[w.Count / 2] });
        }
        var curve = new List<ResyncPoint>();
        for (int i = 0; i < med.Count; i++)
        {
            var w = med.Skip(Math.Max(0, i - 1)).Take(i == 0 ? 2 : 3).Select(p => p.LagMs).ToList();
            curve.Add(med[i] with { LagMs = w.Average() });
        }

        double sc = Spread(lags.Select(l => l - constant));
        double sd = Spread(kept.Select(p => p.LagMs - (da + db * p.AtMs)));
        double sf = Spread(kept.Select((p, i) => p.LagMs - curve[i].LagMs));
        // the simplest model that explains the points; following bit by bit only with two recordings
        var recommended = sc <= flat ? ResyncMode.Constant
            : sd <= 0.6 * sc && sd <= 2 * flat ? ResyncMode.Drift
            : fromAudio && kept.Count >= 10 && sf <= 0.5 * Math.Min(sc, sd) ? ResyncMode.Follow
            : sd < sc ? ResyncMode.Drift : ResyncMode.Constant;

        return new ResyncAnalysis
        {
            FromAudio = fromAudio, Points = kept, Rejected = rejected, Windows = windows,
            ConstantMs = constant, DriftA = da, DriftB = db, Curve = curve,
            SpreadConstant = sc, SpreadDrift = sd, SpreadFollow = sf, Recommended = recommended, Flat = flat,
        };
    }

    /// <summary>Theil–Sen line: the median of the slopes between every pair, so a few stray points do not tilt it.</summary>
    private static (double A, double B) Line(List<ResyncPoint> pts)
    {
        var slopes = new List<double>();
        for (int i = 0; i < pts.Count; i++)
            for (int j = i + 1; j < pts.Count; j++)
                if (pts[j].AtMs - pts[i].AtMs > 1000)
                    slopes.Add((pts[j].LagMs - pts[i].LagMs) / (pts[j].AtMs - pts[i].AtMs));
        double b = slopes.Count > 0 ? Median(slopes) : 0;
        double a = Median(pts.Select(p => p.LagMs - b * p.AtMs));
        return (a, b);
    }

    private static double Median(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToList();
        return v.Count == 0 ? 0 : v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    /// <summary>Robust standard deviation (1.4826 · median absolute deviation).</summary>
    private static double Spread(IEnumerable<double> residuals)
    {
        var r = residuals.ToList();
        if (r.Count == 0) return 0;
        double m = Median(r);
        return 1.4826 * Median(r.Select(x => Math.Abs(x - m)));
    }

    /// <summary>
    /// Pearson correlation of a[from..from+len) with b shifted by every lag in [lagFrom, lagTo]: the
    /// best lag (refined between steps), how far it stands out (z-score over all lags) and its r.
    /// </summary>
    private static (double Lag, double Z, double R) Correlate(float[] a, int from, int len, float[] b, int lagFrom, int lagTo)
    {
        double ma = 0;
        for (int i = 0; i < len; i++) ma += a[from + i];
        ma /= len;
        double va = 0;
        for (int i = 0; i < len; i++) va += (a[from + i] - ma) * (a[from + i] - ma);
        if (va < 1e-9) return (0, double.NaN, 0);

        // prefix sums of b for the mean and variance of every shifted window
        var s1 = new double[b.Length + 1];
        var s2 = new double[b.Length + 1];
        for (int i = 0; i < b.Length; i++) { s1[i + 1] = s1[i] + b[i]; s2[i + 1] = s2[i] + b[i] * (double)b[i]; }

        var scores = new double[lagTo - lagFrom + 1];
        int valid = 0;
        double best = double.NegativeInfinity;
        int bestIdx = -1;
        for (int k = 0; k < scores.Length; k++)
        {
            int start = from + lagFrom + k;
            if (start < 0 || start + len > b.Length) { scores[k] = double.NaN; continue; }
            double mb = (s1[start + len] - s1[start]) / len;
            double vb = s2[start + len] - s2[start] - len * mb * mb;
            if (vb < 1e-9) { scores[k] = double.NaN; continue; }
            double acc = 0;
            for (int i = 0; i < len; i++) acc += (a[from + i] - ma) * b[start + i];
            double r = acc / Math.Sqrt(va * vb);
            scores[k] = r;
            valid++;
            if (r > best) { best = r; bestIdx = k; }
        }
        if (valid < 5 || bestIdx < 0) return (0, double.NaN, 0);

        double mean = 0, sq = 0;
        foreach (var s in scores) if (!double.IsNaN(s)) { mean += s; sq += s * s; }
        mean /= valid;
        double sd = Math.Sqrt(Math.Max(1e-12, sq / valid - mean * mean));

        double lag = lagFrom + bestIdx;
        if (bestIdx > 0 && bestIdx < scores.Length - 1 && !double.IsNaN(scores[bestIdx - 1]) && !double.IsNaN(scores[bestIdx + 1]))
        {
            double l = scores[bestIdx - 1], c = scores[bestIdx], r = scores[bestIdx + 1];
            double den = l - 2 * c + r;
            if (Math.Abs(den) > 1e-12) lag += Math.Clamp(0.5 * (l - r) / den, -0.5, 0.5);
        }
        return (lag, (best - mean) / sd, best);
    }

    /// <summary>Where the loudness jumps up: the attacks of the music.</summary>
    private static float[] Onsets(float[] env)
    {
        var on = new float[env.Length];
        for (int i = 2; i < env.Length; i++)
        {
            double d = Math.Log(env[i] + 0.01) - Math.Log(env[i - 2] + 0.01);
            on[i] = d > 0 ? (float)d : 0f;
        }
        return on;
    }

    /// <summary>The attacks the chart plays: drums strongest, then guitars/bass/keys, then the voice.</summary>
    private static float[] ChartOnsets(MidiFile chart, int length)
    {
        var map = chart.GetTempoMap();
        var signal = new float[Math.Max(1, length)];
        foreach (var track in chart.GetTrackChunks())
        {
            var name = track.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text ?? "";
            (int lo, int hi, float w) = name switch
            {
                "PART DRUMS" => (95, 101, 1.0f),
                "PART GUITAR" or "PART BASS" or "PART KEYS" or "PART RHYTHM" => (96, 102, 0.6f),
                "PART VOCALS" => (36, 84, 0.5f),
                _ => (0, -1, 0f),
            };
            if (hi < lo) continue;
            long abs = 0;
            int last = -10;
            foreach (var e in track.Events)
            {
                abs += e.DeltaTime;
                if (e is not NoteOnEvent on || on.Velocity == 0 || (int)on.NoteNumber < lo || (int)on.NoteNumber > hi) continue;
                int i = (int)Math.Round(MidiTime.TicksToMs(map, abs) / Step);
                if (i == last || i < 0 || i >= signal.Length) continue;       // a chord is one attack
                last = i;
                signal[i] += w;
            }
        }
        // ±10 ms of tolerance around each attack
        var spread = new float[signal.Length];
        float[] kernel = [0.25f, 0.5f, 1f, 0.5f, 0.25f];
        for (int i = 0; i < signal.Length; i++)
        {
            if (signal[i] == 0) continue;
            for (int k = -2; k <= 2; k++)
                if (i + k >= 0 && i + k < spread.Length) spread[i + k] += signal[i] * kernel[k + 2];
        }
        return spread;
    }

    private static float[] Shrink(float[] source, int factor)
    {
        var small = new float[source.Length / factor];
        for (int i = 0; i < small.Length; i++)
        {
            float sum = 0;
            for (int k = 0; k < factor; k++) sum += source[i * factor + k];
            small[i] = sum;
        }
        return small;
    }

    // ── Applying ──────────────────────────────────────────────────────

    /// <summary>
    /// Moves every tick of <paramref name="file"/> from <c>t</c> to <c>t + lagAt(t)</c> (ms) by
    /// rewriting the tempo map. <paramref name="breakpointsMs"/> are the chart times where the lag
    /// may bend (the points of a «follow» curve); between them it is taken as linear.
    /// </summary>
    public static ResyncResult Apply(MidiFile file, Func<double, double> lagAt, IEnumerable<double> breakpointsMs)
    {
        var map = file.GetTempoMap();
        int tpb = (file.TimeDivision as TicksPerQuarterNoteTimeDivision)?.TicksPerQuarterNote ?? 480;
        var tracks = file.GetTrackChunks().ToList();
        var tempoTrack = tracks.FirstOrDefault(t => t.Events.Any(e => e is SetTempoEvent)) ?? tracks.First();

        long lastTick = 0, firstNote = long.MaxValue;
        foreach (var t in tracks)
        {
            long abs = 0;
            foreach (var e in t.Events)
            {
                abs += e.DeltaTime;
                if (e is NoteOnEvent on && on.Velocity > 0) firstNote = Math.Min(firstNote, abs);
            }
            lastTick = Math.Max(lastTick, abs);
        }
        if (firstNote == long.MaxValue) throw new InvalidOperationException("El chart no tiene notas.");

        // where the tempo may change: the old tempo changes, the first note, the bends, the end
        var ticks = new SortedSet<long> { firstNote, Math.Max(firstNote, lastTick) };
        foreach (var change in map.GetTempoChanges()) if (change.Time > 0) ticks.Add(change.Time);
        foreach (var ms in breakpointsMs)
        {
            long t = MidiTime.MsToTicks(map, ms);
            if (t > 0 && t < lastTick) ticks.Add(t);
        }
        ticks.Remove(0);

        double Old(long t) => MidiTime.TicksToMs(map, t);
        double New(long t) => Old(t) + lagAt(Old(t));

        double firstAt = New(firstNote);
        if (firstAt < 1)
            throw new InvalidOperationException(
                $"Con este desfase la primera nota quedaría {-firstAt / 1000.0:0.##} s antes de que empiece el audio. " +
                "Usa «Recortar la canción» o «Sustituir el audio» (que añaden silencio al principio) en vez de re-sincronizar.");

        // the new tempo of every span between two breakpoints; before the first note, one span from 0
        var tempos = new List<(long Tick, long Micro)>();
        long prevTick = 0;
        double prevMs = 0;
        foreach (var t in ticks.Where(t => t >= firstNote))
        {
            double ms = New(t);
            // never squash a span between notes below a quarter of its length (the silence before
            // the first note can shrink as much as it needs)
            double minMs = prevTick == 0 ? 1 : prevMs + (Old(t) - Old(prevTick)) * 0.25;
            if (ms < minMs) ms = minMs;
            double quarters = (t - prevTick) / (double)tpb;
            if (quarters <= 0) continue;
            long micro = Math.Clamp((long)Math.Round((ms - prevMs) * 1000.0 / quarters), 1, 0xFFFFFF);
            tempos.Add((prevTick, micro));
            prevMs += micro * quarters / 1000.0;      // what the file will really say, so rounding does not add up
            prevTick = t;
        }
        // after the last breakpoint the music runs as before
        tempos.Add((prevTick, map.GetTempoAtTime((MidiTimeSpan)prevTick).MicrosecondsPerQuarterNote));

        // drop repeats (the same tempo again)
        var merged = new List<(long Tick, long Micro)>();
        foreach (var t in tempos)
            if (merged.Count == 0 || merged[^1].Micro != t.Micro) merged.Add(t);

        var kept = new List<(long Tick, MidiEvent Event, int Prio)>();
        long at = 0;
        foreach (var e in tempoTrack.Events)
        {
            at += e.DeltaTime;
            if (e is SetTempoEvent || e is EndOfTrackEvent) continue;
            kept.Add((at, e, e is SequenceTrackNameEvent ? -2 : 0));
        }
        foreach (var (tick, micro) in merged) kept.Add((tick, new SetTempoEvent(micro), -1));
        tempoTrack.Events.Clear();
        long prev = 0;
        foreach (var (tick, e, _) in kept.Select((k, i) => (k.Tick, k.Event, k.Prio, i)).OrderBy(k => k.Tick).ThenBy(k => k.Prio).ThenBy(k => k.i)
                                         .Select(k => (k.Tick, k.Event, k.Prio)))
        {
            e.DeltaTime = tick - prev;
            prev = tick;
            tempoTrack.Events.Add(e);
        }

        return new ResyncResult
        {
            LagStartMs = lagAt(Old(firstNote)),
            LagEndMs = lagAt(Old(lastTick)),
            TempoEvents = merged.Count,
        };
    }
}
