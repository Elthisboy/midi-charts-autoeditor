using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Controls;

/// <summary>
/// What a note does when it is hit while the song plays: a flash on its button and a ring that opens and
/// fades, a glow with sparks for as long as a long note is held, a strip of light across the road for the
/// kick. Everything is worked out from the song time of the current frame (nothing is started or stopped),
/// so it follows the playback speed and leaves nothing behind when the song is paused or moved.
/// The pictures are drawn here in code; the models come from a fixed pool made once.
/// </summary>
public sealed partial class Highway3DControl
{
    internal const double RingMs = 200, FlashMs = 120, KickMs = 180;
    private const double ButtonMs = 45;             // how long the fret button stays lit after a hit
    private const double JumpMs = 150;              // more than this between two frames: the song was moved
    private const int MaxHits = 32, SparksPerNote = 5;
    internal const int MaxEffects = 96;
    private const double ButtonZ = 0.15;

    private static readonly Color StarColor = Color.FromRgb(120, 230, 255);

    internal enum EffectKind { Hit, Held, Kick }

    /// <summary>A note being hit or held in this frame (<paramref name="Age"/>: ms of song since it was hit).</summary>
    internal readonly record struct Effect(EffectKind Kind, int Road, double X, Color Color, double Age, double Left);

    private readonly Model3DGroup _effects = new();
    private readonly GeometryModel3D[] _effectPool = NewEffectPool();
    private readonly List<Effect> _hits = new(MaxHits);
    private int _effectsUsed;
    private double _lastMs = double.NaN, _playedFrom;
    private object? _lastNotes;

    /// <summary>The effects of the last frame (tests).</summary>
    internal IReadOnlyList<Effect> Effects => _hits;

    /// <summary>Effect models in the scene (tests).</summary>
    internal int EffectModels => _effects.Children.Count;

    private static GeometryModel3D[] NewEffectPool()
    {
        var pool = new GeometryModel3D[MaxEffects];
        for (int i = 0; i < pool.Length; i++) pool[i] = new GeometryModel3D(UnitQuad, null) { Transform = new MatrixTransform3D() };
        return pool;
    }

    private void ResetEffects()
    {
        _hits.Clear();
        _effects.Children.Clear();
        _effectsUsed = 0;
        _lastMs = double.NaN;
    }

    /// <summary>
    /// Only notes reached by playing count as hit. After a pause, a jump, a loop or a change of track or
    /// difficulty it starts again from the current time: the notes skipped over do nothing.
    /// </summary>
    private void BeginEffects(InstrumentTrack track, bool playing, double cur)
    {
        _hits.Clear();
        object notes = track.Notes;
        bool moved = double.IsNaN(_lastMs) || cur < _lastMs - 30 || cur > _lastMs + JumpMs || !ReferenceEquals(notes, _lastNotes);
        if (moved || !playing) _playedFrom = cur;
        _lastMs = cur;
        _lastNotes = notes;
    }

    /// <summary>Song time since a note was hit, or −1 when it is not lighting up now.</summary>
    private double HitAge(double startMs, double cur)
    {
        double age = cur - startMs;
        return age >= 0 && age < RingMs && startMs >= _playedFrom - 0.5 ? age : -1;
    }

    private static bool InStarPower(List<InstrumentPhrase> sp, InstrumentNote n)
    {
        foreach (var p in sp) if (p.Contains(n.StartMs)) return true;
        return false;
    }

    private static Color HitColor(List<InstrumentPhrase> sp, InstrumentNote n, InstrumentType inst) =>
        InStarPower(sp, n) ? StarColor : YargLaneControl.LaneColor(inst, n.Lane);

    private void AddHit(int road, double x, Color c, double age, bool held, double since, double left)
    {
        if (_hits.Count + 2 > MaxHits) return;
        if (road < 0) { if (age is >= 0 and < KickMs) _hits.Add(new Effect(EffectKind.Kick, road, x, c, age, 0)); return; }
        if (age >= 0) _hits.Add(new Effect(EffectKind.Hit, road, x, c, age, 0));
        if (held) _hits.Add(new Effect(EffectKind.Held, road, x, c, since, left));
    }

    // ── drawing ───────────────────────────────────────────────────────
    //
    // Every piece is the same 1 × 1 square with an emissive material, which adds light to what is behind.
    // The flat pieces lie just above the buttons and below the notes' tops, so the notes still to come are
    // drawn clean over them. The scene is drawn in order and each piece hides later ones that are behind
    // it, so the flat ones go first, each a hair higher than the last, and the upright ones after them.

    private void ShowEffects(double half)
    {
        int used = 0;
        foreach (var e in _hits)
        {
            double t = e.Age / (e.Kind == EffectKind.Kick ? KickMs : RingMs);
            switch (e.Kind)
            {
                case EffectKind.Kick:
                    Flat(ref used, Glow.Strip, e.Color, 0.95 * (1 - t), 0, ButtonZ * 0.5, 2 * half, 0.7 + 0.6 * t);
                    break;
                case EffectKind.Hit:
                    double open = 1 - (1 - t) * (1 - t);
                    double d = 2 * (0.40 + 0.34 * open);
                    Flat(ref used, Glow.Ring, e.Color, 1 - t * t, e.X, ButtonZ, d, d);
                    if (e.Age < FlashMs) { double f = 1 - e.Age / FlashMs; Flat(ref used, Glow.Spot, e.Color, 0.9 * f, e.X, ButtonZ, 1.0, 1.0); }
                    break;
                case EffectKind.Held:
                    Flat(ref used, Glow.Spot, e.Color, 0.55 + 0.1 * Math.Sin(e.Age / 70), e.X, ButtonZ, 1.05, 1.05);
                    break;
            }
        }
        int upright = 0;
        foreach (var e in _hits)
        {
            if (e.Kind == EffectKind.Hit && e.Age < FlashMs)
            {
                double f = 1 - e.Age / FlashMs;
                Upright(ref used, ref upright, Pale(e.Color, 0.5), 0.7 * f, e.X, 0.2, 0.5 + 0.25 * (1 - f));
            }
            else if (e.Kind == EffectKind.Held)
            {
                Upright(ref used, ref upright, Pale(e.Color, 0.45), 0.5, e.X, 0.15, 0.42);
                // sparks: each one rises and dies, then starts again somewhere else; the last ones end with the note
                const double life = 300;
                for (int k = 0; k < SparksPerNote; k++)
                {
                    double at = e.Age / life + (double)k / SparksPerNote;
                    double u = at - Math.Floor(at);
                    if (e.Age < u * life || e.Left < 0) continue;       // it would have been born before the note
                    uint h = Scramble((uint)(int)Math.Floor(at) * 31u + (uint)k * 7919u + (uint)e.Road * 101u);
                    double side = (h & 0xFF) / 255.0 * 2 - 1, high = ((h >> 8) & 0xFF) / 255.0;
                    Upright(ref used, ref upright, Pale(e.Color, 0.6), 1 - u * u, e.X + side * (0.12 + 0.28 * u), 0.12 + (0.35 + 0.35 * high) * u * (1.6 - 0.6 * u), 0.16 - 0.06 * u);
                }
            }
        }
        while (_effectsUsed > used) _effects.Children.RemoveAt(--_effectsUsed);
    }

    private static uint Scramble(uint h)
    {
        h ^= h >> 15; h *= 0x2C1B3C6D; h ^= h >> 12; h *= 0x297A2D39; h ^= h >> 15;
        return h;
    }

    private static Color Pale(Color c, double f) =>
        Color.FromRgb((byte)(c.R + (255 - c.R) * f), (byte)(c.G + (255 - c.G) * f), (byte)(c.B + (255 - c.B) * f));

    private void Flat(ref int used, Glow g, Color c, double light, double x, double z, double w, double d) =>
        Place(ref used, g, c, light, new Matrix3D(w, 0, 0, 0, 0, 1, 0, 0, 0, 0, d, 0, x, FretH + 0.003 + used * 0.0003, z, 1));

    /// <summary>A round glow that faces the camera, <paramref name="y"/> above the button.</summary>
    private void Upright(ref int used, ref int n, Color c, double light, double x, double y, double size)
    {
        // the square's own z axis (down in the picture) turned to the camera's down
        const double dy = -0.887, dz = 0.461;
        double z = ButtonZ + 0.1 + n++ * 0.0005;
        Place(ref used, Glow.Spot, c, light, new Matrix3D(size, 0, 0, 0, 0, 0, 1, 0, 0, size * dy, size * dz, 0, x, FretH + y, z, 1));
    }

    private void Place(ref int used, Glow g, Color c, double light, Matrix3D shape)
    {
        int level = (int)Math.Round(Math.Clamp(light, 0, 1) * Levels);
        if (level == 0 || used == MaxEffects) return;
        var m = _effectPool[used];
        var mat = Light(g, c, level);
        if (!ReferenceEquals(m.Material, mat)) { m.Material = mat; m.BackMaterial = mat; }
        ((MatrixTransform3D)m.Transform).Matrix = shape;
        if (used == _effectsUsed) { _effects.Children.Add(m); _effectsUsed++; }
        used++;
    }

    // ── pictures ──────────────────────────────────────────────────────

    private enum Glow { Spot, Ring, Strip }
    private const int Levels = 20;                  // steps of brightness, so that materials are frozen and shared
    private static readonly Dictionary<(Glow, Color, int), Material> _lights = [];
    private static readonly MeshGeometry3D UnitQuad = Quad();
    private static readonly ImageBrush[] GlowBrushes = [Picture(Glow.Spot), Picture(Glow.Ring), Picture(Glow.Strip)];

    private static MeshGeometry3D Quad()
    {
        var m = new MeshGeometry3D
        {
            Positions = [new(-0.5, 0, 0.5), new(0.5, 0, 0.5), new(0.5, 0, -0.5), new(-0.5, 0, -0.5)],
            TextureCoordinates = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)],
            TriangleIndices = [0, 1, 2, 0, 2, 3],
        };
        m.Freeze();
        return m;
    }

    private static Material Light(Glow g, Color c, int level)
    {
        if (_lights.TryGetValue((g, c, level), out var m)) return m;
        m = new EmissiveMaterial(GlowBrushes[(int)g]) { Color = Dark(c, (double)level / Levels) };
        m.Freeze();
        return _lights[(g, c, level)] = m;
    }

    /// <summary>White light on black: a soft spot, a thin ring or a strip that fades along the road and at its ends.</summary>
    private static ImageBrush Picture(Glow g)
    {
        const int n = 128;
        var px = new byte[n * n * 4];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                double dx = (x + 0.5) / n * 2 - 1, dy = (y + 0.5) / n * 2 - 1, r = Math.Sqrt(dx * dx + dy * dy);
                double v = g switch
                {
                    Glow.Spot => Math.Pow(Math.Max(0, 1 - r * r), 2),
                    Glow.Ring => Math.Exp(-Math.Pow((r - 0.86) / 0.06, 2)) * Math.Clamp((1 - r) / 0.04, 0, 1),
                    _ => Math.Pow(Math.Max(0, 1 - dy * dy), 3) * Math.Clamp((1 - Math.Abs(dx)) / 0.12, 0, 1),
                };
                int i = (y * n + x) * 4;
                px[i] = px[i + 1] = px[i + 2] = (byte)Math.Round(255 * v);
                px[i + 3] = 255;
            }
        var bmp = BitmapSource.Create(n, n, 96, 96, PixelFormats.Bgra32, null, px, n * 4);
        bmp.Freeze();
        var brush = new ImageBrush(bmp);
        brush.Freeze();
        return brush;
    }
}
