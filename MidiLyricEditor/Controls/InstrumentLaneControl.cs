using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor.Controls;

/// <summary>
/// DAW-style timeline for the Instrument Editor: time on X, one row per lane.
///
/// Layout:
///   [RulerHeight]     bar/beat ruler (click = scrub, Shift+drag = loop region)
///   [LaneStripWidth]  lane labels | content (tempo grid + notes)
///
/// Input:
///   Click empty          → add note (drag right to extend)
///   Click note           → select / move (edges resize); Ctrl+click toggles selection
///   Shift+drag empty     → rubber-band selection
///   Right-click note     → delete
///   Wheel / Shift+Wheel  → scroll time / scroll lanes ; Ctrl+Wheel → zoom at cursor
/// </summary>
public sealed class InstrumentLaneControl : FrameworkElement
{
    private const double RulerHeight    = 22.0;
    private const double LaneStripWidth = 76.0;
    private const double MinNoteMs      = 20.0;
    private const double EdgeHitZone    = 6.0;
    private const double ClickTolerance = 4.0;

    // ── Frozen resources ──────────────────────────────────────────────
    private static readonly Brush BgBrush        = FB(Color.FromRgb(19, 19, 18));
    private static readonly Brush LaneEvenBrush  = FB(Color.FromRgb(29, 29, 27));
    private static readonly Brush LaneOddBrush   = FB(Color.FromRgb(25, 25, 23));
    private static readonly Brush LaneStripBrush = FB(Color.FromRgb(34, 33, 31));
    private static readonly Brush RulerBgBrush   = FB(Color.FromRgb(27, 27, 25));
    private static readonly Brush LabelBrush     = FB(Color.FromRgb(157, 154, 146));
    private static readonly Brush RulerLabelBrush = FB(Color.FromRgb(168, 165, 156));
    private static readonly Brush PlayheadBrush  = FB(Color.FromRgb(255, 90, 60));
    private static readonly Brush LoopActiveBrush   = FB(Color.FromArgb(35, 255, 200, 50));
    private static readonly Brush LoopInactiveBrush = FB(Color.FromArgb(18, 200, 200, 100));
    private static readonly Brush LoopRulerActive   = FB(Color.FromArgb(90, 255, 200, 50));
    private static readonly Brush LoopRulerInactive = FB(Color.FromArgb(45, 200, 200, 100));
    private static readonly Brush RubberBrush    = FB(Color.FromArgb(40, 90, 150, 255));
    private static readonly Brush HopoBrush      = FB(Colors.White);

    private static readonly Pen LaneBorderPen = FP(new Pen(new SolidColorBrush(Color.FromArgb(50, 102, 100, 95)), 1));
    private static readonly Pen SubGridPen    = FP(new Pen(new SolidColorBrush(Color.FromArgb(22, 113, 110, 105)), 1));
    private static readonly Pen BeatPen       = FP(new Pen(new SolidColorBrush(Color.FromArgb(60, 147, 144, 137)), 1));
    private static readonly Pen BarPen        = FP(new Pen(new SolidColorBrush(Color.FromArgb(120, 192, 189, 179)), 1));
    private static readonly Pen StripSepPen   = FP(new Pen(new SolidColorBrush(Color.FromArgb(110, 87, 85, 81)), 1.5));
    private static readonly Pen PlayheadPen   = FP(new Pen(new SolidColorBrush(Color.FromRgb(255, 90, 60)), 2));
    private static readonly Pen NoteBodyPen   = FP(new Pen(new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)), 1));
    private static readonly Pen NoteSelPen    = FP(new Pen(Brushes.White, 1.5));
    private static readonly Pen RubberPen     = FP(new Pen(new SolidColorBrush(Color.FromArgb(180, 120, 170, 255)), 1));
    private static readonly Typeface LabelType = new("Bahnschrift, Segoe UI");

    private static readonly Dictionary<(InstrumentType, int), (Brush Fill, Brush Sel)> LaneBrushes = [];

    private static (Brush Fill, Brush Sel) GetLaneBrushes(InstrumentType inst, int lane)
    {
        var key = (inst, lane);
        if (!LaneBrushes.TryGetValue(key, out var pair))
        {
            var colors = InstrumentMeta.YargLaneColors(inst);
            var c = colors[Math.Min(lane, colors.Length - 1)];
            var sel = Color.FromRgb((byte)Math.Min(255, c.R + 70), (byte)Math.Min(255, c.G + 70), (byte)Math.Min(255, c.B + 70));
            pair = (FB(c), FB(sel));
            LaneBrushes[key] = pair;
        }
        return pair;
    }

    private static Brush FB(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Pen   FP(Pen p)   { p.Freeze(); return p; }

    // ── ViewModel DP ──────────────────────────────────────────────────

    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(InstrumentEditorViewModel), typeof(InstrumentLaneControl),
            new FrameworkPropertyMetadata(null, OnViewModelChanged));

    public InstrumentEditorViewModel? ViewModel
    {
        get => (InstrumentEditorViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (InstrumentLaneControl)d;
        if (e.OldValue is InstrumentEditorViewModel old)
        {
            old.PropertyChanged -= ctrl.OnVmPropChanged;
            foreach (var t in old.Tracks) ctrl.UnsubscribeTrack(t);
        }
        if (e.NewValue is InstrumentEditorViewModel nvm)
        {
            nvm.PropertyChanged += ctrl.OnVmPropChanged;
            foreach (var t in nvm.Tracks) ctrl.SubscribeTrack(t);
            ctrl.PushViewportSize(nvm);
        }
        ctrl.InvalidateVisual();
    }

    private void PushViewportSize(InstrumentEditorViewModel vm)
    {
        vm.ViewportWidthPx = Math.Max(0, ActualWidth - LaneStripWidth);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (ViewModel is { } vm && vm.IsTimelineView) PushViewportSize(vm);
    }

    private void SubscribeTrack(InstrumentTrack t)
    {
        t.PropertyChanged += OnTrackPropChanged;
        foreach (var coll in t.NotesByDifficulty.Values)
        {
            coll.CollectionChanged += OnNotesChanged;
            foreach (var n in coll) n.PropertyChanged += OnNotePropChanged;
        }
    }

    private void UnsubscribeTrack(InstrumentTrack t)
    {
        t.PropertyChanged -= OnTrackPropChanged;
        foreach (var coll in t.NotesByDifficulty.Values)
        {
            coll.CollectionChanged -= OnNotesChanged;
            foreach (var n in coll) n.PropertyChanged -= OnNotePropChanged;
        }
    }

    private void OnVmPropChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(InstrumentEditorViewModel.View) && ViewModel is { } vm && vm.IsTimelineView)
            PushViewportSize(vm);
        InvalidateVisual();
    }
    private void OnTrackPropChanged(object? s, PropertyChangedEventArgs e) => InvalidateVisual();
    private void OnNotePropChanged(object? s, PropertyChangedEventArgs e)  => InvalidateVisual();

    private void OnNotesChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null) foreach (InstrumentNote n in e.OldItems) n.PropertyChanged -= OnNotePropChanged;
        if (e.NewItems != null) foreach (InstrumentNote n in e.NewItems) n.PropertyChanged += OnNotePropChanged;
        InvalidateVisual();
    }

    public InstrumentLaneControl()
    {
        Focusable    = true;
        ClipToBounds = true;
    }

    // ── Rendering ─────────────────────────────────────────────────────

    private static readonly Brush StarPowerBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xD0, 0x40)));
    private static readonly Brush SoloBrush      = Frozen(new SolidColorBrush(Color.FromArgb(0x30, 0x40, 0xA0, 0xFF)));
    private static readonly Brush FillBrush      = Frozen(new SolidColorBrush(Color.FromArgb(0x48, 0x40, 0xE0, 0x80)));
    private static readonly Brush PhraseTextBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xF0, 0xA0)));
    private static readonly Brush SectionTextBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xE0, 0xB8, 0xD8, 0xFF)));
    private static readonly Pen SectionPen = FP(new Pen(new SolidColorBrush(Color.FromArgb(0xB0, 0x90, 0xB8, 0xFF)), 1));

    /// <summary>Each kind of part gets its own tint, so the shape of the song can be read at a glance.</summary>
    private static Brush SectionBrush(string kind) => kind switch
    {
        "chorus" => Frozen(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0x90, 0x50))),
        "prechorus" => Frozen(new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xD0, 0x60))),
        "verse" => Frozen(new SolidColorBrush(Color.FromArgb(0x18, 0x70, 0xB0, 0xFF))),
        "solo" => Frozen(new SolidColorBrush(Color.FromArgb(0x22, 0xC0, 0x70, 0xFF))),
        "bridge" => Frozen(new SolidColorBrush(Color.FromArgb(0x16, 0x60, 0xE0, 0xC0))),
        "intro" or "outro" => Frozen(new SolidColorBrush(Color.FromArgb(0x14, 0xA0, 0xA0, 0xA0))),
        _ => Frozen(new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF))),
    };
    private static Brush Frozen(Brush b) { b.Freeze(); return b; }

    /// <summary>The parts of the song: a tinted band behind the notes and the name on the ruler.</summary>
    private static void DrawSections(DrawingContext dc, InstrumentEditorViewModel vm, double w, double h,
                                     double pxMs, double scrMs, double dpi)
    {
        var sections = vm.Sections;
        if (sections.Count == 0) return;
        for (int i = 0; i < sections.Count; i++)
        {
            double startMs = sections[i].StartMs;
            double endMs = i + 1 < sections.Count ? sections[i + 1].StartMs
                                                  : Math.Max(startMs + 1000, vm.TotalDurationMs);
            double x1 = LaneStripWidth + (startMs - scrMs) * pxMs;
            double x2 = LaneStripWidth + (endMs - scrMs) * pxMs;
            if (x2 < LaneStripWidth || x1 > w) continue;
            double cx1 = Math.Max(LaneStripWidth, x1), cx2 = Math.Min(w, x2);
            if (cx2 > cx1)
                dc.DrawRectangle(SectionBrush(sections[i].Kind), null, new Rect(cx1, RulerHeight, cx2 - cx1, h - RulerHeight));
            if (x1 >= LaneStripWidth && x1 <= w)
                dc.DrawLine(SectionPen, new Point(x1, 0), new Point(x1, h));
            var ft = new FormattedText(sections[i].Name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                LabelType, 10, SectionTextBrush, dpi);
            double tx = Math.Max(LaneStripWidth + 3, x1 + 3);
            if (tx + ft.Width < Math.Min(w, cx2 + 40) && tx + ft.Width < w)
                dc.DrawText(ft, new Point(tx, RulerHeight - ft.Height - 1));
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        var vm = ViewModel;
        if (vm is null) return;

        double dpi   = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double pxMs  = vm.PixelsPerSecond / 1000.0;
        double lh    = vm.LaneHeight;
        double scrMs = vm.ScrollOffsetMs;
        double cw    = Math.Max(0, w - LaneStripWidth);
        if (cw == 0) return;
        double rightMs = scrMs + cw / pxMs;

        var visibleTracks = vm.VisibleTracks().ToList();
        int totalLanes = vm.ActiveTrack?.LaneCount ?? 5;
        if (vm.ShowAllTracks && visibleTracks.Count > 0)
            totalLanes = Math.Max(totalLanes, visibleTracks.Max(t => t.LaneCount));

        // 1. Lane rows
        for (int lane = 0; lane < totalLanes; lane++)
        {
            double y = RulerHeight + lane * lh;
            if (y > h) break;
            dc.DrawRectangle(lane % 2 == 0 ? LaneEvenBrush : LaneOddBrush, null, new Rect(LaneStripWidth, y, cw, lh));
            dc.DrawLine(LaneBorderPen, new Point(LaneStripWidth, y + lh), new Point(w, y + lh));
        }

        // 2. Tempo grid (sub-divisions only when they are ≥ 6 px apart)
        {
            int div = vm.SnapToGrid ? vm.SnapDivision : 16;
            double subPx = vm.Grid.MsPerQuarterAt(scrMs) * (4.0 / div) * pxMs;
            int drawDiv = subPx >= 6 ? div : 4;
            foreach (var line in vm.Grid.Lines(scrMs, rightMs, drawDiv))
            {
                double x = LaneStripWidth + (line.Ms - scrMs) * pxMs;
                var pen = line.IsBar ? BarPen : line.IsBeat ? BeatPen : SubGridPen;
                dc.DrawLine(pen, new Point(x, RulerHeight), new Point(x, h));
            }
        }

        // 3. Loop region
        if (vm.LoopEndMs > vm.LoopStartMs)
        {
            double x1 = Math.Max(LaneStripWidth, LaneStripWidth + (vm.LoopStartMs - scrMs) * pxMs);
            double x2 = Math.Min(w, LaneStripWidth + (vm.LoopEndMs - scrMs) * pxMs);
            if (x2 > x1)
                dc.DrawRectangle(vm.IsLoopEnabled ? LoopActiveBrush : LoopInactiveBrush, null,
                    new Rect(x1, RulerHeight, x2 - x1, h - RulerHeight));
        }

        // 3b. Star power / solo / fill bands of the active track
        if (vm.ActiveTrack is { } at)
            foreach (var p in at.Phrases)
            {
                double x1 = Math.Max(LaneStripWidth, LaneStripWidth + (p.StartMs - scrMs) * pxMs);
                double x2 = Math.Min(w, LaneStripWidth + (p.EndMs - scrMs) * pxMs);
                if (x2 <= x1) continue;
                var brush = p.Kind switch { PhraseKind.StarPower => StarPowerBrush, PhraseKind.Solo => SoloBrush, _ => FillBrush };
                dc.DrawRectangle(brush, null, new Rect(x1, RulerHeight, x2 - x1, h - RulerHeight));
                var label = p.Kind switch { PhraseKind.StarPower => "★ Star Power", PhraseKind.Solo => "Solo", _ => "Fill" };
                if (x2 - x1 > 40)
                {
                    var ft = new FormattedText(label, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                        new Typeface("Bahnschrift, Segoe UI"), 10, PhraseTextBrush, dpi);
                    dc.DrawText(ft, new Point(x1 + 4, RulerHeight + 2));
                }
            }

        // 4. Notes
        foreach (var track in visibleTracks)
        {
            bool dim = vm.ShowAllTracks && !track.IsActive;
            if (dim) dc.PushOpacity(0.4);
            foreach (var note in track.Notes)
            {
                if (note.Lane >= totalLanes) continue;
                var r = NoteRect(note, pxMs, lh, scrMs);
                if (r.Right < LaneStripWidth || r.Left > w) continue;
                double cx = Math.Max(r.X, LaneStripWidth), cr = Math.Min(r.Right, w);
                var vis = new Rect(cx, r.Y, Math.Max(0, cr - cx), r.Height);
                if (vis.Width <= 0) continue;

                var (fill, sel) = GetLaneBrushes(track.Instrument, note.Lane);
                if (note.IsGhost) dc.PushOpacity(0.45);
                dc.DrawRoundedRectangle(note.IsSelected ? sel : fill, note.IsSelected ? NoteSelPen : NoteBodyPen, vis, 3, 3);
                if (note.IsHopo && vis.Width >= 10)
                    dc.DrawEllipse(HopoBrush, null, new Point(vis.Right - 6, vis.Top + 6), 3, 3);
                if (note.IsGhost) dc.Pop();
            }
            if (dim) dc.Pop();
        }

        // 5. Rubber band
        if (_drag == DragMode.Rubber)
        {
            var rr = new Rect(_dragStart, _rubberEnd);
            dc.DrawRectangle(RubberBrush, RubberPen, rr);
        }

        // 6. Playhead
        {
            double px = LaneStripWidth + (vm.CurrentTimeMs - scrMs) * pxMs;
            if (px >= LaneStripWidth && px < w)
                dc.DrawLine(PlayheadPen, new Point(px, 0), new Point(px, h));
        }

        // 7. Lane label strip
        dc.DrawRectangle(LaneStripBrush, null, new Rect(0, RulerHeight, LaneStripWidth, h - RulerHeight));
        var labelTrack = vm.ActiveTrack;
        for (int lane = 0; lane < totalLanes; lane++)
        {
            double y = RulerHeight + lane * lh;
            if (y > h) break;
            string label = labelTrack != null && lane < labelTrack.LaneCount ? labelTrack.LaneNames[lane] : L.F($"Carril {lane + 1}");
            var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelType,
                Math.Min(lh * 0.45, 11), LabelBrush, dpi) { MaxTextWidth = LaneStripWidth - 22, Trimming = TextTrimming.CharacterEllipsis };
            if (labelTrack != null && lane < labelTrack.LaneCount)
            {
                var (fill, _) = GetLaneBrushes(labelTrack.Instrument, lane);
                dc.DrawEllipse(fill, null, new Point(9, y + lh / 2), 4, 4);
            }
            dc.DrawText(ft, new Point(18, y + (lh - ft.Height) / 2));
            dc.DrawLine(LaneBorderPen, new Point(0, y + lh), new Point(LaneStripWidth, y + lh));
        }
        dc.DrawLine(StripSepPen, new Point(LaneStripWidth, RulerHeight), new Point(LaneStripWidth, h));

        // 8. Ruler
        dc.DrawRectangle(RulerBgBrush, null, new Rect(0, 0, w, RulerHeight));
        DrawSections(dc, vm, w, h, pxMs, scrMs, dpi);
        if (vm.LoopEndMs > vm.LoopStartMs)
        {
            double x1 = Math.Max(LaneStripWidth, LaneStripWidth + (vm.LoopStartMs - scrMs) * pxMs);
            double x2 = Math.Min(w, LaneStripWidth + (vm.LoopEndMs - scrMs) * pxMs);
            if (x2 > x1)
                dc.DrawRectangle(vm.IsLoopEnabled ? LoopRulerActive : LoopRulerInactive, null, new Rect(x1, 0, x2 - x1, RulerHeight));
        }
        {
            double barPx = vm.Grid.MsPerQuarterAt(scrMs) * 4 * pxMs;
            int labelEvery = barPx >= 48 ? 1 : barPx >= 24 ? 2 : barPx >= 12 ? 4 : 8;
            foreach (var line in vm.Grid.Lines(scrMs, rightMs, 4))
            {
                double x = LaneStripWidth + (line.Ms - scrMs) * pxMs;
                if (line.IsBar)
                {
                    dc.DrawLine(BarPen, new Point(x, RulerHeight - 9), new Point(x, RulerHeight));
                    if (line.BarNumber % labelEvery == 0 || line.BarNumber == 1)
                    {
                        var ft = new FormattedText(line.BarNumber.ToString(), CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight, LabelType, 10, RulerLabelBrush, dpi);
                        if (x + 3 + ft.Width < w) dc.DrawText(ft, new Point(x + 3, 1));
                    }
                }
                else if (line.IsBeat && barPx >= 40)
                {
                    dc.DrawLine(BeatPen, new Point(x, RulerHeight - 4), new Point(x, RulerHeight));
                }
            }
            // Time label at the right
            var tf = new FormattedText(MidiLyricService.FormatMs(vm.CurrentTimeMs) + "  " + vm.Grid.Label(vm.CurrentTimeMs),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelType, 10, PlayheadBrush, dpi);
            dc.DrawRectangle(RulerBgBrush, null, new Rect(w - tf.Width - 10, 0, tf.Width + 10, RulerHeight));
            dc.DrawText(tf, new Point(w - tf.Width - 5, 3));

            // Playhead marker
            double phx = LaneStripWidth + (vm.CurrentTimeMs - scrMs) * pxMs;
            if (phx >= LaneStripWidth && phx < w)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(new Point(phx - 5, 0), true, true);
                    ctx.LineTo(new Point(phx + 5, 0), true, false);
                    ctx.LineTo(new Point(phx, RulerHeight - 1), true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(PlayheadBrush, null, geo);
            }
        }
        dc.DrawRectangle(LaneStripBrush, null, new Rect(0, 0, LaneStripWidth, RulerHeight));
        dc.DrawLine(StripSepPen, new Point(LaneStripWidth, RulerHeight), new Point(w, RulerHeight));
    }

    // ── Coordinates ───────────────────────────────────────────────────

    private double TimeAt(double x)
    {
        var vm = ViewModel; if (vm == null) return 0;
        return vm.ScrollOffsetMs + (x - LaneStripWidth) / (vm.PixelsPerSecond / 1000.0);
    }

    private int LaneAt(double y)
    {
        var vm = ViewModel; if (vm == null) return 0;
        return Math.Max(0, (int)((y - RulerHeight) / vm.LaneHeight));
    }

    private static Rect NoteRect(InstrumentNote note, double pxMs, double lh, double scrollMs)
    {
        double x = LaneStripWidth + (note.StartMs - scrollMs) * pxMs;
        double y = RulerHeight + note.Lane * lh;
        double w = Math.Max(6, note.DurationMs * pxMs);
        return new Rect(x, y + 3, w, Math.Max(4, lh - 6));
    }

    // ── Interaction ───────────────────────────────────────────────────

    private enum DragMode { None, AddNote, MoveNote, ResizeLeft, ResizeRight, Scrub, SetLoop, Rubber }
    private enum HitPart  { None, Body, LeftEdge, RightEdge }

    private DragMode         _drag = DragMode.None;
    private InstrumentNote?  _dragNote;
    private InstrumentTrack? _dragTrack;
    private Point            _dragStart;
    private Point            _rubberEnd;
    private double           _origStartMs, _origDurMs, _loopAnchorMs;
    private int              _origLane;
    private bool             _moved;
    private List<(InstrumentNote n, double start, int lane)> _moveGroup = [];

    private (InstrumentNote? note, InstrumentTrack? track, HitPart part) HitTest(Point pt)
    {
        var vm = ViewModel; if (vm == null) return default;
        double pxMs = vm.PixelsPerSecond / 1000.0;
        foreach (var track in vm.VisibleTracks().Reverse())
        {
            for (int i = track.Notes.Count - 1; i >= 0; i--)
            {
                var n = track.Notes[i];
                var r = NoteRect(n, pxMs, vm.LaneHeight, vm.ScrollOffsetMs);
                if (!r.Contains(pt)) continue;
                if (r.Width > 14 && pt.X <= r.Left + EdgeHitZone)  return (n, track, HitPart.LeftEdge);
                if (r.Width > 14 && pt.X >= r.Right - EdgeHitZone) return (n, track, HitPart.RightEdge);
                return (n, track, HitPart.Body);
            }
        }
        return default;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var pt = e.GetPosition(this);
        var vm = ViewModel; if (vm == null) return;
        if (pt.X < LaneStripWidth) return;
        _dragStart = pt; _moved = false;

        if (pt.Y < RulerHeight)
        {
            double t = Math.Max(0, TimeAt(pt.X));
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                _loopAnchorMs = t; vm.LoopStartMs = t; vm.LoopEndMs = t; _drag = DragMode.SetLoop;
            }
            else
            {
                vm.BeginScrub(); vm.Seek(vm.SnapTime(t)); _drag = DragMode.Scrub;
            }
            CaptureMouse(); e.Handled = true; return;
        }

        var (note, track, part) = HitTest(pt);
        bool ctrl  = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (note == null)
        {
            if (shift) { _drag = DragMode.Rubber; _rubberEnd = pt; CaptureMouse(); InvalidateVisual(); e.Handled = true; return; }
            if (vm.ActiveTrack == null) return;
            if (!ctrl) vm.ClearSelection();

            vm.PushUndo();
            double startMs = Math.Max(0, vm.SnapTime(TimeAt(pt.X)));
            var added = vm.CreateNote(startMs, LaneAt(pt.Y), vm.DefaultNoteLengthMs(startMs));
            if (added == null) return;
            _drag = DragMode.AddNote; _dragNote = added; _dragTrack = vm.ActiveTrack;
            _origStartMs = added.StartMs; _origDurMs = added.DurationMs;
        }
        else
        {
            if (ctrl) { note.IsSelected = !note.IsSelected; vm.RaiseSelectionCommands(); InvalidateVisual(); e.Handled = true; return; }
            if (!note.IsSelected) { vm.ClearSelection(); note.IsSelected = true; vm.RaiseSelectionCommands(); }
            if (track != null && track != vm.ActiveTrack) vm.ActiveTrack = track;

            vm.PushUndo();
            _drag = part switch
            {
                HitPart.LeftEdge  => DragMode.ResizeLeft,
                HitPart.RightEdge => DragMode.ResizeRight,
                _                 => DragMode.MoveNote,
            };
            _dragNote = note; _dragTrack = track;
            _origStartMs = note.StartMs; _origDurMs = note.DurationMs; _origLane = note.Lane;
            _moveGroup = vm.Tracks.SelectMany(t => t.Notes).Where(n => n.IsSelected).Select(n => (n, n.StartMs, n.Lane)).ToList();
        }

        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pt = e.GetPosition(this);
        var vm = ViewModel;
        if (vm == null || _drag == DragMode.None) { UpdateCursor(pt); return; }
        if ((pt - _dragStart).Length > ClickTolerance) _moved = true;

        switch (_drag)
        {
            case DragMode.Scrub:
                vm.Seek(vm.SnapTime(Math.Max(0, TimeAt(pt.X))));
                break;

            case DragMode.SetLoop:
            {
                double t = vm.SnapTime(Math.Max(0, TimeAt(pt.X)));
                vm.LoopStartMs = Math.Min(t, _loopAnchorMs);
                vm.LoopEndMs   = Math.Max(t, _loopAnchorMs);
                break;
            }

            case DragMode.Rubber:
                _rubberEnd = pt;
                InvalidateVisual();
                break;

            case DragMode.AddNote when _dragNote != null:
            {
                double end = Math.Max(_origStartMs + MinNoteMs, vm.SnapTime(TimeAt(pt.X)));
                _dragNote.DurationMs = end - _dragNote.StartMs;
                break;
            }

            case DragMode.ResizeRight when _dragNote != null:
            {
                double end = Math.Max(_dragNote.StartMs + MinNoteMs, vm.SnapTime(TimeAt(pt.X)));
                _dragNote.DurationMs = end - _dragNote.StartMs;
                break;
            }

            case DragMode.ResizeLeft when _dragNote != null:
            {
                double fixedEnd = _origStartMs + _origDurMs;
                double s = Math.Clamp(vm.SnapTime(TimeAt(pt.X)), 0, fixedEnd - MinNoteMs);
                _dragNote.StartMs = s; _dragNote.DurationMs = fixedEnd - s;
                break;
            }

            case DragMode.MoveNote when _dragNote != null:
            {
                double dtMs = vm.SnapTime(_origStartMs + TimeAt(pt.X) - TimeAt(_dragStart.X)) - _origStartMs;
                int dl = LaneAt(pt.Y) - LaneAt(_dragStart.Y);
                int maxLane = (_dragTrack?.LaneCount ?? 5) - 1;
                double minStart = _moveGroup.Min(g => g.start);
                if (minStart + dtMs < 0) dtMs = -minStart;
                if (_moveGroup.Any(g => g.lane + dl < 0 || g.lane + dl > maxLane)) dl = 0;
                foreach (var (n, start, lane) in _moveGroup)
                {
                    n.StartMs = start + dtMs;
                    n.Lane = lane + dl;
                }
                break;
            }
        }
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var vm = ViewModel;
        if (vm != null)
        {
            if (_drag == DragMode.Scrub) vm.EndScrub();
            if (_drag == DragMode.Rubber)
            {
                var rr = new Rect(_dragStart, _rubberEnd);
                double pxMs = vm.PixelsPerSecond / 1000.0;
                foreach (var track in vm.VisibleTracks())
                    foreach (var n in track.Notes)
                        if (rr.IntersectsWith(NoteRect(n, pxMs, vm.LaneHeight, vm.ScrollOffsetMs))) n.IsSelected = true;
                vm.RaiseSelectionCommands();
            }
            if (_drag is DragMode.MoveNote or DragMode.ResizeLeft or DragMode.ResizeRight && !_moved)
                vm.DiscardUndoIfUnchanged();   // plain click on a note: nothing changed
        }
        _drag = DragMode.None; _dragNote = null; _dragTrack = null; _moveGroup = [];
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(this);
        var vm = ViewModel; if (vm == null || pt.X < LaneStripWidth || pt.Y < RulerHeight) return;
        var (note, track, _) = HitTest(pt);
        if (note != null && track != null)
        {
            vm.PushUndo();
            track.Notes.Remove(note);
        }
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var vm = ViewModel; if (vm == null) return;
        double d = e.Delta;
        var pt = e.GetPosition(this);

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double pxMs = vm.PixelsPerSecond / 1000.0;
            double timeAtMouse = vm.ScrollOffsetMs + (pt.X - LaneStripWidth) / pxMs;
            vm.PixelsPerSecond *= d > 0 ? 1.15 : 1.0 / 1.15;
            double newPxMs = vm.PixelsPerSecond / 1000.0;
            vm.ScrollOffsetMs = Math.Max(0, timeAtMouse - (pt.X - LaneStripWidth) / newPxMs);
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            vm.LaneHeight += d > 0 ? 2 : -2;
        }
        else
        {
            double viewMs = Math.Max(0, ActualWidth - LaneStripWidth) / (vm.PixelsPerSecond / 1000.0);
            vm.ScrollOffsetMs = Math.Max(0, vm.ScrollOffsetMs - d / 120.0 * viewMs * 0.15);
        }
        InvalidateVisual();
        e.Handled = true;
    }

    private void UpdateCursor(Point pt)
    {
        if (pt.X < LaneStripWidth) { Cursor = Cursors.Arrow; return; }
        if (pt.Y < RulerHeight)
        {
            Cursor = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? Cursors.SizeWE : Cursors.IBeam;
            return;
        }
        var (note, _, part) = HitTest(pt);
        Cursor = (note, part) switch
        {
            (null, _)                                   => Cursors.Cross,
            (_, HitPart.LeftEdge or HitPart.RightEdge) => Cursors.SizeWE,
            _                                           => Cursors.SizeAll,
        };
    }

    protected override void OnMouseLeave(MouseEventArgs e) => Cursor = Cursors.Arrow;
}
