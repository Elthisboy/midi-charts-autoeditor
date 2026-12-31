using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor.Controls;

/// <summary>
/// Game-style highway view of the Instrument Editor, drawn like YARG / Clone Hero (palette after
/// Autochart's): a navy road under a camera that looks down it, the far end fading into the haze; gems
/// with a coloured ring, dark well and white cap (HOPOs without the cap); star power notes in cyan;
/// pro-drums pads as rounded pads, cymbals as silver discs and the kick as a bar across the road;
/// sustains as glowing ribbons that wave while held; fret buttons as rounded keys that light up and
/// throw sparks when a note is hit; solo, star power and drum-fill phrases and the song's sections
/// marked on the road. While the song plays, notes already hit disappear and held sustains burn down
/// at the strikeline; when paused, past notes stay visible (dimmed, below the strikeline) for editing.
///
/// Input:
///   Left-click empty space   → add note at that time / lane (drag up = sustain); drums: Shift+click = kick
///   Left-click note head     → select / move (H-drag = lane, V-drag = time); Ctrl+click toggles
///   Left-click tail top      → resize sustain end time
///   Right-click note         → delete
///   Wheel / Ctrl+Wheel       → scroll time / zoom (anchored to cursor)
///   Keyboard shortcuts live in the window (Delete, H, G, Ctrl+Z…).
/// </summary>
public sealed class YargLaneControl : FrameworkElement
{
    // ── Layout constants ─────────────────────────────────────────────
    private const double HitLineRatio  = 0.82;   // strikeline Y = h × ratio
    private const double HorizonRatio  = -0.55;  // vanishing point above the top edge: the road ends in haze, not a point
    private const double RoadWidthFrac = 0.80;   // road width at the strikeline / control width
    private const double MaxRoadPx     = 760;    // …but never wider than this (wide windows)
    private const double DepthFrac     = 0.85;   // K = (hitY − horizonY) × DepthFrac (flat px at which things are half size)
    private const double NoteBaseR    = 21.0;   // gem radius at the strikeline (scaled with the lane width)
    private const double GemFlatten    = 0.58;   // gem vertical radius / horizontal radius
    private const double TailWFrac     = 0.30;   // sustain half-width = gem radius × TailWFrac
    private const double EdgeHitZone   = 7.0;    // tolerance for tail-top resize hit
    private const double MinNoteMs     = 20.0;

    // ── Palette (Autochart-like: neutral background like the other screens, navy road, saturated lane colours) ──
    private static readonly Color SpColor   = Color.FromRgb(120, 230, 255);   // star power notes / rails
    private static readonly Color SoloColor = Color.FromRgb(110, 150, 255);
    private static readonly Color FillColor = Color.FromRgb(200, 140, 255);

    private static readonly Brush BgBrush         = BuildBackground();
    private static readonly Brush BgGlowA         = BuildGlow(Color.FromArgb(26, 200, 196, 186), 0.25, 0.15);
    private static readonly Brush BgGlowB         = BuildGlow(Color.FromArgb(18, 200, 196, 186), 0.85, 0.30);
    private static readonly LinearGradientBrush RoadGradient = BuildRoadGradient();
    private static readonly Brush RoadSheen       = BuildRoadSheen();
    private static readonly Brush HazeBrush       = BuildHaze();
    private static readonly Brush StrikeBandBrush = FB(Color.FromArgb(150, 10, 14, 30));
    private static readonly Brush PastDimBrush    = FB(Color.FromArgb(110, 8, 10, 22));
    private static readonly Brush ShadowBrush     = FB(Color.FromArgb(120, 0, 0, 10));
    private static readonly Brush WellBrush       = BuildWell();
    private static readonly Brush CapBrush        = BuildCap();
    private static readonly Brush CymbalBrush     = BuildCymbal();
    private static readonly Brush MetalBrush      = BuildMetal();
    private static readonly Brush SpecularBrush   = BuildSpecular();
    private static readonly Brush LabelBrush      = FB(Color.FromRgb(185, 195, 225));
    private static readonly Brush TimeLabelBrush  = FB(Color.FromRgb(150, 165, 205));
    private static readonly Brush BarNumberBrush  = FB(Color.FromArgb(170, 175, 190, 235));
    private static readonly Brush SectionBrush    = FB(Color.FromRgb(235, 238, 255));
    private static readonly Brush SectionChip     = FB(Color.FromArgb(200, 40, 48, 86));
    private static readonly Brush LoopBrush       = FB(Color.FromArgb(34, 100, 200, 255));
    private static readonly Brush HitFlashBrush   = FB(Color.FromArgb(235, 255, 255, 240));
    private static readonly Brush EmptyStateBrush = FB(Color.FromArgb(170, 160, 175, 220));
    private static readonly Brush SoloTint        = FB(Color.FromArgb(34, SoloColor.R, SoloColor.G, SoloColor.B));
    private static readonly Brush FillTint        = FB(Color.FromArgb(26, FillColor.R, FillColor.G, FillColor.B));
    private static readonly Brush PhraseLabelBg   = FB(Color.FromArgb(190, 26, 32, 64));

    private static readonly Pen RoadEdgePen    = FP(new Pen(new LinearGradientBrush(Color.FromRgb(120, 130, 150), Color.FromRgb(225, 230, 240), 0), 6));
    private static readonly Pen RoadEdgeGlowPen = FP(new Pen(new SolidColorBrush(Color.FromArgb(160, 40, 46, 64)), 12));
    private static readonly Pen LaneSepPen     = FP(new Pen(new SolidColorBrush(Color.FromArgb(46, 170, 185, 230)), 1));
    private static readonly Pen MeasureLinePen = FP(new Pen(new SolidColorBrush(Color.FromArgb(150, 215, 225, 255)), 2));
    private static readonly Pen BeatLinePen    = FP(new Pen(new SolidColorBrush(Color.FromArgb(70, 190, 200, 240)), 1.2));
    private static readonly Pen GridLinePen    = FP(new Pen(new SolidColorBrush(Color.FromArgb(26, 150, 165, 215)), 1));
    private static readonly Pen SectionLinePen = FP(new Pen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), 2) { DashStyle = new DashStyle([4, 3], 0) });
    private static readonly Pen HitLinePen     = FP(new Pen(new SolidColorBrush(Color.FromArgb(200, 235, 240, 255)), 2));
    private static readonly Pen GemRimPen      = FP(new Pen(new SolidColorBrush(Color.FromArgb(170, 8, 10, 22)), 1.4));
    private static readonly Pen NoteSelPen     = FP(new Pen(Brushes.White, 2.4));
    private static readonly Pen HopoPen        = FP(new Pen(new SolidColorBrush(Color.FromArgb(240, 255, 255, 255)), 1.8));
    private static readonly Pen CymbalRimPen   = FP(new Pen(new SolidColorBrush(Color.FromArgb(230, 235, 240, 250)), 1.6));
    private static readonly Pen AccentPen      = FP(new Pen(new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)), 1.6));
    private static readonly Pen KeyRimPen      = FP(new Pen(new SolidColorBrush(Color.FromArgb(235, 240, 244, 255)), 2));
    private static readonly Typeface LabelTypeface = new("Bahnschrift, Segoe UI");
    private static readonly Typeface BoldTypeface  = new(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    // ── Per-lane brush cache ──────────────────────────────────────────
    private record LaneBrushSet(Color Base, Brush LaneBg, Brush Ring, Brush RingSel, Brush Side, Brush TailBody, Brush TailCore,
                                Brush TailGlow, Brush KeyFill, Brush KeyLit, Brush Glow, Pen RimLight);

    private static readonly Dictionary<Color, LaneBrushSet> _laneCache = [];

    private static Color Mix(Color x, int add) => Color.FromRgb((byte)Math.Clamp(x.R + add, 0, 255), (byte)Math.Clamp(x.G + add, 0, 255), (byte)Math.Clamp(x.B + add, 0, 255));
    private static Color Dark(Color x, int pct) => Color.FromRgb((byte)(x.R * pct / 100), (byte)(x.G * pct / 100), (byte)(x.B * pct / 100));
    private static Color A(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static LaneBrushSet LaneSet(Color c)
    {
        if (_laneCache.TryGetValue(c, out var b)) return b;
        Brush Rad(params (Color c, double at)[] stops)
        {
            var g = new RadialGradientBrush { GradientOrigin = new Point(0.45, 0.3), Center = new Point(0.5, 0.5), RadiusX = 0.55, RadiusY = 0.55 };
            foreach (var (sc, at) in stops) g.GradientStops.Add(new GradientStop(sc, at));
            g.Freeze();
            return g;
        }
        Brush Lin(Point s, Point e, params (Color c, double at)[] stops)
        {
            var g = new LinearGradientBrush { StartPoint = s, EndPoint = e };
            foreach (var (sc, at) in stops) g.GradientStops.Add(new GradientStop(sc, at));
            g.Freeze();
            return g;
        }
        b = new LaneBrushSet(
            c,
            FB(A(c, 9)),
            Rad((Mix(c, 80), 0), (c, 0.55), (Dark(c, 60), 1)),
            Rad((Mix(c, 150), 0), (Mix(c, 60), 0.5), (c, 1)),
            Lin(new Point(0, 0), new Point(0, 1), (Dark(c, 55), 0), (Dark(c, 22), 1)),
            Lin(new Point(0, 1), new Point(0, 0), (A(c, 200), 0), (A(c, 90), 0.7), (A(c, 30), 1)),
            Lin(new Point(0, 1), new Point(0, 0), (A(Mix(c, 140), 245), 0), (A(Mix(c, 110), 140), 1)),
            Rad((A(c, 120), 0), (A(c, 0), 1)),
            Lin(new Point(0, 0), new Point(0, 1), (Dark(c, 75), 0), (Dark(c, 38), 1)),
            Lin(new Point(0, 0), new Point(0, 1), (Mix(c, 150), 0), (Mix(c, 40), 1)),
            Rad((A(Mix(c, 80), 190), 0), (A(c, 70), 0.5), (A(c, 0), 1)),
            FP(new Pen(new SolidColorBrush(A(Mix(c, 120), 210)), 1.4)));
        _laneCache[c] = b;
        return b;
    }

    private static Brush BuildBackground()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        b.GradientStops.Add(new GradientStop(Color.FromRgb(30, 30, 28), 0.0));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(24, 24, 23), 0.55));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(19, 19, 18), 1.0));
        b.Freeze();
        return b;
    }

    private static Brush BuildGlow(Color c, double x, double y)
    {
        var b = new RadialGradientBrush { Center = new Point(x, y), GradientOrigin = new Point(x, y), RadiusX = 0.55, RadiusY = 0.45 };
        b.GradientStops.Add(new GradientStop(c, 0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1));
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush BuildRoadGradient()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        b.GradientStops.Add(new GradientStop(Color.FromRgb(10, 13, 26), 0.0));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(16, 20, 38), 0.7));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(13, 16, 31), 1.0));
        b.Freeze();
        return b;
    }

    /// <summary>A soft light down the middle of the road (the stage lights on the highway).</summary>
    private static Brush BuildRoadSheen()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0, 140, 160, 255), 0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(28, 150, 170, 255), 0.5));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0, 140, 160, 255), 1));
        b.Freeze();
        return b;
    }

    /// <summary>Haze at the far end of the road, so it fades into the background instead of ending.</summary>
    private static Brush BuildHaze()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(255, 28, 28, 26), 0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(150, 28, 28, 26), 0.45));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0, 28, 28, 26), 1));
        b.Freeze();
        return b;
    }

    private static Brush BuildWell()
    {
        var b = new RadialGradientBrush { GradientOrigin = new Point(0.5, 0.65), Center = new Point(0.5, 0.5), RadiusX = 0.5, RadiusY = 0.5 };
        b.GradientStops.Add(new GradientStop(Color.FromRgb(46, 50, 70), 0));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(14, 16, 26), 1));
        b.Freeze();
        return b;
    }

    private static Brush BuildCap()
    {
        var b = new RadialGradientBrush { GradientOrigin = new Point(0.4, 0.3), Center = new Point(0.5, 0.5), RadiusX = 0.55, RadiusY = 0.55 };
        b.GradientStops.Add(new GradientStop(Color.FromRgb(255, 255, 255), 0));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(205, 212, 230), 0.7));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(140, 148, 170), 1));
        b.Freeze();
        return b;
    }

    private static Brush BuildCymbal()
    {
        var b = new RadialGradientBrush { GradientOrigin = new Point(0.4, 0.35), Center = new Point(0.5, 0.5), RadiusX = 0.55, RadiusY = 0.55 };
        b.GradientStops.Add(new GradientStop(Color.FromRgb(250, 252, 255), 0));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(196, 204, 222), 0.45));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(120, 128, 150), 1));
        b.Freeze();
        return b;
    }

    private static Brush BuildMetal()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        b.GradientStops.Add(new GradientStop(Color.FromRgb(225, 230, 240), 0));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(130, 138, 158), 0.5));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(70, 76, 96), 1));
        b.Freeze();
        return b;
    }

    private static Brush BuildSpecular()
    {
        var b = new RadialGradientBrush { GradientOrigin = new Point(0.35, 0.3), Center = new Point(0.5, 0.5), RadiusX = 0.5, RadiusY = 0.5 };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(190, 255, 255, 255), 0.0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.7));
        b.Freeze();
        return b;
    }

    // ── Sprites (Assets/Highway, tools/assets/make_highway_assets.py) ─────
    //
    // Gems, pads, cymbals: 384×288 with the top face centred at (192, 120), half-width 170.
    // Fret keys: 384×288 centred at (192, 144), half-width 172. Kick: 768×96, bar centred at y 40,
    // half-height 24, 8 px margin each side. Missing sprites → the vector drawing below.

    private static readonly Dictionary<string, BitmapSource?> _sprites = [];

    internal static BitmapSource? Sprite(string name)
    {
        if (_sprites.TryGetValue(name, out var s)) return s;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            // a texture of the same name in «texturas», next to the program, takes the place of the built-in one
            var own = System.IO.Path.Combine(AppContext.BaseDirectory, "texturas", name + ".png");
            img.UriSource = System.IO.File.Exists(own) ? new Uri(own)
                : new Uri($"pack://application:,,,/MidiLyricEditor;component/Assets/Highway/{name}.png");
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.EndInit();
            img.Freeze();
            s = img;
        }
        catch { s = null; }
        _sprites[name] = s;
        return s;
    }

    /// <summary>Sprite colour name of a note lane (star power: «sp»).</summary>
    internal static string SpriteColor(InstrumentType inst, int lane, bool sp)
    {
        if (sp) return "sp";
        if (inst == InstrumentType.Drums)
            return lane switch { 0 => "orange", 1 => "red", 2 => "yellow", 3 => "blue", 4 => "green", _ => "purple" };
        return lane switch { 0 => "green", 1 => "red", 2 => "yellow", 3 => "blue", _ => "orange" };
    }

    private static bool DrawGemSprite(DrawingContext dc, string name, double cx, double y, double rx)
    {
        var img = Sprite(name);
        if (img is null) return false;
        double sc = rx / 170.0;
        dc.DrawImage(img, new Rect(cx - 192 * sc, y - 120 * sc, 384 * sc, 288 * sc));
        return true;
    }

    private static Brush FB(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Pen   FP(Pen p)   { p.Freeze(); return p; }

    // ── Lanes ─────────────────────────────────────────────────────────
    //
    // Guitar / bass / keys: one road lane per note lane. Drums: the road holds the pads only (red,
    // yellow, blue, green, and a 5th for five-lane charts); the kick (lane 0) is a bar across the road.

    /// <summary>Road lanes of a track (drums: its pads).</summary>
    internal static int RoadLanes(InstrumentTrack track)
    {
        if (track.Instrument != InstrumentType.Drums) return track.LaneCount;
        bool five = track.NotesByDifficulty.Values.Any(c => c.Any(n => n.Lane >= 5));
        return five ? 5 : 4;
    }

    /// <summary>Road lane of a note lane (−1 = the kick bar).</summary>
    internal static int RoadIndex(InstrumentType inst, int lane, int roadLanes) =>
        inst == InstrumentType.Drums ? (lane <= 0 ? -1 : Math.Min(lane - 1, roadLanes - 1)) : Math.Clamp(lane, 0, roadLanes - 1);

    private static int NoteLane(InstrumentType inst, int roadIndex) => inst == InstrumentType.Drums ? roadIndex + 1 : roadIndex;

    /// <summary>Colour of a note lane (drums: kick orange, then red / yellow / blue / green, purple for a 5th pad).</summary>
    internal static Color LaneColor(InstrumentType inst, int lane)
    {
        var colors = InstrumentMeta.YargLaneColors(inst);
        return colors[Math.Clamp(lane, 0, colors.Length - 1)];
    }

    // ── Projection ────────────────────────────────────────────────────
    //
    // A note at chart time t sits at depth d = (t − scrollMs) × pxMs "flat pixels" ahead of
    // the strikeline. With perspective the screen scale at depth d is S = K / (d + K):
    //   y = horizonY + (hitY − horizonY) × S        x = cx + (flatX − cx) × S
    // so things shrink towards the vanishing point (above the top edge: the road is cut by the edge
    // and the haze). Without perspective S = 1 and y = hitY − d.

    private readonly struct Proj
    {
        public readonly double W, H, HitY, HzY, K, Cx, RoadHalf, PxMs, ScrMs;
        public readonly bool Persp;
        public readonly int Lanes;

        public Proj(double w, double h, InstrumentEditorViewModel vm, int lanes)
        {
            W = w; H = h;
            HitY = h * HitLineRatio;
            HzY = h * HorizonRatio;
            K = (HitY - HzY) * DepthFrac;
            Cx = w / 2;
            RoadHalf = Math.Min(w * RoadWidthFrac, MaxRoadPx) / 2;
            PxMs = vm.PixelsPerSecond / 1000.0;
            ScrMs = vm.ScrollOffsetMs;
            Persp = vm.HighwayPerspective;
            Lanes = Math.Max(1, lanes);
        }

        public double Depth(double ms) => (ms - ScrMs) * PxMs;

        /// <summary>Scale at depth d (1 at the strikeline, smaller ahead, &gt;1 below).</summary>
        public double Scale(double d)
        {
            if (!Persp) return 1.0;
            double z = d + K;
            return z < K * 0.02 ? 50.0 : K / z;
        }

        public double Y(double d) => Persp ? HzY + (HitY - HzY) * Scale(d) : HitY - d;

        /// <summary>Inverse of Y: depth for a screen y.</summary>
        public double DepthAt(double y)
        {
            if (!Persp) return HitY - y;
            double s = (y - HzY) / (HitY - HzY);
            if (s < 0.02) s = 0.02;
            return K / s - K;
        }

        public double TimeAt(double y) => ScrMs + DepthAt(y) / PxMs;

        public double LaneWFlat => RoadHalf * 2 / Lanes;
        public double LaneCXFlat(int lane) => Cx - RoadHalf + (lane + 0.5) * LaneWFlat;
        public double LaneLeftFlat(int lane) => Cx - RoadHalf + lane * LaneWFlat;

        public double X(double flatX, double s) => Cx + (flatX - Cx) * s;

        /// <summary>Gem radius at the strikeline: fits the lane.</summary>
        public double GemR => Math.Clamp(LaneWFlat * 0.36, NoteBaseR, NoteBaseR * 3);

        public int RoadLaneAt(double x, double y)
        {
            double s = Scale(DepthAt(y));
            double flat = Cx + (x - Cx) / s;
            return Math.Clamp((int)Math.Floor((flat - (Cx - RoadHalf)) / LaneWFlat), 0, Lanes - 1);
        }
    }

    // ── Dependency property ───────────────────────────────────────────

    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel), typeof(InstrumentEditorViewModel), typeof(YargLaneControl),
            new FrameworkPropertyMetadata(null, OnViewModelChanged));

    public InstrumentEditorViewModel? ViewModel
    {
        get => (InstrumentEditorViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (YargLaneControl)d;
        if (e.OldValue is InstrumentEditorViewModel old)
        {
            old.PropertyChanged -= ctrl.OnVmChanged;
            foreach (var t in old.Tracks) ctrl.Unsub(t);
            if (old.Playback is { } opb) opb.PropertyChanged -= ctrl.OnPlaybackChanged;
        }
        if (e.NewValue is InstrumentEditorViewModel nvm)
        {
            nvm.PropertyChanged += ctrl.OnVmChanged;
            foreach (var t in nvm.Tracks) ctrl.Sub(t);
            if (nvm.Playback is { } npb) npb.PropertyChanged += ctrl.OnPlaybackChanged;
            ctrl.PushViewportSize(nvm);
        }
        ctrl.InvalidateVisual();
    }

    /// <summary>The time span the road shows, in flat pixels (for the scrollbar).</summary>
    private void PushViewportSize(InstrumentEditorViewModel vm)
    {
        if (ActualHeight <= 0) return;
        var p = new Proj(ActualWidth, ActualHeight, vm, 5);
        vm.ViewportHeightPx = Math.Max(0, p.DepthAt(0));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (ViewModel is { } vm && vm.IsHighwayView) PushViewportSize(vm);
    }

    private void Sub(InstrumentTrack t)
    {
        t.PropertyChanged += OnTrackChanged;
        t.Phrases.CollectionChanged += OnPhrasesChanged;
        foreach (var coll in t.NotesByDifficulty.Values)
        {
            coll.CollectionChanged += OnNoteCollectionChanged;
            foreach (var n in coll) n.PropertyChanged += OnNotePropChanged;
        }
    }

    private void Unsub(InstrumentTrack t)
    {
        t.PropertyChanged -= OnTrackChanged;
        t.Phrases.CollectionChanged -= OnPhrasesChanged;
        foreach (var coll in t.NotesByDifficulty.Values)
        {
            coll.CollectionChanged -= OnNoteCollectionChanged;
            foreach (var n in coll) n.PropertyChanged -= OnNotePropChanged;
        }
    }

    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(InstrumentEditorViewModel.View):
            case nameof(InstrumentEditorViewModel.HighwayPerspective):
                if (ViewModel is { IsHighwayView: true } vm) PushViewportSize(vm);
                InvalidateVisual();
                break;
            case nameof(InstrumentEditorViewModel.Playback):
                if (ViewModel?.Playback is { } pb) { pb.PropertyChanged -= OnPlaybackChanged; pb.PropertyChanged += OnPlaybackChanged; }
                InvalidateVisual();
                break;
            case nameof(InstrumentEditorViewModel.CurrentTimeMs):
            case nameof(InstrumentEditorViewModel.AnimationFrame):
            case nameof(InstrumentEditorViewModel.ScrollOffsetMs):
            case nameof(InstrumentEditorViewModel.PixelsPerSecond):
            case nameof(InstrumentEditorViewModel.ActiveTrack):
            case nameof(InstrumentEditorViewModel.ActiveDifficulty):
            case nameof(InstrumentEditorViewModel.LoopStartMs):
            case nameof(InstrumentEditorViewModel.LoopEndMs):
            case nameof(InstrumentEditorViewModel.IsLoopEnabled):
            case nameof(InstrumentEditorViewModel.SnapToGrid):
            case nameof(InstrumentEditorViewModel.SnapDivision):
            case nameof(InstrumentEditorViewModel.Grid):
            case nameof(InstrumentEditorViewModel.Sections):
                InvalidateVisual();
                break;
        }
    }

    private void OnPlaybackChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorPlaybackViewModel.IsPlaying)) InvalidateVisual();
    }

    private void OnTrackChanged(object? s, PropertyChangedEventArgs e)   => InvalidateVisual();
    private void OnNotePropChanged(object? s, PropertyChangedEventArgs e) => InvalidateVisual();
    private void OnPhrasesChanged(object? s, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    private void OnNoteCollectionChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (InstrumentNote n in e.OldItems) n.PropertyChanged -= OnNotePropChanged;
        if (e.NewItems != null)
            foreach (InstrumentNote n in e.NewItems) n.PropertyChanged += OnNotePropChanged;
        InvalidateVisual();
    }

    // ── Construction ──────────────────────────────────────────────────

    public YargLaneControl()
    {
        Focusable    = true;
        ClipToBounds = true;
    }

    // ── Rendering ─────────────────────────────────────────────────────

    /// <summary>Opacity near the top edge (the haze): notes appear out of it instead of popping in.</summary>
    private static double HazeFade(in Proj p, double y) => p.Persp ? Math.Clamp((y - p.H * 0.02) / (p.H * 0.16), 0, 1) : 1;

    private static StreamGeometry Quad(Point a, Point b, Point c, Point d)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(a, true, true);
            ctx.LineTo(b, false, false);
            ctx.LineTo(c, false, false);
            ctx.LineTo(d, false, false);
        }
        g.Freeze();
        return g;
    }

    /// <summary>The road between two depths (clipped to the screen), from the left to the right flat x.</summary>
    private static StreamGeometry RoadSlice(in Proj p, double dNear, double dFar, double flatL, double flatR)
    {
        double sN = p.Scale(dNear), sF = p.Scale(dFar);
        double yN = Math.Min(p.H + 2, p.Y(dNear)), yF = Math.Max(-2, p.Y(dFar));
        if (p.Y(dNear) > p.H + 2) sN = p.Scale(p.DepthAt(p.H + 2));
        if (p.Y(dFar) < -2) sF = p.Scale(p.DepthAt(-2));
        return Quad(new Point(p.X(flatL, sN), yN), new Point(p.X(flatR, sN), yN), new Point(p.X(flatR, sF), yF), new Point(p.X(flatL, sF), yF));
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        var vm = ViewModel;
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));
        dc.DrawRectangle(BgGlowA, null, new Rect(0, 0, w, h));
        dc.DrawRectangle(BgGlowB, null, new Rect(0, 0, w, h));
        if (vm == null) return;

        var track = vm.ActiveTrack;
        if (track == null) { DrawEmptyState(dc, w, h); return; }

        var    inst      = track.Instrument;
        bool   drums     = inst == InstrumentType.Drums;
        int    roadLanes = RoadLanes(track);
        var    P         = new Proj(w, h, vm, roadLanes);
        bool   playing   = vm.Playback?.IsPlaying ?? false;
        double nowMs     = vm.CurrentTimeMs;
        double dpi       = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double gemR      = P.GemR;

        double dBottom = P.DepthAt(h + 2);
        double dTop    = P.DepthAt(-2);
        double tBottom = P.ScrMs + dBottom / P.PxMs;
        double tTop    = P.ScrMs + dTop / P.PxMs;
        double roadL   = P.Cx - P.RoadHalf, roadR = P.Cx + P.RoadHalf;

        var starPower = track.PhrasesOf(PhraseKind.StarPower).ToList();
        bool InStarPower(double ms) => starPower.Any(p => p.Contains(ms));

        // 1. Road + lane tints + phrase tints
        {
            dc.DrawGeometry(RoadGradient, null, RoadSlice(P, dBottom, dTop, roadL, roadR));
            dc.DrawGeometry(RoadSheen, null, RoadSlice(P, dBottom, dTop, roadL, roadR));
            for (int lane = 0; lane < roadLanes; lane++)
            {
                var c = LaneColor(inst, NoteLane(inst, lane));
                double l = P.LaneLeftFlat(lane);
                dc.DrawGeometry(LaneSet(c).LaneBg, null, RoadSlice(P, dBottom, dTop, l, l + P.LaneWFlat));
            }
            foreach (var ph in track.Phrases)
            {
                if (ph.Kind == PhraseKind.StarPower || ph.EndMs < tBottom || ph.StartMs > tTop) continue;
                double dA = Math.Max(dBottom, P.Depth(ph.StartMs)), dB = Math.Min(dTop, P.Depth(ph.EndMs));
                if (dB <= dA) continue;
                dc.DrawGeometry(ph.Kind == PhraseKind.Solo ? SoloTint : FillTint, null, RoadSlice(P, dA, dB, roadL, roadR));
            }

            // lane separators
            double sB = P.Scale(dBottom), sT = P.Scale(dTop);
            double yB = Math.Min(h + 2, P.Y(dBottom)), yT = Math.Max(-2, P.Y(dTop));
            for (int sep = 1; sep < roadLanes; sep++)
            {
                double fx = P.LaneLeftFlat(sep);
                dc.DrawLine(LaneSepPen, new Point(P.X(fx, sB), yB), new Point(P.X(fx, sT), yT));
            }
        }

        // 2. Tempo grid — sub-divisions (faint), beats (soft), bars (strong + number)
        {
            int    div     = vm.SnapToGrid ? vm.SnapDivision : 4;
            double subPx   = vm.Grid.MsPerQuarterAt(P.ScrMs) * (4.0 / div) * P.PxMs;
            int    drawDiv = subPx >= 8 ? div : 4;
            foreach (var line in vm.Grid.Lines(Math.Max(0, tBottom), tTop, drawDiv))
            {
                double d = P.Depth(line.Ms);
                double s = P.Scale(d);
                double y = P.Y(d);
                if (y < -2 || y > h + 1) continue;
                double x0 = P.X(roadL, s), x1 = P.X(roadR, s);
                double fade = HazeFade(P, y);
                if (fade <= 0.02) continue;
                if (fade < 0.999) dc.PushOpacity(fade);
                dc.DrawLine(line.IsBar ? MeasureLinePen : line.IsBeat ? BeatLinePen : GridLinePen, new Point(x0, y), new Point(x1, y));
                if (line.IsBar && s > 0.3)
                {
                    var bf = new FormattedText(line.BarNumber.ToString(), CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, LabelTypeface, Math.Max(8, 11 * Math.Min(1, s + 0.2)), BarNumberBrush, dpi);
                    dc.DrawText(bf, new Point(x1 + 8, y - bf.Height / 2));
                }
                if (fade < 0.999) dc.Pop();
            }
        }

        // 3. Road edges: rails, cyan where star power runs
        {
            double sB = P.Scale(dBottom), sT = P.Scale(dTop);
            double yB = Math.Min(h + 2, P.Y(dBottom)), yT = Math.Max(-2, P.Y(dTop));
            foreach (double edge in new[] { roadL, roadR })
            {
                dc.DrawLine(RoadEdgeGlowPen, new Point(P.X(edge, sB), yB), new Point(P.X(edge, sT), yT));
                dc.DrawLine(RoadEdgePen, new Point(P.X(edge, sB), yB), new Point(P.X(edge, sT), yT));
            }
            var spPen = FP(new Pen(new SolidColorBrush(A(SpColor, 235)), 4));
            var spGlow = FP(new Pen(new SolidColorBrush(A(SpColor, 60)), 14));
            foreach (var ph in starPower)
            {
                if (ph.EndMs < tBottom || ph.StartMs > tTop) continue;
                double dA = Math.Max(dBottom, P.Depth(ph.StartMs)), dB = Math.Min(dTop, P.Depth(ph.EndMs));
                if (dB <= dA) continue;
                double sA = P.Scale(dA), sZ = P.Scale(dB), yA = P.Y(dA), yZ = P.Y(dB);
                foreach (double edge in new[] { roadL, roadR })
                {
                    dc.DrawLine(spGlow, new Point(P.X(edge, sA), yA), new Point(P.X(edge, sZ), yZ));
                    dc.DrawLine(spPen, new Point(P.X(edge, sA), yA), new Point(P.X(edge, sZ), yZ));
                }
            }
        }

        // 4. Sections and phrase starts: a line across the road and a name chip beside it
        {
            foreach (var sec in vm.Sections)
            {
                if (sec.StartMs < tBottom || sec.StartMs > tTop) continue;
                double d = P.Depth(sec.StartMs), s = P.Scale(d), y = P.Y(d);
                double fade = HazeFade(P, y);
                if (fade <= 0.05) continue;
                dc.PushOpacity(fade);
                dc.DrawLine(SectionLinePen, new Point(P.X(roadL, s), y), new Point(P.X(roadR, s), y));
                Chip(dc, sec.Name, new Point(P.X(roadL, s) - 10, y), alignRight: true, SectionChip, SectionBrush, 11 * Math.Clamp(s + 0.15, 0.7, 1.1), dpi);
                dc.Pop();
            }
            foreach (var ph in track.Phrases)
            {
                if (ph.Kind == PhraseKind.StarPower || ph.StartMs < tBottom || ph.StartMs > tTop) continue;
                double d = P.Depth(ph.StartMs), s = P.Scale(d), y = P.Y(d);
                double fade = HazeFade(P, y);
                if (fade <= 0.05) continue;
                dc.PushOpacity(fade);
                var col = ph.Kind == PhraseKind.Solo ? SoloColor : FillColor;
                Chip(dc, ph.Kind == PhraseKind.Solo ? "SOLO" : "FILL", new Point(P.X(roadR, s) + 10, y - 12), alignRight: false,
                     PhraseLabelBg, FB(Mix(col, 60)), 10 * Math.Clamp(s + 0.15, 0.7, 1.1), dpi);
                dc.Pop();
            }
        }

        // 5. Loop region tint
        if (vm.IsLoopEnabled && vm.LoopEndMs > vm.LoopStartMs)
        {
            double dA = Math.Max(dBottom, P.Depth(vm.LoopStartMs)), dB = Math.Min(dTop, P.Depth(vm.LoopEndMs));
            if (dB > dA) dc.DrawGeometry(LoopBrush, null, RoadSlice(P, dA, dB, roadL, roadR));
        }

        // 6. Notes, far → near so nearer gems overlap farther ones
        var notes = track.Notes.OrderByDescending(n => n.StartMs).ToList();

        // 6a. Sustain tails: a glowing ribbon with a bright core (it waves while held)
        foreach (var note in notes)
        {
            if (!note.IsSustain || drums) continue;
            if (playing && note.EndMs <= nowMs) continue;
            int road = RoadIndex(inst, note.Lane, roadLanes);
            if (road < 0) continue;

            bool held = playing && note.StartMs <= nowMs && note.EndMs > nowMs;
            double dS = held ? 0 : P.Depth(note.StartMs);
            double dE = Math.Min(P.Depth(note.EndMs), dTop);
            if (dE <= dS) continue;
            if (P.Y(dS) < -2) continue;
            if (P.Y(dS) > h + 40) dS = P.DepthAt(h + 40);

            var c = InStarPower(note.StartMs) ? SpColor : LaneColor(inst, note.Lane);
            var bs = LaneSet(c);
            double fx = P.LaneCXFlat(road);
            double opacity = note.IsGhost ? 0.4 : 1.0;
            if (opacity < 0.999) dc.PushOpacity(opacity);
            // glow, body, core
            dc.DrawGeometry(bs.TailGlow, null, Ribbon(P, fx, dS, dE, gemR * TailWFrac * 2.4, held, nowMs, 0));
            dc.DrawGeometry(bs.TailBody, null, Ribbon(P, fx, dS, dE, gemR * TailWFrac, held, nowMs, 0));
            dc.DrawGeometry(bs.TailCore, null, Ribbon(P, fx, dS, dE, gemR * TailWFrac * 0.38, held, nowMs, held ? 1 : 0));
            if (opacity < 0.999) dc.Pop();
        }

        // 6b. Gems
        foreach (var note in notes)
        {
            bool held = playing && note.IsSustain && note.StartMs <= nowMs && note.EndMs > nowMs;
            if (playing && !held && note.StartMs < nowMs - 5) continue;    // already played: gone

            double d = held ? 0 : P.Depth(note.StartMs);
            if (d > dTop) continue;
            double s = P.Scale(d);
            double y = P.Y(d);
            if (y < -gemR || y > h + gemR * 3) continue;

            double hitScale = note.IsHit ? 1.0 + 0.22 * Math.Sin(Math.Min(1, note.HitAnimProgress) * Math.PI) : 1.0;
            double sc = Math.Min(s, 2.2) * hitScale;
            bool sp = InStarPower(note.StartMs);
            bool pastDim = !playing && d < 0;
            double opacity = (note.IsGhost ? 0.45 : pastDim ? 0.5 : 1.0) * HazeFade(P, y);
            if (opacity <= 0.02) continue;
            bool pushed = opacity < 0.999;
            if (pushed) dc.PushOpacity(opacity);

            int road = RoadIndex(inst, note.Lane, roadLanes);
            var color = sp ? SpColor : LaneColor(inst, note.Lane);
            var bs = LaneSet(color);

            string spriteCol = SpriteColor(inst, note.Lane, sp);
            if (road < 0 && Sprite("kick_" + spriteCol) is { } kickImg)
            {
                // kick sprite stretched across the road (its bar: 752 × 48 of 768 × 96)
                double x0 = P.X(roadL, s) + 5 * s, x1 = P.X(roadR, s) - 5 * s;
                double bh = Math.Max(5, 11 * sc);
                double sx = (x1 - x0) / 752.0, sy = bh / 48.0;
                dc.DrawImage(kickImg, new Rect(x0 - 8 * sx, y - 40 * sy, 768 * sx, 96 * sy));
                if (note.IsSelected)
                    dc.DrawRoundedRectangle(null, NoteSelPen, new Rect(x0, y - bh / 2, x1 - x0, bh), bh / 2, bh / 2);
            }
            else if (road >= 0 && DrawGemSprite(dc,
                         (drums ? (note.Lane >= 2 && !note.IsTom ? "cymbal_" : "pad_") : "gem_") + spriteCol + (!drums && note.IsHopo ? "_hopo" : ""),
                         P.X(P.LaneCXFlat(road), s), y, gemR * sc * (drums && note.Lane >= 2 && !note.IsTom ? 0.98 : 1.0)))
            {
                double cx = P.X(P.LaneCXFlat(road), s), rx = gemR * sc, ry = rx * GemFlatten;
                if (note.IsSelected)
                    dc.DrawEllipse(null, NoteSelPen, new Point(cx, y), rx * 1.08, ry * 1.12);
                if (drums && note.Velocity >= 127)
                    dc.DrawEllipse(null, AccentPen, new Point(cx, y), rx * 1.25, ry * 1.25);   // accent
            }
            else if (road < 0)
            {
                // kick: a bar across the road
                double x0 = P.X(roadL, s) + 5 * s, x1 = P.X(roadR, s) - 5 * s;
                double bh = Math.Max(4, 9 * sc);
                dc.DrawRoundedRectangle(ShadowBrush, null, new Rect(x0, y - bh / 2 + bh * 0.5, x1 - x0, bh), bh / 2, bh / 2);
                dc.DrawRoundedRectangle(bs.Side, null, new Rect(x0, y - bh / 2 + bh * 0.3, x1 - x0, bh), bh / 2, bh / 2);
                dc.DrawRoundedRectangle(note.IsSelected ? bs.RingSel : bs.Ring, note.IsSelected ? NoteSelPen : bs.RimLight,
                    new Rect(x0, y - bh / 2, x1 - x0, bh), bh / 2, bh / 2);
                dc.DrawRoundedRectangle(SpecularBrush, null, new Rect(x0 + bh, y - bh / 2 + 1, (x1 - x0) - 2 * bh, bh * 0.4), bh * 0.2, bh * 0.2);
                foreach (double cap in new[] { x0, x1 - bh * 1.6 })          // white end caps
                    dc.DrawRoundedRectangle(CapBrush, null, new Rect(cap, y - bh / 2, bh * 1.6, bh), bh / 2, bh / 2);
            }
            else
            {
                double cx = P.X(P.LaneCXFlat(road), s);
                double rx = gemR * sc, ry = rx * GemFlatten;
                bool cymbal = drums && note.Lane >= 2 && !note.IsTom;
                dc.DrawEllipse(ShadowBrush, null, new Point(cx, y + ry * 0.75), rx * 1.02, ry * 0.9);
                if (cymbal)
                {
                    // cymbal: a wide silver disc with the colour in its middle and a small dome
                    double cr = rx * 1.1, cry = ry * 0.82;
                    dc.DrawEllipse(bs.Side, null, new Point(cx, y + cry * 0.35), cr, cry);
                    dc.DrawEllipse(CymbalBrush, note.IsSelected ? NoteSelPen : CymbalRimPen, new Point(cx, y), cr, cry);
                    dc.DrawEllipse(note.IsSelected ? bs.RingSel : bs.Ring, GemRimPen, new Point(cx, y), cr * 0.62, cry * 0.62);
                    dc.DrawEllipse(CapBrush, null, new Point(cx, y - cry * 0.05), cr * 0.2, cry * 0.2);
                }
                else if (drums)
                {
                    // drum pad (snare / tom): a solid coloured pill with a lighter top
                    double pw = rx * 1.3, ph = ry * 0.72;
                    dc.DrawRoundedRectangle(bs.Side, null, new Rect(cx - pw, y - ph + ph * 0.55, pw * 2, ph * 2), ph * 0.5, ph * 0.5);
                    dc.DrawRoundedRectangle(note.IsSelected ? bs.RingSel : bs.Ring, note.IsSelected ? NoteSelPen : bs.RimLight,
                        new Rect(cx - pw, y - ph, pw * 2, ph * 2), ph * 0.5, ph * 0.5);
                    dc.DrawRoundedRectangle(SpecularBrush, null, new Rect(cx - pw * 0.85, y - ph * 0.85, pw * 1.7, ph * 0.7), ph * 0.3, ph * 0.3);
                }
                else
                {
                    // five-fret gem: coloured ring, dark well, white cap (HOPO: no cap, bright centre)
                    dc.DrawEllipse(bs.Side, null, new Point(cx, y + ry * 0.45), rx, ry);
                    dc.DrawEllipse(note.IsSelected ? bs.RingSel : bs.Ring, note.IsSelected ? NoteSelPen : GemRimPen, new Point(cx, y), rx, ry);
                    dc.DrawEllipse(WellBrush, null, new Point(cx, y + ry * 0.04), rx * 0.6, ry * 0.6);
                    if (note.IsHopo)
                    {
                        dc.DrawEllipse(bs.RingSel, HopoPen, new Point(cx, y), rx * 0.42, ry * 0.42);
                    }
                    else
                    {
                        dc.DrawEllipse(CapBrush, null, new Point(cx, y - ry * 0.06), rx * 0.42, ry * 0.42);
                    }
                    dc.DrawEllipse(SpecularBrush, null, new Point(cx - rx * 0.3, y - ry * 0.38), rx * 0.34, ry * 0.3);
                }
                if (drums && note.Velocity >= 127)
                    dc.DrawEllipse(null, AccentPen, new Point(cx, y), rx * 1.25, ry * 1.25);   // accent
            }

            if (pushed) dc.Pop();
        }

        // 7. Below the strikeline: dim the past zone a little so the strikeline reads as "now"
        dc.DrawRectangle(PastDimBrush, null, new Rect(0, P.HitY + gemR * GemFlatten * 1.6, w, Math.Max(0, h - P.HitY)));

        // 8. Strikeline: a dark band with the fret keys
        {
            double x0 = P.X(roadL, 1), x1 = P.X(roadR, 1);
            double keyH = gemR * GemFlatten * 2.3;
            // the metal bar the keys sit on
            dc.DrawRoundedRectangle(StrikeBandBrush, null, new Rect(x0 - 6, P.HitY - keyH * 0.75, x1 - x0 + 12, keyH * 1.5), 10, 10);
            dc.DrawRoundedRectangle(MetalBrush, null, new Rect(x0 - 10, P.HitY + keyH * 0.72, x1 - x0 + 20, keyH * 0.32), 6, 6);
            dc.DrawLine(HitLinePen, new Point(x0, P.HitY - keyH * 0.75), new Point(x1, P.HitY - keyH * 0.75));

            // kick key: a bar under the pads
            if (drums)
            {
                var kb = LaneSet(LaneColor(inst, 0));
                double flash = Flash(track, 0, playing, nowMs, out bool holding);
                var r = new Rect(x0 + 4, P.HitY + keyH * 0.48, x1 - x0 - 8, Math.Max(5, keyH * 0.22));
                dc.DrawRoundedRectangle(flash > 0 ? kb.KeyLit : kb.KeyFill, KeyRimPen, r, r.Height / 2, r.Height / 2);
                if (flash > 0)
                {
                    dc.PushOpacity(flash);
                    dc.DrawRoundedRectangle(kb.Glow, null, new Rect(r.X, r.Y - r.Height * 2, r.Width, r.Height * 5), r.Height, r.Height);
                    dc.Pop();
                }
            }

            for (int road = 0; road < roadLanes; road++)
            {
                int lane = NoteLane(inst, road);
                var bs = LaneSet(LaneColor(inst, lane));
                double cx = P.LaneCXFlat(road);
                double kw = Math.Min(P.LaneWFlat * 0.40, gemR * 1.35), kh = keyH * 0.5;
                double flash = Flash(track, lane, playing, nowMs, out bool holding);
                bool lit = flash > 0 || holding;

                if (lit)
                {
                    double gl = 1 + 0.8 * flash;
                    dc.PushOpacity(Math.Max(flash, holding ? 0.7 : 0));
                    dc.DrawEllipse(bs.Glow, null, new Point(cx, P.HitY), kw * 2.0 * gl, kh * 3.0 * gl);
                    dc.Pop();
                }
                if (Sprite($"fret_{SpriteColor(inst, lane, false)}{(lit ? "_lit" : "")}") is { } key)
                {
                    // the key sprite: a coloured ring on a chrome socket, lit when hit / held
                    double ks = kw * 1.05 / 172.0;
                    dc.DrawImage(key, new Rect(cx - 192 * ks, P.HitY - 144 * ks, 384 * ks, 288 * ks));
                    if (flash > 0 && Sprite("flash") is { } fl)
                    {
                        dc.PushOpacity(flash);
                        double fs = kw * (1.6 + 1.2 * (1 - flash)) / 128.0;
                        dc.DrawImage(fl, new Rect(cx - 128 * fs, P.HitY - kh - 128 * fs * 0.8, 256 * fs, 256 * fs * 0.8));
                        dc.Pop();
                    }
                    if (flash > 0) Sparks(dc, bs.Base, cx, P.HitY - kh, kw, flash);
                    continue;
                }
                // the key: a box outlined in the lane colour on the metal bar; it fills with light when hit / held
                var keyRect = new Rect(cx - kw, P.HitY - kh, kw * 2, kh * 2);
                var keyPen = new Pen(new SolidColorBrush(lit ? Mix(bs.Base, 90) : bs.Base), 3.2);
                keyPen.Freeze();
                dc.DrawRoundedRectangle(ShadowBrush, null, new Rect(keyRect.X, keyRect.Y + kh * 0.45, keyRect.Width, keyRect.Height), 6, 6);
                dc.DrawRoundedRectangle(lit ? bs.KeyLit : WellBrush, keyPen, keyRect, 6, 6);
                dc.DrawRoundedRectangle(null, bs.RimLight, new Rect(keyRect.X + 3, keyRect.Y + 3, keyRect.Width - 6, keyRect.Height - 6), 4, 4);
                if (lit)
                {
                    dc.PushOpacity(Math.Max(flash, 0.5) * 0.9);
                    dc.DrawRoundedRectangle(HitFlashBrush, null, new Rect(cx - kw * 0.6, P.HitY - kh * 0.45, kw * 1.2, kh * 0.9), 4, 4);
                    dc.Pop();
                }
                if (flash > 0) Sparks(dc, bs.Base, cx, P.HitY - kh, kw, flash);
            }
        }

        // 9. Lane labels below the strikeline
        {
            double labelY = P.HitY + gemR * GemFlatten * 2.3 * 1.06 + 4;          // under the metal bar
            for (int road = 0; road < roadLanes; road++)
            {
                int lane = NoteLane(inst, road);
                string label = lane < track.LaneNames.Length ? track.LaneNames[lane] : $"L{lane + 1}";
                var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    LabelTypeface, 10, LabelBrush, dpi)
                {
                    MaxTextWidth = Math.Max(1, P.LaneWFlat - 4), Trimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center,
                };
                dc.DrawText(ft, new Point(P.LaneLeftFlat(road), labelY));
            }
            if (drums)
            {
                var ft = new FormattedText(L.T("Bombo: barra de abajo · Mayús+clic para ponerlo"), CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, LabelTypeface, 9.5, TimeLabelBrush, dpi);
                dc.DrawText(ft, new Point(P.Cx - ft.Width / 2, labelY + 16));
            }
        }

        // 10. Haze at the far end of the road
        if (P.Persp) dc.DrawRectangle(HazeBrush, null, new Rect(0, 0, w, h * 0.2));

        // 11. Time overlay (top-right) + mode hint
        {
            var ft = new FormattedText(MidiLyricService.FormatMs(nowMs) + "  " + vm.Grid.Label(nowMs),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, BoldTypeface, 11, TimeLabelBrush, dpi);
            dc.DrawText(ft, new Point(w - ft.Width - 10, 8));
            if (!playing)
            {
                var hint = new FormattedText(L.T("pausa · las notas ya tocadas se ven atenuadas bajo la línea"),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, 9, TimeLabelBrush, dpi);
                dc.DrawText(hint, new Point(w - hint.Width - 10, 8 + ft.Height + 2));
            }
        }
    }

    /// <summary>How lit a lane's key is: 1 right when a note crosses, fading with its hit animation.</summary>
    private static double Flash(InstrumentTrack track, int lane, bool playing, double nowMs, out bool holding)
    {
        double flash = 0;
        holding = false;
        foreach (var n in track.Notes)
        {
            if (n.Lane != lane) continue;
            if (n.IsHit) flash = Math.Max(flash, 1.0 - Math.Min(1, n.HitAnimProgress));
            if (playing && n.IsSustain && n.StartMs <= nowMs && n.EndMs > nowMs) holding = true;
        }
        return flash;
    }

    /// <summary>A few sparks thrown up from a key when its note is hit.</summary>
    private static void Sparks(DrawingContext dc, Color c, double cx, double y, double kw, double flash)
    {
        double t = 1 - flash;                         // 0 at the hit → 1 when the animation ends
        var pen = new Pen(new SolidColorBrush(A(Mix(c, 120), (byte)(230 * flash))), 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        for (int k = 0; k < 7; k++)
        {
            double ang = (-90 + (k - 3) * 22) * Math.PI / 180;
            double r0 = kw * (0.3 + 1.6 * t), r1 = r0 + kw * 0.45 * flash;
            dc.DrawLine(pen, new Point(cx + Math.Cos(ang) * r0, y + Math.Sin(ang) * r0 * 0.8),
                             new Point(cx + Math.Cos(ang) * r1, y + Math.Sin(ang) * r1 * 0.8));
        }
    }

    /// <summary>A sustain ribbon from depth dS to dE along a lane; while held its core waves (the whammy).</summary>
    private static StreamGeometry Ribbon(in Proj p, double fx, double dS, double dE, double halfW, bool held, double nowMs, double wave)
    {
        var g = new StreamGeometry();
        int steps = held && wave > 0 ? 24 : 1;
        var left = new List<Point>(steps + 1);
        var right = new List<Point>(steps + 1);
        for (int i = 0; i <= steps; i++)
        {
            double d = dS + (dE - dS) * i / steps;
            double s = p.Scale(d), y = p.Y(d);
            double off = wave > 0 ? Math.Sin(d * 0.06 - nowMs * 0.012) * halfW * 1.4 * Math.Min(s, 1.5) : 0;
            double x = p.X(fx, s) + off, hw = halfW * Math.Min(s, 2.2);
            left.Add(new Point(x - hw, y));
            right.Add(new Point(x + hw, y));
        }
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(left[0], true, true);
            for (int i = 1; i < left.Count; i++) ctx.LineTo(left[i], false, false);
            for (int i = right.Count - 1; i >= 0; i--) ctx.LineTo(right[i], false, false);
        }
        g.Freeze();
        return g;
    }

    /// <summary>A rounded label chip (section names, SOLO / FILL).</summary>
    private static void Chip(DrawingContext dc, string text, Point at, bool alignRight, Brush bg, Brush fg, double size, double dpi)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, BoldTypeface, Math.Max(8, size), fg, dpi);
        double pw = ft.Width + 14, ph = ft.Height + 4;
        double x = alignRight ? at.X - pw : at.X;
        dc.DrawRoundedRectangle(bg, null, new Rect(x, at.Y - ph / 2, pw, ph), ph / 2, ph / 2);
        dc.DrawText(ft, new Point(x + 7, at.Y - ft.Height / 2));
    }

    // ── Empty state ───────────────────────────────────────────────────

    private void DrawEmptyState(DrawingContext dc, double w, double h)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string msg = L.T("Abre un archivo MIDI para comenzar");
        var ft = new FormattedText(msg, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, 14, EmptyStateBrush, dpi);
        dc.DrawText(ft, new Point((w - ft.Width) / 2, (h - ft.Height) / 2));
    }

    // ── Coordinate helpers ─────────────────────────────────────────────

    private Proj? CurrentProj()
    {
        var vm = ViewModel;
        if (vm == null || ActualWidth <= 0 || ActualHeight <= 0) return null;
        return new Proj(ActualWidth, ActualHeight, vm, vm.ActiveTrack is { } t ? RoadLanes(t) : 5);
    }

    /// <summary>Screen Y → chart time in ms (inverse of the projection).</summary>
    private double TimeAt(double y) => CurrentProj()?.TimeAt(y) ?? 0;

    /// <summary>Screen point → note lane (follows the perspective; drums: the pad under it).</summary>
    private int LaneAt(double x, double y)
    {
        var inst = ViewModel?.ActiveTrack?.Instrument ?? InstrumentType.Guitar;
        return NoteLane(inst, CurrentProj()?.RoadLaneAt(x, y) ?? 0);
    }

    // ── Hit test ──────────────────────────────────────────────────────

    private enum DragMode { None, AddNote, MoveNote, ResizeTail }
    private enum HitPart  { None, Head, TailTop }

    private DragMode        _drag      = DragMode.None;
    private InstrumentNote? _dragNote;
    private Point           _dragStart;
    private double          _origStartMs;
    private double          _origDurMs;
    private int             _origLane;
    private bool            _moved;
    private List<(InstrumentNote n, double start, int lane)> _moveGroup = [];

    private (InstrumentNote? note, HitPart part) HitTest(Point pt)
    {
        var vm = ViewModel; if (vm == null || vm.ActiveTrack == null) return default;
        var track = vm.ActiveTrack;
        int roadLanes = RoadLanes(track);
        var P = new Proj(ActualWidth, ActualHeight, vm, roadLanes);
        var inst = track.Instrument;
        double gemR = P.GemR;

        // nearest (largest) first, like the drawing order reversed
        foreach (var n in track.Notes.OrderBy(n => n.StartMs))
        {
            int    road = RoadIndex(inst, n.Lane, roadLanes);
            double d    = P.Depth(n.StartMs);
            double s    = P.Scale(d);
            if (s < 0.04) continue;
            double y    = P.Y(d);
            double sc   = Math.Min(s, 2.2);
            double rx   = Math.Max(6, gemR * sc), ry = Math.Max(4, rx * GemFlatten);

            bool headHit;
            if (road < 0)
            {
                double x0 = P.X(P.Cx - P.RoadHalf, s), x1 = P.X(P.Cx + P.RoadHalf, s);
                headHit = pt.X >= x0 && pt.X <= x1 && Math.Abs(pt.Y - y) <= Math.Max(5, 7 * sc);
            }
            else
            {
                double cx = P.X(P.LaneCXFlat(road), s);
                double nx = (pt.X - cx) / (rx * 1.15 + 2), ny = (pt.Y - y) / (ry + 2);
                headHit = nx * nx + ny * ny <= 1.0;
            }
            if (headHit) return (n, HitPart.Head);

            if (n.IsSustain && road >= 0 && inst != InstrumentType.Drums)
            {
                double cx = P.X(P.LaneCXFlat(road), s);
                double dE = P.Depth(n.EndMs), sE = P.Scale(dE), yE = P.Y(dE);
                double hwE = Math.Max(4, gemR * TailWFrac * sE);
                double cxE = P.X(P.LaneCXFlat(road), sE);
                if (Math.Abs(pt.Y - yE) <= EdgeHitZone && pt.X >= cxE - hwE - 3 && pt.X <= cxE + hwE + 3)
                    return (n, HitPart.TailTop);

                // tail body: interpolate the half-width along the tail
                if (pt.Y < y && pt.Y > yE)
                {
                    double f  = (y - pt.Y) / Math.Max(1, y - yE);
                    double cxT = cx + (cxE - cx) * f;
                    double hwT = (gemR * TailWFrac * sc) + (hwE - gemR * TailWFrac * sc) * f;
                    if (Math.Abs(pt.X - cxT) <= hwT + 2) return (n, HitPart.Head);
                }
            }
        }
        return default;
    }

    // ── Mouse interaction ─────────────────────────────────────────────

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var pt = e.GetPosition(this);
        var vm = ViewModel; if (vm == null) return;

        var (note, part) = HitTest(pt);
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        _moved = false;

        if (note == null)
        {
            if (vm.ActiveTrack == null) return;

            double startMs = vm.SnapTime(Math.Max(0, TimeAt(pt.Y)));
            bool kick = shift && vm.ActiveTrack.Instrument == InstrumentType.Drums;
            int    lane    = kick ? 0 : LaneAt(pt.X, pt.Y);

            vm.PushUndo();
            if (!ctrl) vm.ClearSelection();
            var added = vm.CreateNote(startMs, lane, vm.DefaultNoteLengthMs(startMs));
            if (added == null) return;

            _drag        = DragMode.AddNote;
            _dragNote    = added;
            _origStartMs = added.StartMs;
            _origDurMs   = added.DurationMs;
        }
        else
        {
            if (ctrl) { note.IsSelected = !note.IsSelected; vm.RaiseSelectionCommands(); InvalidateVisual(); e.Handled = true; return; }
            if (!note.IsSelected) { vm.ClearSelection(); note.IsSelected = true; vm.RaiseSelectionCommands(); }
            vm.PushUndo();

            _drag        = part == HitPart.TailTop ? DragMode.ResizeTail : DragMode.MoveNote;
            _dragNote    = note;
            _origStartMs = note.StartMs;
            _origDurMs   = note.DurationMs;
            _origLane    = note.Lane;
            _moveGroup   = vm.Tracks.SelectMany(t => t.Notes).Where(n => n.IsSelected).Select(n => (n, n.StartMs, n.Lane)).ToList();
        }

        _dragStart = pt;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pt = e.GetPosition(this);
        var vm = ViewModel;

        if (_drag == DragMode.None || _dragNote == null || vm == null)
        {
            UpdateCursor(pt);
            return;
        }

        if ((pt - _dragStart).Length > 4) _moved = true;
        int maxLane = (vm.ActiveTrack?.LaneCount ?? 1) - 1;
        bool drums = vm.ActiveTrack?.Instrument == InstrumentType.Drums;

        switch (_drag)
        {
            case DragMode.AddNote:
            {
                if (drums) break;                    // drum hits have no length
                double endTime = Math.Max(_origStartMs + MinNoteMs, vm.SnapTime(TimeAt(pt.Y)));
                _dragNote.DurationMs = endTime - _dragNote.StartMs;
                break;
            }

            case DragMode.ResizeTail:
            {
                double endTime = Math.Max(_dragNote.StartMs + MinNoteMs, vm.SnapTime(TimeAt(pt.Y)));
                _dragNote.DurationMs = endTime - _dragNote.StartMs;
                break;
            }

            case DragMode.MoveNote:
            {
                double dtMs = vm.SnapTime(_origStartMs + TimeAt(pt.Y) - TimeAt(_dragStart.Y)) - _origStartMs;
                int    dl   = LaneAt(pt.X, pt.Y) - LaneAt(_dragStart.X, _dragStart.Y);
                double minStart = _moveGroup.Count > 0 ? _moveGroup.Min(g => g.start) : 0;
                if (minStart + dtMs < 0) dtMs = -minStart;
                // the kick stays the kick and pads stay pads when dragged sideways
                if (_moveGroup.Any(g => g.lane + dl < (drums && g.lane > 0 ? 1 : 0) || g.lane + dl > maxLane || (drums && g.lane == 0))) dl = 0;
                foreach (var (n, start, lane) in _moveGroup)
                {
                    n.StartMs = start + dtMs;
                    n.Lane    = lane + dl;
                }
                break;
            }
        }

        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (ViewModel is { } vm && _drag is DragMode.MoveNote or DragMode.ResizeTail && !_moved)
            vm.DiscardUndoIfUnchanged();   // plain click on a note: nothing changed
        _drag     = DragMode.None;
        _dragNote = null;
        _moveGroup = [];
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(this);
        var vm = ViewModel; if (vm == null) return;

        var (note, _) = HitTest(pt);
        if (note != null)
        {
            vm.PushUndo();
            vm.ActiveTrack?.Notes.Remove(note);
        }
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var vm = ViewModel; if (vm == null) return;
        double d = e.Delta;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            var P = CurrentProj(); if (P is null) return;
            double ptY      = e.GetPosition(this).Y;
            double timeAtPt = P.Value.TimeAt(ptY);         // before the zoom change
            double depthAt  = P.Value.DepthAt(ptY);        // independent of the zoom

            double factor = d > 0 ? 1.15 : 1.0 / 1.15;
            vm.PixelsPerSecond *= factor;
            double newPxMs = vm.PixelsPerSecond / 1000.0;

            // keep the time under the cursor at the same screen depth
            vm.ScrollOffsetMs = Math.Max(0, timeAtPt - depthAt / newPxMs);
        }
        else
        {
            double pxMs   = vm.PixelsPerSecond / 1000.0;
            double deltMs = d / 120.0 * 60 / pxMs;   // wheel up = forward in time
            // Wheel notches arrive in bursts (high-resolution wheels: dozens per second);
            // seeking the decoder on every one garbles the sound, so gather them and
            // seek once per short tick.
            _pendingWheelMs += deltMs;
            if (_wheelTimer is null)
            {
                _wheelTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
                _wheelTimer.Tick += (_, _) =>
                {
                    _wheelTimer.Stop();
                    if (ViewModel is { } v && Math.Abs(_pendingWheelMs) > 0.001)
                        v.Seek(v.ScrollOffsetMs + _pendingWheelMs);
                    _pendingWheelMs = 0;
                };
            }
            if (!_wheelTimer.IsEnabled) _wheelTimer.Start();
        }

        InvalidateVisual();
        e.Handled = true;
    }

    private double _pendingWheelMs;
    private System.Windows.Threading.DispatcherTimer? _wheelTimer;

    // ── Cursor ────────────────────────────────────────────────────────

    private void UpdateCursor(Point pt)
    {
        var (note, part) = HitTest(pt);
        Cursor = (note, part) switch
        {
            (null, _)            => Cursors.Cross,
            (_, HitPart.TailTop) => Cursors.SizeNS,
            _                    => Cursors.SizeAll,
        };
    }

    protected override void OnMouseLeave(MouseEventArgs e) => Cursor = Cursors.Arrow;
}
