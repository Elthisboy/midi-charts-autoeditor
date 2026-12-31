namespace MidiLyricEditor.Services.VocalAi;

/// <summary>What came of naming the lines from the user's samples.</summary>
public enum SamplesOutcome { Applied, NeedMore, NoPrints, AlreadyRight, TooAlike, SamplesDisagree, FewChanges, Unsure, TooMany }

public sealed record SamplesResult(SamplesOutcome Outcome, IReadOnlyDictionary<int, int> Lines, int Changed);

/// <summary>
/// The user says who sings a few lines of a duet and the rest is named by how alike the voices are. The detector's
/// split is the starting point and stays unless the voices clearly contradict it (docs/PLAN-duetos-fuentes.md, with
/// the measures the limits come from).
/// </summary>
public static class SingerSamples
{
    /// <summary>Lines of each singer that are needed: with two, one odd line spoils the result.</summary>
    public const int Needed = 3;
    /// <summary>Shorter lines (s) do not hold enough voice to be a sample.</summary>
    public const double MinSeconds = 1.0;
    private const double Clear = 0.1, Least = 0.05, SamplesAgree = 0.8;
    /// <summary>The samples must stand this far from the other voice (median), and fewer of the other lines than this may lean to neither.</summary>
    private const double SamplesApart = 0.25, MostUnsure = 0.2;
    /// <summary>Odd lines as samples can turn the whole song over: no more of it than this may change, nor one singer be left with less than this.</summary>
    private const double MostChanged = 0.42, LeastOfOne = 0.1;

    /// <param name="detected">Line → 1, 2 or 3 (both), as the detector left it.</param>
    /// <param name="fixedLines">What the user says: never changed.</param>
    /// <param name="samples">The lines of <paramref name="fixedLines"/> that serve as samples of a voice.</param>
    /// <param name="prints">Line → voice-print.</param>
    /// <param name="ownStems">A man and a woman were heard, each on their own stem: that split is better, so it takes more to change it.</param>
    public static SamplesResult Name(IReadOnlyDictionary<int, int> detected, IReadOnlyDictionary<int, int> fixedLines,
                                     IReadOnlyCollection<int> samples, IReadOnlyDictionary<int, float[]> prints, bool ownStems)
    {
        var lines = new Dictionary<int, int>(detected);
        foreach (var (l, s) in fixedLines) lines[l] = s;
        SamplesResult Keep(SamplesOutcome why) => new(why, lines, 0);

        if (prints.Count == 0) return Keep(SamplesOutcome.NoPrints);
        var unit = prints.ToDictionary(p => p.Key, p => Unit(p.Value));
        var a = samples.Where(l => fixedLines.GetValueOrDefault(l) == 1 && unit.ContainsKey(l)).ToList();
        var b = samples.Where(l => fixedLines.GetValueOrDefault(l) == 2 && unit.ContainsKey(l)).ToList();
        if (a.Count < Needed || b.Count < Needed) return Keep(SamplesOutcome.NeedMore);
        if (a.All(l => detected.GetValueOrDefault(l, 1) == 1) && b.All(l => detected.GetValueOrDefault(l, 1) == 2)) return Keep(SamplesOutcome.AlreadyRight);

        double[] ca = Centre(a, unit), cb = Centre(b, unit);
        if (Dot(ca, cb) >= (ownStems ? 0.45 : 0.6)) return Keep(SamplesOutcome.TooAlike);

        // each sample against the others: a wrong one, or voices that cannot be told apart, show here
        var apart = a.Select(l => Dot(unit[l], Centre(a.Where(x => x != l), unit)) - Dot(unit[l], cb))
            .Concat(b.Select(l => Dot(unit[l], Centre(b.Where(x => x != l), unit)) - Dot(unit[l], ca))).Order().ToList();
        if (apart.Count(x => x >= 0) < SamplesAgree * apart.Count) return Keep(SamplesOutcome.SamplesDisagree);

        var open = unit.Keys.Where(l => !fixedLines.ContainsKey(l) && detected.GetValueOrDefault(l, 1) != 3).ToList();
        var leans = open.Select(l => (Line: l, Lean: Dot(unit[l], ca) - Dot(unit[l], cb))).ToList();
        var other = leans.Where(x => (x.Lean > 0 ? 1 : 2) != detected.GetValueOrDefault(x.Line, 1)).ToList();
        if (other.Count(x => Math.Abs(x.Lean) >= Clear) < (ownStems ? 0.2 : 0.15) * Math.Max(1, open.Count)) return Keep(SamplesOutcome.FewChanges);
        // where many lines sound like neither, naming them made some songs worse: better nothing
        double median = (apart[(apart.Count - 1) / 2] + apart[apart.Count / 2]) / 2;
        if (median < SamplesApart || leans.Count(x => Math.Abs(x.Lean) < Clear) >= MostUnsure * leans.Count) return Keep(SamplesOutcome.Unsure);
        int first = leans.Count(x => x.Lean > 0);
        if (other.Count >= MostChanged * leans.Count || Math.Min(first, leans.Count - first) < LeastOfOne * leans.Count) return Keep(SamplesOutcome.TooMany);

        int changed = 0;
        foreach (var (line, lean) in other)
            if (Math.Abs(lean) >= Least) { lines[line] = lean > 0 ? 1 : 2; changed++; }
        return new(SamplesOutcome.Applied, lines, changed);
    }

    internal static double[] Unit(IReadOnlyList<float> v)
    {
        double n = Math.Sqrt(v.Sum(x => (double)x * x)) + 1e-9;
        return v.Select(x => x / n).ToArray();
    }

    private static double[] Centre(IEnumerable<int> lines, Dictionary<int, double[]> unit)
    {
        var sum = Sum(lines, unit);
        double n = Math.Sqrt(sum.Sum(x => x * x)) + 1e-9;
        return sum.Select(x => x / n).ToArray();
    }

    internal static double[] Sum(IEnumerable<int> lines, Dictionary<int, double[]> unit)
    {
        double[]? sum = null;
        foreach (var l in lines)
        {
            sum ??= new double[unit[l].Length];
            for (int i = 0; i < sum.Length; i++) sum[i] += unit[l][i];
        }
        return sum!;
    }

    internal static double Dot(double[] x, double[] y)
    {
        double s = 0;
        for (int i = 0; i < x.Length; i++) s += x[i] * y[i];
        return s;
    }
}
