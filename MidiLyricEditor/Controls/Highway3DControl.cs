using MidiLyricEditor.Services;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using MidiLyricEditor.Models;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor.Controls;

/// <summary>
/// The instrument highway in real 3D (WPF Viewport3D), like the game: a road under a perspective camera,
/// gems as pucks with YARG's note faces on top (Assets/Highway/top_*.png, see tools/assets), cymbals
/// as metal discs, drum pads as bars, the kick as a bar across the road, sustains as glowing strips,
/// fret buttons that light up, star power notes in cyan. It is a view for playing back and looking at
/// the chart (the default highway since v1.20.0); a click switches to the 2D highway to edit, the mouse
/// wheel moves through the song. While it plays, notes light up as they are hit (Highway3DControl.Effects.cs). Models are reused from frame to frame (see the scene notes below).
/// </summary>
public sealed partial class Highway3DControl : Border
{
    // world units: a lane is 1 wide; time runs along −z (ahead = into the screen)
    private const double LaneW = 1.0;
    private const double AheadUnits = 26;          // road length shown
    private const double BehindUnits = 2.2;        // road below the strikeline
    private const double GemR = 0.38, GemH = 0.13;

    private readonly Viewport3D _view = new() { ClipToBounds = true, IsHitTestVisible = false };
    private readonly Model3DGroup _static = new();
    private readonly TextBlock _time = new()
    {
        Foreground = new SolidColorBrush(Color.FromRgb(179, 175, 166)), FontSize = 11, FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 8, 12, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
    };
    private InstrumentTrack? _builtFor;
    private int _builtLanes;

    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(InstrumentEditorViewModel), typeof(Highway3DControl),
            new FrameworkPropertyMetadata(null, (d, e) => ((Highway3DControl)d).OnVm(e)));

    public InstrumentEditorViewModel? ViewModel
    {
        get => (InstrumentEditorViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>
    /// Only to look at (the main window): a click plays nothing and edits nothing, the wheel asks to move
    /// through the song and <see cref="IsPlaying"/> comes from outside.
    /// </summary>
    public bool IsPreview { get; set; }

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(nameof(IsPlaying), typeof(bool), typeof(Highway3DControl),
        new FrameworkPropertyMetadata(false, (d, _) => ((Highway3DControl)d).Schedule()));
    public bool IsPlaying { get => (bool)GetValue(IsPlayingProperty); set => SetValue(IsPlayingProperty, value); }

    /// <summary>The wheel over the preview: go to this time.</summary>
    public event Action<double>? SeekRequested;

    public Highway3DControl()
    {
        var bg = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        bg.GradientStops.Add(new GradientStop(Color.FromRgb(30, 30, 28), 0));
        bg.GradientStops.Add(new GradientStop(Color.FromRgb(19, 19, 18), 1));
        Background = bg;
        _view.Camera = new PerspectiveCamera(new Point3D(0, 4.3, 5.4), new Vector3D(0, -0.52, -1), new Vector3D(0, 1, 0), 52)
        {
            NearPlaneDistance = 1, FarPlaneDistance = 60,   // the road is 3 to 32 units away: more depth precision than 0.125 to infinity
        };
        var lights = new Model3DGroup();
        lights.Children.Add(new AmbientLight(Color.FromRgb(70, 74, 92)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(235, 235, 245), new Vector3D(-0.35, -1, -0.55)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(90, 100, 140), new Vector3D(0.5, -0.4, 0.8)));
        var all = new Model3DGroup();
        all.Children.Add(lights);
        all.Children.Add(_static);
        _view.Children.Add(new ModelVisual3D { Content = all });
        var grid = new Grid();
        grid.Children.Add(_view);
        grid.Children.Add(_time);
        Child = grid;
        Focusable = true;
        IsVisibleChanged += (_, _) => Refresh();
    }

    private void OnVm(DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is InstrumentEditorViewModel o) o.PropertyChanged -= OnVmChanged;
        if (e.NewValue is InstrumentEditorViewModel n) n.PropertyChanged += OnVmChanged;
        _builtFor = null;
        Refresh();
    }

    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(InstrumentEditorViewModel.CurrentTimeMs):
            case nameof(InstrumentEditorViewModel.AnimationFrame):
            case nameof(InstrumentEditorViewModel.ScrollOffsetMs):
            case nameof(InstrumentEditorViewModel.PixelsPerSecond):
            case nameof(InstrumentEditorViewModel.ActiveDifficulty):
            case nameof(InstrumentEditorViewModel.Grid):
                Schedule();
                break;
            case nameof(InstrumentEditorViewModel.ActiveTrack):
                _builtFor = null;
                Schedule();
                break;
        }
    }

    /// <summary>Editing happens on the 2D highway: a click (or the start of a drag) here switches to it.</summary>
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (!IsPreview && e.ChangedButton is MouseButton.Left or MouseButton.Right && ViewModel is { } vm)
        {
            vm.EditIn2D();
            e.Handled = true;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            double pxMs = vm.PixelsPerSecond / 1000.0;
            double to = Math.Max(0, vm.ScrollOffsetMs + e.Delta / 120.0 * 60 / pxMs);
            if (IsPreview) SeekRequested?.Invoke(to); else vm.Seek(to);
        }
        e.Handled = true;
    }

    // ── materials and meshes ──────────────────────────────────────────

    private static readonly Dictionary<string, Material> _mats = [];

    private static Material Mat(Color c, double spec = 50, Color? emissive = null)
    {
        string key = $"c{c}{spec}{emissive}";
        if (_mats.TryGetValue(key, out var m)) return m;
        var g = new MaterialGroup();
        g.Children.Add(new DiffuseMaterial(new SolidColorBrush(c)));
        if (spec > 0) g.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(230, 230, 240)), spec));
        if (emissive is { } em) g.Children.Add(new EmissiveMaterial(new SolidColorBrush(em)));
        g.Freeze();
        return _mats[key] = g;
    }

    /// <summary>A face texture from Assets/Highway (falls back to a plain colour).</summary>
    private static Material Face(string name, Color fallback, bool lit = false)
    {
        string key = "f" + name + lit;
        if (_mats.TryGetValue(key, out var m)) return m;
        var img = YargLaneControl.Sprite(name);
        var g = new MaterialGroup();
        g.Children.Add(img is null ? new DiffuseMaterial(new SolidColorBrush(fallback)) : new DiffuseMaterial(new ImageBrush(img)));
        g.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(255, 255, 255)), 70));
        if (lit && img is not null) g.Children.Add(new EmissiveMaterial(new ImageBrush(img) { Opacity = 0.9 }));
        g.Freeze();
        return _mats[key] = g;
    }

    private static Color Dark(Color c, double f) => Color.FromRgb((byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));

    private static readonly Dictionary<string, (MeshGeometry3D top, MeshGeometry3D side)> _cyl = [];

    /// <summary>A cylinder (top cap with planar UVs for a face texture, and its side).</summary>
    private static (MeshGeometry3D top, MeshGeometry3D side) Cylinder(double r, double h, int seg = 40)
    {
        string key = $"{r}|{h}";
        if (_cyl.TryGetValue(key, out var c)) return c;
        var top = new MeshGeometry3D();
        var side = new MeshGeometry3D();
        top.Positions.Add(new Point3D(0, h, 0)); top.TextureCoordinates.Add(new Point(0.5, 0.5));
        for (int i = 0; i <= seg; i++)
        {
            double a = 2 * Math.PI * i / seg, x = Math.Cos(a) * r, z = Math.Sin(a) * r;
            top.Positions.Add(new Point3D(x, h, z));
            top.TextureCoordinates.Add(new Point(0.5 + x / (2 * r), 0.5 + z / (2 * r)));
            side.Positions.Add(new Point3D(x, h, z));
            side.Positions.Add(new Point3D(x, 0, z));
            side.Normals.Add(new Vector3D(x, 0, z));
            side.Normals.Add(new Vector3D(x, 0, z));
        }
        for (int i = 1; i <= seg; i++) { top.TriangleIndices.Add(0); top.TriangleIndices.Add(i + 1); top.TriangleIndices.Add(i); }
        for (int i = 0; i < seg; i++)
        {
            int a = i * 2, b = a + 1, c2 = a + 2, d = a + 3;
            side.TriangleIndices.Add(a); side.TriangleIndices.Add(c2); side.TriangleIndices.Add(b);
            side.TriangleIndices.Add(b); side.TriangleIndices.Add(c2); side.TriangleIndices.Add(d);
        }
        top.Freeze(); side.Freeze();
        return _cyl[key] = (top, side);
    }

    /// <summary>An axis-aligned box from (x0, y0, z0) to (x1, y1, z1).</summary>
    private static MeshGeometry3D Box(double x0, double y0, double z0, double x1, double y1, double z1)
    {
        var m = new MeshGeometry3D();
        void Face(Point3D a, Point3D b, Point3D c, Point3D d)
        {
            int i = m.Positions.Count;
            m.Positions.Add(a); m.Positions.Add(b); m.Positions.Add(c); m.Positions.Add(d);
            m.TextureCoordinates.Add(new Point(0, 1)); m.TextureCoordinates.Add(new Point(1, 1));
            m.TextureCoordinates.Add(new Point(1, 0)); m.TextureCoordinates.Add(new Point(0, 0));
            m.TriangleIndices.Add(i); m.TriangleIndices.Add(i + 1); m.TriangleIndices.Add(i + 2);
            m.TriangleIndices.Add(i); m.TriangleIndices.Add(i + 2); m.TriangleIndices.Add(i + 3);
        }
        Face(new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0), new(x0, y1, z0));   // top
        Face(new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1));   // front
        Face(new(x1, y0, z0), new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0));   // back
        Face(new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0));   // left
        Face(new(x1, y0, z1), new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1));   // right
        m.Freeze();
        return m;
    }

    private static GeometryModel3D Model(MeshGeometry3D mesh, Material mat, Transform3D? t = null) =>
        new(mesh, mat) { BackMaterial = mat, Transform = t ?? Transform3D.Identity };

    // ── scene ─────────────────────────────────────────────────────────
    //
    // Built once and then only moved: the road and the fret buttons are made when the track changes (the
    // buttons swap their material when lit), every note on screen has its own little model group that is
    // created when the note comes into view, moved with its TranslateTransform3D each frame and handed back
    // to a pool (by look) when it leaves, so playing a dense chart creates almost nothing. Beat and bar lines
    // come from a pool of unit boxes scaled by a matrix. Meshes and materials are frozen and shared.

    private static double LaneX(int road, int lanes) => (road + 0.5 - lanes / 2.0) * LaneW;

    private static readonly Dictionary<string, MeshGeometry3D> _boxes = [];

    /// <summary>A shared frozen box mesh (same corners = same mesh).</summary>
    private static MeshGeometry3D CachedBox(double x0, double y0, double z0, double x1, double y1, double z1)
    {
        string key = FormattableString.Invariant($"{x0}|{y0}|{z0}|{x1}|{y1}|{z1}");
        if (_boxes.TryGetValue(key, out var m)) return m;
        return _boxes[key] = Box(x0, y0, z0, x1, y1, z1);
    }

    private static readonly MeshGeometry3D UnitBox = Box(0, 0, 0, 1, 1, 1);

    private static Transform3D Frozen(Transform3D t) { t.Freeze(); return t; }

    // Notes closer together than their own size overlap. Flat tops at one height would share a plane and
    // flicker, so every note leans a little towards the player: its top falls by Lean per unit of z. Two
    // notes in a lane are then parallel planes with the nearer one above by Lean × their distance, wherever
    // they are on the road and at any zoom, like laid roof tiles, and no note ever changes height.
    // The heights of the kinds keep them apart where they cross: fret buttons 0.06 < kick 0.10 < drum pads
    // and cymbals 0.15 (a pad or cymbal can only meet a kick less than 0.47 away, 0.047 of lean).
    internal const double Lean = 0.1;
    private const double FretH = 0.06;
    private static Transform3D Leaning(double lift) =>
        Frozen(new MatrixTransform3D(new Matrix3D(1, 0, 0, 0, 0, 1, 0, 0, 0, -Lean, 1, 0, 0, lift, 0, 1)));
    private static readonly Transform3D GemLean = Leaning(0.045);
    private static readonly Transform3D CymbalLean = Leaning(0.116);
    private static readonly Transform3D PadLean = Leaning(0.03);
    private static readonly Transform3D KickLean = Leaning(0.012);

    /// <summary>How a note looks; notes with the same look share pooled visuals.</summary>
    private readonly record struct NoteLook(int Kind, string Sprite, Color Color);
    private const int KindGem = 0, KindHopo = 1, KindCymbal = 2, KindPad = 3, KindKick = 4;

    private sealed class NoteVisual
    {
        public required NoteLook Look;
        public readonly Model3DGroup Group = new();
        public readonly Model3DGroup Gem = new();
        public readonly TranslateTransform3D Move = new();
        public GeometryModel3D? Sustain;
        public MatrixTransform3D? SustainShape;
        public bool GemShown = true, SustainShown, SustainLit;
        public int Seen;
    }

    private readonly Model3DGroup _frets = new();
    private readonly Model3DGroup _lines = new();
    private readonly Model3DGroup _notes = new();
    private readonly List<(GeometryModel3D top, GeometryModel3D side, Color c, string sprite)> _fretModels = [];
    private readonly bool[] _fretLit = new bool[8];
    private readonly List<GeometryModel3D> _linePool = [];
    private readonly Dictionary<InstrumentNote, NoteVisual> _visible = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<NoteLook, Stack<NoteVisual>> _free = [];
    private int _frame;
    private bool _scheduled;

    private void BuildStatic(InstrumentTrack track, int lanes)
    {
        _static.Children.Clear();
        double half = lanes * LaneW / 2;
        // the road, lane tints, separators, rails
        _static.Children.Add(Model(Box(-half, -0.06, -AheadUnits, half, 0, BehindUnits), Mat(Color.FromRgb(14, 17, 32), 0)));
        for (int road = 0; road < lanes; road++)
        {
            int lane = track.Instrument == InstrumentType.Drums ? road + 1 : road;
            var c = YargLaneControl.LaneColor(track.Instrument, lane);
            double x = LaneX(road, lanes);
            _static.Children.Add(Model(Box(x - 0.46, 0.001, -AheadUnits, x + 0.46, 0.002, BehindUnits), Mat(Color.FromArgb(255, (byte)(14 + c.R / 16), (byte)(17 + c.G / 16), (byte)(32 + c.B / 16)), 0)));
            if (road > 0)
                _static.Children.Add(Model(Box(x - 0.5 - 0.008, 0.003, -AheadUnits, x - 0.5 + 0.008, 0.004, BehindUnits), Mat(Color.FromRgb(60, 68, 100), 0)));
        }
        foreach (double edge in new[] { -half - 0.06, half })
            _static.Children.Add(Model(Box(edge, -0.06, -AheadUnits, edge + 0.06, 0.08, BehindUnits), Mat(Color.FromRgb(175, 182, 200), 80)));
        // strikeline bar
        _static.Children.Add(Model(Box(-half - 0.1, 0.0, 0.42, half + 0.1, 0.03, 0.58), Mat(Color.FromRgb(150, 156, 175), 90)));
        _static.Children.Add(_lines);
        _static.Children.Add(_frets);
        _static.Children.Add(_notes);
        _static.Children.Add(_effects);   // last: they add light on top of what is already drawn

        // fret buttons: built once, they only change material when lit
        _frets.Children.Clear();
        _fretModels.Clear();
        var inst = track.Instrument;
        for (int road = 0; road < lanes; road++)
        {
            int lane = inst == InstrumentType.Drums ? road + 1 : road;
            var c = YargLaneControl.LaneColor(inst, lane);
            var sprite = "top_fret_" + YargLaneControl.SpriteColor(inst, lane, false);
            var (top, side) = Cylinder(0.42, FretH);
            var t = Frozen(new TranslateTransform3D(LaneX(road, lanes), 0, 0.15));
            var mt = Model(top, Face(sprite, c), t);
            var ms = Model(side, Mat(Dark(c, 0.5), 40), t);
            _frets.Children.Add(mt);
            _frets.Children.Add(ms);
            _fretModels.Add((mt, ms, c, sprite));
            if (road < _fretLit.Length) _fretLit[road] = false;
        }

        // the notes of another track / lane count look different: start over
        _notes.Children.Clear();
        _visible.Clear();
        _free.Clear();
        ResetEffects();
        _builtFor = track;
        _builtLanes = lanes;
    }

    /// <summary>Builds the scene now even when not on screen (pictures in the tests).</summary>
    internal void RenderNow() => Refresh(true);

    /// <summary>Models on screen that change from frame to frame (notes, beat lines, fret buttons).</summary>
    internal int ModelCount => _notes.Children.Count + _lines.Children.Count + _frets.Children.Count + _effects.Children.Count;

    /// <summary>Models created since the track was built: stays flat while a song plays when the pools work.</summary>
    internal int PooledVisuals => _visible.Count + _free.Values.Sum(s => s.Count);

    /// <summary>Several view-model properties change per frame (time, scroll, animation): one update per render.</summary>
    private void Schedule()
    {
        if (_scheduled) return;
        _scheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () => { _scheduled = false; Refresh(); });
    }

    private NoteVisual Acquire(NoteLook look, double half)
    {
        if (_free.TryGetValue(look, out var stack) && stack.Count > 0) return stack.Pop();
        var v = new NoteVisual { Look = look };
        var c = look.Color;
        switch (look.Kind)
        {
            case KindKick:   // an orange bar across the road with white ends
                v.Gem.Children.Add(Model(CachedBox(-half + 0.15, 0, -0.09, half - 0.15, 0.088, 0.09), Mat(c, 60)));
                v.Gem.Children.Add(Model(CachedBox(-half + 0.05, 0, -0.1, -half + 0.4, 0.092, 0.1), Mat(Color.FromRgb(235, 238, 245), 80)));
                v.Gem.Children.Add(Model(CachedBox(half - 0.4, 0, -0.1, half - 0.05, 0.092, 0.1), Mat(Color.FromRgb(235, 238, 245), 80)));
                v.Gem.Transform = KickLean;
                break;
            case KindCymbal:
            {
                var (top, side) = Cylinder(0.37, 0.035);
                v.Gem.Children.Add(Model(top, Face("top_cymbal_" + look.Sprite, Color.FromRgb(200, 204, 216))));
                v.Gem.Children.Add(Model(side, Mat(Color.FromRgb(150, 154, 170), 80)));
                v.Gem.Transform = CymbalLean;
                break;
            }
            case KindPad:
                v.Gem.Children.Add(Model(CachedBox(-0.42, 0, -0.14, 0.42, 0.12, 0.14), Mat(c, 70)));
                v.Gem.Children.Add(Model(CachedBox(-0.3, 0.12, -0.07, 0.3, 0.122, 0.07), Mat(Dark(c, 0.35), 20)));
                v.Gem.Transform = PadLean;
                break;
            default:
            {
                var (top, side) = Cylinder(GemR, GemH);
                v.Gem.Children.Add(Model(top, Face((look.Kind == KindHopo ? "top_hopo_" : "top_gem_") + look.Sprite, c)));
                v.Gem.Children.Add(Model(side, Mat(Dark(c, 0.55), 60)));
                v.Gem.Transform = GemLean;
                break;
            }
        }
        v.Group.Children.Add(v.Gem);
        v.Group.Transform = v.Move;
        return v;
    }

    private void Release(NoteVisual v)
    {
        _notes.Children.Remove(v.Group);
        if (!_free.TryGetValue(v.Look, out var stack)) _free[v.Look] = stack = new Stack<NoteVisual>();
        stack.Push(v);
    }

    private void Refresh(bool force = false)
    {
        var vm = ViewModel;
        if (vm is null || (!IsVisible && !force)) return;
        var track = vm.ActiveTrack;
        if (track is null)
        {
            _static.Children.Clear();
            _builtFor = null;
            ResetEffects();
            return;
        }
        int lanes = YargLaneControl.RoadLanes(track);
        if (!ReferenceEquals(_builtFor, track) || _builtLanes != lanes || !_static.Children.Contains(_notes)) BuildStatic(track, lanes);
        var inst = track.Instrument;
        bool drums = inst == InstrumentType.Drums;
        bool playing = IsPreview ? IsPlaying : vm.Playback?.IsPlaying ?? false;
        double now = vm.ScrollOffsetMs, cur = vm.CurrentTimeMs;
        double unitsPerMs = vm.PixelsPerSecond / 1000.0 / 90.0;             // 90 px of the 2D view = one world unit
        double half = lanes * LaneW / 2;
        double Z(double ms) => -(ms - now) * unitsPerMs;
        double tFar = now + AheadUnits / unitsPerMs, tNear = now - BehindUnits / unitsPerMs;
        var sp = track.PhrasesOf(PhraseKind.StarPower).ToList();
        _frame++;
        BeginEffects(track, playing, cur);

        // beat and bar lines: pooled unit boxes, stretched by a matrix
        int used = 0;
        foreach (var line in vm.Grid.Lines(Math.Max(0, tNear), tFar, 4))
        {
            if (!line.IsBeat && !line.IsBar) continue;
            double z = Z(line.Ms), w = line.IsBar ? 0.05 : 0.025;
            if (used == _linePool.Count) _linePool.Add(new GeometryModel3D(UnitBox, null) { Transform = new MatrixTransform3D() });
            var m = _linePool[used];
            var mat = Mat(line.IsBar ? Color.FromRgb(150, 160, 200) : Color.FromRgb(70, 78, 112), 0);
            if (!ReferenceEquals(m.Material, mat)) m.Material = mat;
            ((MatrixTransform3D)m.Transform).Matrix = new Matrix3D(2 * half, 0, 0, 0, 0, 0.002, 0, 0, 0, 0, 2 * w, 0, -half, 0.004, z - w, 1);
            if (used >= _lines.Children.Count) _lines.Children.Add(m);
            used++;
        }
        while (_lines.Children.Count > used) _lines.Children.RemoveAt(_lines.Children.Count - 1);

        // notes, and which fret buttons are lit
        Span<bool> lit = stackalloc bool[8];
        foreach (var n in track.Notes)
        {
            bool held = playing && !drums && n.IsSustain && n.StartMs <= cur && n.EndMs > cur;
            int litRoad = drums ? n.Lane - 1 : n.Lane;
            double age = playing ? HitAge(n.StartMs, cur) : -1;
            // while playing the button follows the song time, so each note of a fast run blinks on its own
            if ((held || (playing ? age is >= 0 and < ButtonMs : n.IsHit)) && litRoad >= 0 && litRoad < lit.Length) lit[litRoad] = true;
            if (age >= 0 || held)
            {
                int at = YargLaneControl.RoadIndex(inst, n.Lane, lanes);
                AddHit(at, at < 0 ? 0 : LaneX(at, lanes), HitColor(sp, n, inst), age, held, cur - n.StartMs, n.EndMs - cur);
            }
            if (n.EndMs < tNear || n.StartMs > tFar) continue;
            if (playing && !held && n.StartMs < cur - 5) continue;

            bool star = InStarPower(sp, n);
            int road = YargLaneControl.RoadIndex(inst, n.Lane, lanes);
            int kind = road < 0 ? KindKick : drums ? (n.Lane >= 2 && !n.IsTom ? KindCymbal : KindPad) : n.IsHopo ? KindHopo : KindGem;
            var look = new NoteLook(kind, YargLaneControl.SpriteColor(inst, n.Lane, star),
                                    star ? StarColor : YargLaneControl.LaneColor(inst, n.Lane));
            if (_visible.TryGetValue(n, out var v) && v.Look != look) { Release(v); _visible.Remove(n); v = null; }
            if (v is null)
            {
                v = Acquire(look, half);
                _visible[n] = v;
                _notes.Children.Add(v.Group);
            }
            v.Seen = _frame;

            double z = held ? 0 : Z(n.StartMs);
            double x = road < 0 ? 0 : LaneX(road, lanes);
            if (v.Move.OffsetX != x) v.Move.OffsetX = x;
            if (v.Move.OffsetZ != z) v.Move.OffsetZ = z;

            // the sustain: a strip from the gem (or the strikeline while held) to the end, inside the group
            bool showSustain = n.IsSustain && !drums && road >= 0;
            if (showSustain)
            {
                if (v.Sustain is null)
                {
                    v.SustainShape = new MatrixTransform3D();
                    v.Sustain = new GeometryModel3D(UnitBox, null) { Transform = v.SustainShape };
                }
                var c = look.Color;
                if (v.Sustain.Material is null || v.SustainLit != held)
                {
                    var mat = Mat(Dark(c, 0.6), 30, held ? c : Dark(c, 0.45));
                    v.Sustain.Material = mat;
                    v.Sustain.BackMaterial = mat;
                    v.SustainLit = held;
                }
                double z1 = Math.Max(Z(n.EndMs), -AheadUnits) - z;             // local: the group sits at z
                var shape = new Matrix3D(0.18, 0, 0, 0, 0, 0.04, 0, 0, 0, 0, Math.Max(0.001, -z1), 0, -0.09, 0.01, z1, 1);
                if (v.SustainShape!.Matrix != shape) v.SustainShape.Matrix = shape;
                if (!v.SustainShown) { v.Group.Children.Insert(0, v.Sustain); v.SustainShown = true; }
            }
            else if (v.SustainShown) { v.Group.Children.Remove(v.Sustain!); v.SustainShown = false; }

            bool showGem = !(held && n.StartMs < cur - 5);
            if (showGem != v.GemShown)
            {
                if (showGem) v.Group.Children.Add(v.Gem); else v.Group.Children.Remove(v.Gem);
                v.GemShown = showGem;
            }
        }
        ShowEffects(half);

        // notes that left the screen go back to the pool
        List<InstrumentNote>? gone = null;
        foreach (var (note, v) in _visible)
            if (v.Seen != _frame) (gone ??= []).Add(note);
        if (gone is not null)
            foreach (var note in gone) { Release(_visible[note]); _visible.Remove(note); }

        // fret buttons light up while their lane is hit or held
        for (int road = 0; road < _fretModels.Count && road < _fretLit.Length; road++)
        {
            if (_fretLit[road] == lit[road]) continue;
            _fretLit[road] = lit[road];
            var (top, side, c, sprite) = _fretModels[road];
            var faceMat = Face(sprite, c, lit[road]);
            top.Material = faceMat; top.BackMaterial = faceMat;
            var sideMat = Mat(Dark(c, 0.5), 40, lit[road] ? c : null);
            side.Material = sideMat; side.BackMaterial = sideMat;
        }
        if (IsPreview) { _time.Text = ""; return; }
        _time.Text = L.X("{0}  {1}  ·  vista 3D · clic: editar en 2D · F7", MidiLyricEditor.Services.MidiLyricService.FormatMs(vm.CurrentTimeMs), vm.Grid.Label(vm.CurrentTimeMs));
    }
}
