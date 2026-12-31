using System.IO;
using System.Text.Json;
using MidiLyricEditor.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MidiLyricEditor.Services;

/// <summary>
/// Hard / Medium / Easy learned from the official charts of the library (tools/train/reducer.py): a
/// small transformer reads the Expert chart onset by onset and says, for every lower difficulty, which
/// onsets stay and which chord each one becomes. On the songs it never saw it beats the hand-written
/// rules on every part (exact notes, drums Easy 0.30 → 0.63, bass Easy 0.46 → 0.56, guitar Medium
/// 0.43 → 0.47). Only those two decisions come from it: tails, HOPOs and the shapes each difficulty
/// allows stay with <see cref="DifficultyReducer"/>. The model lives in tools\vocalai\models
/// (reducer.onnx + reducer.json); without it, or on any error, the rules do the job.
/// The features must match reducer.py <c>features()</c> exactly.
/// </summary>
public static class LearnedReducer
{
    private const int NL = 6, NShape = 1 << NL, NF = NL + 3 + 13 + 16;
    private static readonly double[] Periods = [0.5, 1, 2, 4, 8, 16, 32, 64];
    private static readonly Difficulty[] Lower = [Difficulty.Hard, Difficulty.Medium, Difficulty.Easy];

    /// <summary>Fewer Expert onsets than this: the rules (the model learned from whole songs).</summary>
    public const int MinOnsets = 16;

    public static string ModelDir => Path.Combine(AppContext.BaseDirectory, "tools", "vocalai", "models");

    private sealed record Meta(int Version, int Window, int Context, Dictionary<string, double> Thresholds);

    private sealed class Engine(InferenceSession session, Meta meta)
    {
        public InferenceSession Session { get; } = session;
        public Meta Meta { get; } = meta;
    }

    private static readonly Lazy<Engine?> _engine = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly object _runLock = new();

    /// <summary>Why the model is not in use (null when it is).</summary>
    public static string? LoadError { get; private set; }

    public static bool Available => _engine.Value is not null;

    private static Engine? Load()
    {
        try
        {
            string onnx = Path.Combine(ModelDir, "reducer.onnx"), json = Path.Combine(ModelDir, "reducer.json");
            if (!File.Exists(onnx) || !File.Exists(json)) { LoadError = L.T("no está el modelo"); return null; }
            using var doc = JsonDocument.Parse(File.ReadAllText(json));
            var r = doc.RootElement;
            var thr = new Dictionary<string, double>();
            foreach (var p in r.GetProperty("thresholds").EnumerateObject()) thr[p.Name] = p.Value.GetDouble();
            var meta = new Meta(r.GetProperty("version").GetInt32(), r.GetProperty("window").GetInt32(),
                                r.GetProperty("context").GetInt32(), thr);
            if (r.GetProperty("features").GetInt32() != NF) { LoadError = L.T("versión de modelo distinta"); return null; }
            using var opts = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) };
            return new Engine(new InferenceSession(onnx, opts), meta);
        }
        catch (Exception e)
        {
            LoadError = e.Message;
            AppLog.Write("LearnedReducer: no se pudo cargar el modelo: " + e.Message);
            return null;
        }
    }

    internal static string PartName(InstrumentType inst) => inst switch
    {
        InstrumentType.Guitar => "guitar", InstrumentType.Bass => "bass", InstrumentType.Drums => "drums", _ => "keys",
    };

    private static int PartIndex(InstrumentType inst) => inst switch
    {
        InstrumentType.Guitar => 0, InstrumentType.Bass => 1, InstrumentType.Drums => 2, _ => 3,
    };

    private static string DiffName(Difficulty d) => d switch
    {
        Difficulty.Hard => "hard", Difficulty.Medium => "medium", _ => "easy",
    };

    /// <summary>One Expert onset as the model reads it.</summary>
    internal readonly record struct OnsetIn(double StartMs, double EndMs, int[] Lanes, bool Hopo, int[] TomLanes);

    /// <summary>
    /// For each requested lower difficulty: the chord every Expert onset becomes (null = dropped).
    /// Null when the model is missing, the part has lanes it never saw or anything goes wrong.
    /// </summary>
    internal static Dictionary<Difficulty, int[]?[]>? Decide(InstrumentType inst, IReadOnlyList<OnsetIn> onsets,
                                                             TempoGrid grid, IEnumerable<Difficulty> targets)
    {
        if (onsets.Count < MinOnsets || onsets.Any(o => o.Lanes.Any(l => l < 0 || l > 4))) return null;
        var engine = _engine.Value;
        if (engine is null) return null;
        try
        {
            var (x, frac, bib) = Features(onsets, grid);
            var (keep, shape) = Predict(engine, x, frac, bib, PartIndex(inst), onsets.Count);
            var result = new Dictionary<Difficulty, int[]?[]>();
            foreach (var d in targets.Distinct())
            {
                int k = Array.IndexOf(Lower, d);
                if (k < 0) continue;
                double thr = engine.Meta.Thresholds.TryGetValue($"{PartName(inst)}/{DiffName(d)}", out var t) ? t : 0.5;
                var legal = LegalShapes(inst, d);
                var chords = new int[]?[onsets.Count];
                for (int i = 0; i < onsets.Count; i++)
                {
                    if (keep[i, k] < thr) continue;
                    int best = -1; float bestV = float.NegativeInfinity;
                    for (int m = 1; m < NShape; m++)
                        if (legal[m] && shape[i, k, m] > bestV) { bestV = shape[i, k, m]; best = m; }
                    if (best < 0) continue;
                    chords[i] = Enumerable.Range(0, NL).Where(l => (best >> l & 1) != 0).ToArray();
                }
                result[d] = chords;
            }
            return result;
        }
        catch (Exception e)
        {
            AppLog.Write("LearnedReducer: " + e.Message);
            return null;
        }
    }

    // ── features (reducer.py features()) ─────────────────────────────────

    /// <summary>A quarter position read back from ms, put on the tick it came from (1/960 of a beat).</summary>
    private static double Q(TempoGrid grid, double ms)
    {
        double q = grid.MsToQuarters(ms);
        double r = Math.Round(q * 960) / 960;
        return Math.Abs(q - r) < 1e-4 ? r : q;
    }

    internal static (float[] X, long[] Frac, long[] Bib) Features(IReadOnlyList<OnsetIn> ons, TempoGrid grid)
    {
        int n = ons.Count;
        var beats = new double[n];
        for (int i = 0; i < n; i++) beats[i] = Q(grid, ons[i].StartMs);
        var x = new float[n * NF];
        var frac = new long[n];
        var bib = new long[n];
        const double hopoGap = 170.0 / 480.0;
        for (int i = 0; i < n; i++)
        {
            var o = ons[i];
            double b = beats[i];
            int off = i * NF;
            foreach (var l in o.Lanes) x[off + l] = 1;
            foreach (var l in o.TomLanes) if (l is >= 2 and <= 4) x[off + NL + l - 2] = 1;

            double gapPrev = i > 0 ? b - beats[i - 1] : 8;
            double gapNext = i + 1 < n ? beats[i + 1] - b : 8;
            double sus = Q(grid, o.EndMs) - b;
            bool single = o.Lanes.Length == 1;
            bool auto = single && i > 0 && b - beats[i - 1] <= hopoGap + 1e-6 && !ons[i - 1].Lanes.Contains(o.Lanes[0]);
            int dens = 0;
            for (int j = i; j >= 0 && beats[j] >= b - 2 - 1e-6; j--) dens++;
            for (int j = i + 1; j < n && beats[j] < b + 2 - 1e-6; j++) dens++;

            int f = off + NL + 3;
            x[f + 0] = (float)(o.Lanes.Length / 3.0);
            x[f + 1] = (float)(Math.Log2(Math.Max(gapPrev, 1 / 64.0)) / 4);
            x[f + 2] = (float)(Math.Log2(Math.Max(gapNext, 1 / 64.0)) / 4);
            x[f + 3] = (float)(sus > 1 / 3.0 ? Math.Log2(sus) / 3 : -1.5);
            x[f + 4] = o.Hopo ? 1 : 0;
            // f+5 forced strum, f+6 tap, f+8 2× kick, f+9 star power, f+10 solo: not used (the editor has none of them)
            x[f + 7] = auto ? 1 : 0;
            x[f + 11] = (float)(grid.MsPerQuarterAt(o.StartMs) / 1000.0);
            x[f + 12] = (float)(dens / 16.0);

            int p = off + NL + 3 + 13;
            for (int k = 0; k < Periods.Length; k++)
            {
                x[p + 2 * k] = (float)Math.Sin(2 * Math.PI * b / Periods[k]);
                x[p + 2 * k + 1] = (float)Math.Cos(2 * Math.PI * b / Periods[k]);
            }
            double fr = b - Math.Floor(b);
            frac[i] = ((long)Math.Round(fr * 48, MidpointRounding.ToEven)) % 48;
            bib[i] = (long)Math.Clamp(Math.Floor(b - grid.BarStartQuarters(b) + 1e-6), 0, 7);
        }
        return (x, frac, bib);
    }

    // ── the network ───────────────────────────────────────────────────────

    private static (float[,] Keep, float[,,] Shape) Predict(Engine engine, float[] x, long[] frac, long[] bib, int part, int n)
    {
        int win = engine.Meta.Window, ctx = engine.Meta.Context, step = win - 2 * ctx;
        var keep = new float[n, 3];
        var shape = new float[n, 3, NShape];
        for (int s = 0; s < n; s += step)
        {
            int a = Math.Max(0, s - ctx), b = Math.Min(n, a + win), len = b - a;
            var xt = new DenseTensor<float>(new[] { 1, len, NF });
            x.AsSpan(a * NF, len * NF).CopyTo(xt.Buffer.Span);
            var ft = new DenseTensor<long>(frac.AsMemory(a, len), new[] { 1, len });
            var bt = new DenseTensor<long>(bib.AsMemory(a, len), new[] { 1, len });
            var pt = new DenseTensor<long>(new long[] { part }, new[] { 1 });
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("x", xt), NamedOnnxValue.CreateFromTensor("frac", ft),
                NamedOnnxValue.CreateFromTensor("bib", bt), NamedOnnxValue.CreateFromTensor("part", pt),
            };
            float[] kOut, sOut;
            lock (_runLock)
            {
                using var res = engine.Session.Run(inputs);
                kOut = res.First(r => r.Name == "keep").AsTensor<float>().ToArray();
                sOut = res.First(r => r.Name == "shape").AsTensor<float>().ToArray();
            }
            int lo = s - a, hi = Math.Min(s + step, n) - a;
            for (int i = lo; i < hi; i++)
                for (int k = 0; k < 3; k++)
                {
                    keep[a + i, k] = 1f / (1f + MathF.Exp(-kOut[i * 3 + k]));
                    for (int m = 0; m < NShape; m++) shape[a + i, k, m] = sOut[(i * 3 + k) * NShape + m];
                }
        }
        return (keep, shape);
    }

    // ── what each difficulty allows (reducer.py legal_shapes) ────────────

    private static readonly Dictionary<(InstrumentType, Difficulty), bool[]> _legal = [];

    private static bool[] LegalShapes(InstrumentType inst, Difficulty d)
    {
        lock (_legal)
        {
            if (_legal.TryGetValue((inst, d), out var ok)) return ok;
            ok = new bool[NShape];
            for (int m = 1; m < NShape; m++)
            {
                var lanes = Enumerable.Range(0, NL).Where(l => (m >> l & 1) != 0).ToArray();
                if (lanes.Contains(5)) continue;                        // open notes: the editor has none
                ok[m] = inst == InstrumentType.Drums
                    ? lanes.Count(l => l != 0) <= DifficultyReducer.DrumPadsMax
                    : DifficultyReducer.Squeeze(inst, lanes, d).SequenceEqual(lanes);
            }
            _legal[(inst, d)] = ok;
            return ok;
        }
    }
}
