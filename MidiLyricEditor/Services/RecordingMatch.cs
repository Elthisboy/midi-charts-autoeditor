using System.Numerics;

namespace MidiLyricEditor.Services;

/// <summary>What two recordings are to each other.</summary>
public enum RecordingKind
{
    /// <summary>Not measured well enough to say (a short clip, silence).</summary>
    Unknown,
    /// <summary>The same recording: one offset and one speed explain it from beginning to end.</summary>
    Same,
    /// <summary>The same recording with something cut out or added in the middle.</summary>
    Edited,
    /// <summary>Another song, a live take, a cover…: no offset lines them up.</summary>
    Different,
}

/// <summary>A stretch of the reference (<see cref="FromMs"/> … <see cref="ToMs"/>) found in the candidate <see cref="LagMs"/> later.</summary>
public sealed record RecordingSection(double FromMs, double ToMs, double LagMs);

/// <summary>
/// The full comparison of two recordings: candidate time = <see cref="OffsetMs"/> + <see cref="Speed"/> · reference time.
/// </summary>
public sealed record RecordingMatch(RecordingKind Kind, double OffsetMs, double Speed, double Share, IReadOnlyList<RecordingSection> Sections)
{
    public double At(double referenceMs) => OffsetMs + Speed * referenceMs;

    private const int Step = AudioAlign.StepMs, Factor = 4, Coarse = Step * Factor;
    private const double WindowMs = 15_000, HopMs = 7_500;
    /// <summary>How far a window may sit from the line and still agree with it.</summary>
    private const double InlierMs = 60;
    /// <summary>Under this correlation a window says nothing.</summary>
    private const double MinR = 0.55;
    /// <summary>Shortest pair of recordings the windows can judge.</summary>
    public const double MinLengthMs = 60_000;

    private readonly record struct Hit(int Window, double RefMs, double CandMs, double R);

    /// <summary>
    /// Every 15-second window of the reference is looked for in the whole candidate; the line (offset
    /// and speed) most windows agree on wins. When the recordings do not run at the same speed the
    /// search is repeated from −8 % to +8 %. Windows that agree on another line of the same speed are
    /// what an edit in the middle looks like. The winner is then refined at 5 ms.
    /// </summary>
    public static RecordingMatch Compare(float[] reference, float[] candidate, CancellationToken ct = default)
    {
        var none = new RecordingMatch(RecordingKind.Unknown, 0, 1, 0, []);
        if (Math.Min(reference.Length, candidate.Length) * (double)Step < MinLengthMs) return none;
        var a = Shrink(reference);
        var b = Shrink(candidate);
        int len = (int)(WindowMs / Coarse), hop = (int)(HopMs / Coarse);
        double floor = a.Max() * 0.02;
        var starts = Enumerable.Range(0, (a.Length - len) / hop + 1).Select(i => i * hop)
            .Where(s => Deviation(a, s, len) > floor).ToList();
        if (starts.Count < 4) return none;

        var best = Fit(Search(a, b, starts, len, 1.0, ct), 1.0);
        if (Valid(best, starts, b.Length) < 0.45)
        {
            // a third of the windows is enough to find the speed
            var few = starts.Where((_, i) => i % 3 == 0).ToList();
            double speed = 1, top = 0;
            foreach (var s in Enumerable.Range(-20, 41).Select(k => 1 + k * 0.004).Where(s => s != 1.0))
            {
                ct.ThrowIfCancellationRequested();
                double score = Valid(Fit(Search(a, b, few, len, s, ct), s), few, b.Length);
                if (score > top) (top, speed) = (score, s);
            }
            if (top > Valid(best, starts, b.Length))
            {
                var other = Fit(Search(a, b, starts, len, speed, ct), speed);
                if (Valid(other, starts, b.Length) > Valid(best, starts, b.Length)) best = other;
            }
        }
        if (best.Line is not { } line || best.Inliers.Count < 4) return none with { Kind = RecordingKind.Different };

        double share = Valid(best, starts, b.Length);
        var groups = new List<List<Hit>> { best.Inliers };
        // the windows left over: do they agree on another place, at the same speed?
        var used = best.Inliers.Select(h => h.Window).ToHashSet();
        var rest = best.All.Where(h => !used.Contains(h.Window)).ToList();
        while (rest.Count > 0)
        {
            var g = rest.Select(h => rest.Where(o => Math.Abs(o.CandMs - h.CandMs - line.Speed * (o.RefMs - h.RefMs)) <= InlierMs)
                                         .GroupBy(o => o.Window).Select(w => w.MaxBy(o => o.R)).ToList())
                        .MaxBy(x => Longest(x.Select(h => h.Window)))!;
            // neighbours only: a chorus that also fits elsewhere is scattered over the song
            if (Longest(g.Select(h => h.Window)) < 3 || g.Average(h => h.R) < 0.8) break;
            groups.Add(g);
            var taken = g.Select(h => h.Window).ToHashSet();
            rest.RemoveAll(h => taken.Contains(h.Window));
        }

        var main = Refine(reference, candidate, groups[0], line.Speed, ct);
        double songMs = reference.Length * (double)Step;
        double offset, rate;
        if (main.Count >= 4)
        {
            (offset, rate) = TheilSen(main);
            // a drift that never adds up to anything is measuring noise
            if (Math.Abs(rate - 1) * songMs < 10) (rate, offset) = (1, Median(main.Select(p => p.Y - p.X)));
        }
        else (offset, rate) = (line.Offset, line.Speed);

        var sections = groups.Select(g => new RecordingSection(
                g.Min(h => h.RefMs) - WindowMs / 2, g.Max(h => h.RefMs) + WindowMs / 2,
                Median(g.Select(h => h.CandMs - rate * h.RefMs))))
            .OrderBy(s => s.FromMs).ToList();
        double covered = share + groups.Skip(1).Sum(g => g.Count) / (double)starts.Count;
        var kind = groups.Count > 1 && covered >= 0.5 ? RecordingKind.Edited
                 : share >= 0.5 ? RecordingKind.Same
                 : RecordingKind.Different;
        return new RecordingMatch(kind, offset, rate, share, sections);
    }

    private readonly record struct Model(double Offset, double Speed);
    private sealed record Fitted(Model? Line, List<Hit> Inliers, List<Hit> All);

    /// <summary>The share of windows on the line, out of those the candidate is long enough to have.</summary>
    private static double Valid(Fitted f, List<int> starts, int length)
    {
        if (f.Line is not { } l) return 0;
        double end = length * (double)Coarse;
        int inside = starts.Count(s =>
        {
            double from = l.Offset + l.Speed * s * Coarse;
            return from >= -500 && from + WindowMs * l.Speed <= end + 500;
        });
        // a line that leaves most of the song outside explains nothing
        return inside < starts.Count * 0.4 ? 0 : f.Inliers.Count / (double)Math.Max(1, inside);
    }

    /// <summary>The best three places of every window in the whole candidate, at one speed.</summary>
    private static List<Hit> Search(float[] a, float[] b, List<int> starts, int len, double speed, CancellationToken ct)
    {
        int n = Math.Max(8, (int)Math.Round(len * speed));
        if (b.Length <= n + 2) return [];
        var s1 = new double[b.Length + 1];
        var s2 = new double[b.Length + 1];
        for (int i = 0; i < b.Length; i++) { s1[i + 1] = s1[i] + b[i]; s2[i + 1] = s2[i] + b[i] * (double)b[i]; }
        var found = new Hit[starts.Count][];
        Parallel.For(0, starts.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, w =>
        {
            var t = Template(a, starts[w], n, speed);
            var r = new float[b.Length - n + 1];
            for (int at = 0; at < r.Length; at++)
            {
                double sum = s1[at + n] - s1[at], v = s2[at + n] - s2[at] - sum * sum / n;
                r[at] = v > 1e-6 ? (float)(Dot(t, b, at) / Math.Sqrt(v)) : 0f;
            }
            var hits = new List<Hit>();
            for (int k = 0; k < 3; k++)
            {
                int i = Array.IndexOf(r, r.Max());
                if (r[i] < MinR) break;
                hits.Add(new Hit(w, (starts[w] + len / 2.0) * Coarse, (i + n / 2.0) * Coarse, r[i]));
                for (int j = Math.Max(0, i - 25); j < Math.Min(r.Length, i + 26); j++) r[j] = 0;
            }
            found[w] = [.. hits];
        });
        return found.SelectMany(h => h).ToList();
    }

    /// <summary>The line through two windows that most of the others agree with (speed within ±0.25 % of the one searched).</summary>
    private static Fitted Fit(List<Hit> hits, double speed)
    {
        Model? best = null;
        double top = 0;
        foreach (var p in hits)
            foreach (var q in hits)
            {
                if (q.RefMs - p.RefMs < 30_000) continue;
                double s = (q.CandMs - p.CandMs) / (q.RefMs - p.RefMs);
                if (Math.Abs(s - speed) > 0.0025) continue;
                double o = p.CandMs - s * p.RefMs;
                double score = 0;
                int last = -1;
                foreach (var h in hits)           // in window order; one vote per window
                    if (h.Window != last && Math.Abs(h.CandMs - (o + s * h.RefMs)) <= InlierMs) { score += h.R; last = h.Window; }
                if (score > top) { top = score; best = new Model(o, s); }
            }
        if (best is not { } l) return new Fitted(null, [], hits);
        var inliers = hits.Where(h => Math.Abs(h.CandMs - (l.Offset + l.Speed * h.RefMs)) <= InlierMs)
                          .GroupBy(h => h.Window).Select(g => g.MaxBy(h => h.R)).ToList();
        return new Fitted(best, inliers, hits);
    }

    /// <summary>The same windows at 5 ms, ±150 ms around where the coarse pass found them, read between steps.</summary>
    private static List<(double X, double Y)> Refine(float[] a, float[] b, List<Hit> hits, double speed, CancellationToken ct)
    {
        int n = (int)Math.Round(WindowMs / Step * speed), span = 150 / Step;
        var points = new List<(double, double)>();
        foreach (var h in hits)
        {
            ct.ThrowIfCancellationRequested();
            var t = Template(a, (int)((h.RefMs - WindowMs / 2) / Step), n, speed);
            int centre = (int)Math.Round(h.CandMs / Step - n / 2.0);
            var r = new double[2 * span + 1];
            for (int k = 0; k < r.Length; k++)
            {
                int at = centre - span + k;
                if (at < 0 || at + n > b.Length) { r[k] = -1; continue; }
                double sum = 0, sq = 0;
                for (int i = 0; i < n; i++) { sum += b[at + i]; sq += b[at + i] * (double)b[at + i]; }
                double v = sq - sum * sum / n;
                r[k] = v > 1e-6 ? Dot(t, b, at) / Math.Sqrt(v) : -1;
            }
            int top = Array.IndexOf(r, r.Max());
            if (top == 0 || top == r.Length - 1 || r[top] < MinR) continue;
            double den = r[top - 1] - 2 * r[top] + r[top + 1];
            double part = r[top - 1] > -1 && r[top + 1] > -1 && Math.Abs(den) > 1e-12 ? Math.Clamp(0.5 * (r[top - 1] - r[top + 1]) / den, -0.5, 0.5) : 0;
            points.Add((h.RefMs, (centre - span + top + part + n / 2.0) * Step));
        }
        return points;
    }

    /// <summary>A window of the reference played at another speed: mean 0, length 1 (what a Pearson correlation needs).</summary>
    private static float[] Template(float[] a, int start, int n, double speed)
    {
        var t = new float[n];
        double mean = 0;
        for (int i = 0; i < n; i++)
        {
            double at = start + i / speed;
            int k = Math.Clamp((int)at, 0, a.Length - 1);
            float f = (float)(at - k);
            t[i] = a[k] * (1 - f) + a[Math.Min(a.Length - 1, k + 1)] * f;
            mean += t[i];
        }
        mean /= n;
        double norm = 0;
        for (int i = 0; i < n; i++) { t[i] -= (float)mean; norm += t[i] * (double)t[i]; }
        float g = norm > 1e-12 ? (float)(1 / Math.Sqrt(norm)) : 0f;
        for (int i = 0; i < n; i++) t[i] *= g;
        return t;
    }

    private static double Dot(float[] t, float[] b, int at)
    {
        var acc = Vector<float>.Zero;
        int i = 0;
        for (; i <= t.Length - Vector<float>.Count; i += Vector<float>.Count) acc += new Vector<float>(t, i) * new Vector<float>(b, at + i);
        double sum = Vector.Sum(acc);
        for (; i < t.Length; i++) sum += t[i] * b[at + i];
        return sum;
    }

    private static int Longest(IEnumerable<int> windows)
    {
        int best = 0, run = 0, last = int.MinValue / 2;
        foreach (var w in windows.OrderBy(x => x)) { run = w == last + 1 ? run + 1 : 1; last = w; best = Math.Max(best, run); }
        return best;
    }

    /// <summary>Median of the slopes between every pair of points far enough apart, then the median offset.</summary>
    private static (double Offset, double Rate) TheilSen(List<(double X, double Y)> p)
    {
        var slopes = new List<double>();
        for (int i = 0; i < p.Count; i++)
            for (int j = i + 1; j < p.Count; j++)
                if (p[j].X - p[i].X >= 20_000) slopes.Add((p[j].Y - p[i].Y) / (p[j].X - p[i].X));
        double rate = slopes.Count > 0 ? Median(slopes) : 1;
        return (Median(p.Select(q => q.Y - rate * q.X)), rate);
    }

    private static double Median(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToList();
        return v.Count == 0 ? 0 : v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    private static double Deviation(float[] a, int from, int len)
    {
        double sum = 0, sq = 0;
        for (int i = from; i < from + len; i++) { sum += a[i]; sq += a[i] * (double)a[i]; }
        return Math.Sqrt(Math.Max(0, sq / len - sum / len * (sum / len)));
    }

    private static float[] Shrink(float[] source)
    {
        var small = new float[source.Length / Factor];
        for (int i = 0; i < small.Length; i++)
            for (int k = 0; k < Factor; k++) small[i] += source[i * Factor + k] / Factor;
        return small;
    }
}
