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
/// Piano-roll editor rendered with DrawingContext.
///
/// Layout: [RulerHeight] bar/beat ruler · [PianoStripWidth] keys | content (grid + notes).
///
/// Input:
///   Ruler click / drag        = scrub;  Shift+drag = loop region
///   Click empty               = add note (drag right = length); Shift+drag = box select
///   Click note                = select / move (edges resize); Ctrl+click toggles selection
///   Double-click note         = edit lyric
///   Right-click note          = delete
///   Wheel / Shift+Wheel       = scroll time / scroll pitch; Ctrl+Wheel = zoom time; Ctrl+Shift+Wheel = zoom pitch
/// Keyboard shortcuts live in the window.
/// </summary>
public sealed class PianoRollControl : FrameworkElement
{
    private const double RulerHeight     = 34.0;   // whole header: ruler + phrase strip
    private const double PhraseStripH    = 12.0;   // the phrase strip, at the bottom of the header
    private const double RulerTop        = RulerHeight - PhraseStripH;   // the ruler proper
    private const double PianoStripWidth = 64.0;
    private const int    TopMidiPitch    = 108;
    private const int    BotMidiPitch    = 21;
    private const double EdgeHitZone     = 6.0;
    private const double MinNoteMs       = 30.0;
    private const double ClickTolerance  = 4.0;

    // ── Frozen resources ──────────────────────────────────────────────
    private static readonly Brush BgBrush         = FB(Color.FromRgb(19, 19, 18));
    private static readonly Brush WhiteRowBrush   = FB(Color.FromRgb(31, 31, 29));
    private static readonly Brush BlackRowBrush   = FB(Color.FromRgb(25, 25, 23));
    private static readonly Brush RangeRowBrush   = FB(Color.FromArgb(18, 80, 160, 255));
    private static readonly Brush PianoBgBrush    = FB(Color.FromRgb(34, 33, 31));
    private static readonly Brush WhiteKeyBrush   = FB(Color.FromRgb(222, 222, 212));
    private static readonly Brush BlackKeyBrush   = FB(Color.FromRgb(29, 29, 27));
    private static readonly Brush PianoLabelBrush = FB(Color.FromRgb(111, 109, 103));
    private static readonly Brush RulerBgBrush    = FB(Color.FromRgb(27, 27, 25));
    private static readonly Brush RulerLabelBrush = FB(Color.FromRgb(168, 165, 156));
    private static readonly Brush PlayheadBrush   = FB(Color.FromRgb(255, 90, 60));
    private static readonly Pen   GuidePen        = FP(new Pen(FB(Color.FromArgb(200, 120, 220, 255)), 1.0) { DashStyle = new DashStyle([4, 3], 0) });
    private const double EdgeZonePx = 28.0;     // dragging this close to an edge scrolls the view
    private const double MagnetPx   = 8.0;      // snap to another voice's note within this many pixels
    private static readonly Brush LoopActiveBrush       = FB(Color.FromArgb(35, 255, 200, 50));
    private static readonly Brush LoopInactiveBrush     = FB(Color.FromArgb(20, 200, 200, 100));
    private static readonly Brush LoopRulerActiveBrush  = FB(Color.FromArgb(90, 255, 200, 50));
    private static readonly Brush LoopRulerInactiveBrush= FB(Color.FromArgb(45, 200, 200, 100));
    private static readonly Brush RubberBrush     = FB(Color.FromArgb(40, 90, 150, 255));
    private static readonly Brush GhostFill       = FB(Color.FromArgb(55, 216, 212, 202));
    private static readonly Pen   GhostPen        = FP(new Pen(new SolidColorBrush(Color.FromArgb(120, 206, 202, 191)), 1));
    private static readonly Pen   PitchLeadPen    = FP(new Pen(new SolidColorBrush(Color.FromArgb(200, 120, 225, 255)), 2));
    private static readonly Pen   PitchBackPen    = FP(new Pen(new SolidColorBrush(Color.FromArgb(180, 255, 185, 90)), 2));
    private static readonly Brush PhraseBandBrush = FB(Color.FromArgb(70, 120, 200, 255));
    private static readonly Pen   PhraseEdgePen   = FP(new Pen(new SolidColorBrush(Color.FromArgb(190, 160, 215, 255)), 1.5));
    private static readonly Brush PhraseStripBrush= FB(Color.FromRgb(23, 23, 21));
    private static readonly Brush PhraseOtherBrush= FB(Color.FromArgb(90, 173, 170, 161));

    private static readonly Pen SubGridPen  = FP(new Pen(new SolidColorBrush(Color.FromArgb(22, 113, 110, 105)), 1));
    private static readonly Pen BeatPen     = FP(new Pen(new SolidColorBrush(Color.FromArgb(60, 147, 144, 137)), 1));
    private static readonly Pen BarPen      = FP(new Pen(new SolidColorBrush(Color.FromArgb(120, 192, 189, 179)), 1));
    private static readonly Pen RowPen      = FP(new Pen(new SolidColorBrush(Color.FromArgb(30, 111, 109, 104)), 1));
    private static readonly Pen OctavePen   = FP(new Pen(new SolidColorBrush(Color.FromArgb(90, 168, 165, 156)), 1));
    private static readonly Pen PianoSepPen = FP(new Pen(new SolidColorBrush(Color.FromArgb(60, 67, 65, 62)), 0.5));
    private static readonly Pen StripSepPen = FP(new Pen(new SolidColorBrush(Color.FromArgb(120, 91, 89, 85)), 1.5));
    private static readonly Pen PlayheadPen = FP(new Pen(new SolidColorBrush(Color.FromRgb(255, 90, 60)), 2));
    private static readonly Pen NoteBodyPen = FP(new Pen(new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)), 1));
    private static readonly Pen NoteSelPen  = FP(new Pen(Brushes.White, 1.5));
    private static readonly Pen RubberPen   = FP(new Pen(new SolidColorBrush(Color.FromArgb(180, 120, 170, 255)), 1));

    private static readonly Brush V0Fill = FB(Color.FromRgb( 40, 130, 220));
    private static readonly Brush V0Sel  = FB(Color.FromRgb( 80, 175, 255));
    private static readonly Brush V1Fill = FB(Color.FromRgb(195,  55,  55));
    private static readonly Brush V1Sel  = FB(Color.FromRgb(255,  95,  95));
    private static readonly Brush V2Fill = FB(Color.FromRgb(195, 155,  25));
    private static readonly Brush V2Sel  = FB(Color.FromRgb(250, 205,  60));
    private static readonly Brush V3Fill = FB(Color.FromRgb( 60, 170,  95));
    private static readonly Brush V3Sel  = FB(Color.FromRgb(110, 235, 150));

    private static Brush FB(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Pen   FP(Pen p)   { p.Freeze(); return p; }

    private static readonly bool[] IsBlackKey =
        { false, true, false, true, false, false, true, false, true, false, true, false };
    private static readonly Typeface LabelType = new("Bahnschrift, Segoe UI");

    // ── ViewModel DP ──────────────────────────────────────────────────

    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(PianoRollViewModel), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(null, OnViewModelChanged));

    public PianoRollViewModel? ViewModel
    {
        get => (PianoRollViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (PianoRollControl)d;
        if (e.OldValue is PianoRollViewModel old)
        {
            old.PropertyChanged -= ctrl.OnVmPropChanged;
            old.Notes.CollectionChanged -= ctrl.OnNotesChanged;
            foreach (var n in old.Notes) n.PropertyChanged -= ctrl.OnNotePropChanged;
        }
        if (e.NewValue is PianoRollViewModel nvm)
        {
            nvm.PropertyChanged += ctrl.OnVmPropChanged;
            nvm.Notes.CollectionChanged += ctrl.OnNotesChanged;
            foreach (var n in nvm.Notes) n.PropertyChanged += ctrl.OnNotePropChanged;
            ctrl.PushViewportWidth(nvm);
        }
        ctrl.InvalidateVisual();
    }

    private void PushViewportWidth(PianoRollViewModel vm) =>
        vm.ViewportWidthPx = Math.Max(0, ActualWidth - PianoStripWidth);

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (ViewModel is { } vm) PushViewportWidth(vm);
    }

    private void OnVmPropChanged(object? s, PropertyChangedEventArgs e)  => InvalidateVisual();
    private void OnNotePropChanged(object? s, PropertyChangedEventArgs e) => InvalidateVisual();

    private void OnNotesChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null) foreach (PianoRollNote n in e.OldItems) n.PropertyChanged -= OnNotePropChanged;
        if (e.NewItems != null) foreach (PianoRollNote n in e.NewItems) n.PropertyChanged += OnNotePropChanged;
        InvalidateVisual();
    }

    public PianoRollControl()
    {
        Focusable    = true;
        ClipToBounds = true;
    }

    // ── Rendering ─────────────────────────────────────────────────────

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        var    vm    = ViewModel;
        double dpi   = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double pxMs  = (vm?.HorizontalZoom ?? 200) / 1000.0;
        double pxP   = vm?.VerticalZoom    ?? 14;
        double scrMs = vm?.ScrollOffsetMs  ?? 0;
        int    topP  = TopMidiPitch - (int)(vm?.ScrollOffsetPitch ?? 24);
        double cw    = Math.Max(0, w - PianoStripWidth);
        if (cw == 0) return;
        double rightMs = scrMs + cw / pxMs;

        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        // 1. Pitch rows (singable range 36–84 slightly highlighted)
        for (int pitch = topP; pitch >= BotMidiPitch; pitch--)
        {
            double y = RulerHeight + (topP - pitch) * pxP;
            if (y > h) break;
            bool black = IsBlackKey[pitch % 12];
            dc.DrawRectangle(black ? BlackRowBrush : WhiteRowBrush, null, new Rect(PianoStripWidth, y, cw, pxP));
            if (pitch is >= MidiLyricService.VocalPitchMin and <= MidiLyricService.VocalPitchMax)
                dc.DrawRectangle(RangeRowBrush, null, new Rect(PianoStripWidth, y, cw, pxP));
            dc.DrawLine(pitch % 12 == 0 ? OctavePen : RowPen, new Point(PianoStripWidth, y), new Point(w, y));
        }

        // 2. Tempo grid
        if (vm != null)
        {
            int div = vm.SnapToGrid ? vm.SnapDivision : 16;
            double subPx = vm.Grid.MsPerQuarterAt(scrMs) * (4.0 / div) * pxMs;
            int drawDiv = subPx >= 6 ? div : 4;
            foreach (var line in vm.Grid.Lines(scrMs, rightMs, drawDiv))
            {
                double x = PianoStripWidth + (line.Ms - scrMs) * pxMs;
                dc.DrawLine(line.IsBar ? BarPen : line.IsBeat ? BeatPen : SubGridPen, new Point(x, RulerHeight), new Point(x, h));
            }
        }

        // 3. Loop region
        if (vm != null && vm.LoopEndMs > vm.LoopStartMs)
        {
            double rx1 = Math.Max(PianoStripWidth, PianoStripWidth + (vm.LoopStartMs - scrMs) * pxMs);
            double rx2 = Math.Min(w, PianoStripWidth + (vm.LoopEndMs - scrMs) * pxMs);
            if (rx2 > rx1)
                dc.DrawRectangle(vm.IsLoopEnabled ? LoopActiveBrush : LoopInactiveBrush, null,
                    new Rect(rx1, RulerHeight, rx2 - rx1, h - RulerHeight));
        }

        // 3b. Phrase strip: the phrases of the voice being edited, with handles to drag
        if (vm != null)
        {
            dc.DrawRectangle(PhraseStripBrush, null, new Rect(PianoStripWidth, RulerTop, cw, PhraseStripH));
            dc.DrawLine(StripSepPen, new Point(PianoStripWidth, RulerTop), new Point(w, RulerTop));
            foreach (var p in vm.Phrases)
            {
                bool mine = p.Voice == vm.PhraseVoice;
                bool other = vm.IsDualVoice ? p.Voice.IsHarmony() : false;
                if (!mine && !other) continue;
                double x1 = Math.Max(PianoStripWidth, PianoStripWidth + (p.StartMs - scrMs) * pxMs);
                double x2 = Math.Min(w, PianoStripWidth + (p.EndMs - scrMs) * pxMs);
                if (x2 <= x1) continue;
                if (mine)
                {
                    dc.DrawRectangle(PhraseBandBrush, null, new Rect(x1, RulerTop + 2, x2 - x1, PhraseStripH - 3));
                    dc.DrawLine(PhraseEdgePen, new Point(x1, RulerTop + 1), new Point(x1, RulerHeight - 1));
                    dc.DrawLine(PhraseEdgePen, new Point(x2, RulerTop + 1), new Point(x2, RulerHeight - 1));
                }
                else
                    dc.DrawRectangle(PhraseOtherBrush, null, new Rect(x1, RulerHeight - 3, x2 - x1, 2));
            }
        }

        // 3b2. The reference chart, behind everything
        if (vm is { ShowGhost: true, HasGhost: true })
        {
            foreach (var g in vm.GhostNotes)
            {
                double x = PianoStripWidth + (g.StartMs - scrMs) * pxMs;
                double gw = g.DurationMs * pxMs;
                if (x + gw < PianoStripWidth || x > w) continue;
                double y = RulerHeight + (topP - g.Pitch) * pxP;
                if (y + pxP < RulerHeight || y > h) continue;
                double x1 = Math.Max(x, PianoStripWidth), x2 = Math.Min(x + gw, w);
                if (x2 <= x1) continue;
                dc.DrawRectangle(GhostFill, GhostPen, new Rect(x1, y, x2 - x1, Math.Max(2, pxP - 1)));
            }
        }

        // 3c. What the singer really sings, behind the notes
        if (vm is { ShowPitch: true })
        {
            DrawPitchCurve(dc, vm.PitchLead,    PitchLeadPen, scrMs, pxMs, pxP, topP, w, h);
            DrawPitchCurve(dc, vm.PitchBacking, PitchBackPen, scrMs, pxMs, pxP, topP, w, h);
        }

        // 4. Notes, the slides joined by the slope the game draws
        if (vm != null)
        {
            DrawSlopes(dc, vm, scrMs, rightMs, pxMs, pxP, topP, w);
            foreach (var note in vm.Notes)
            {
                if (!vm.IsNoteVisible(note)) continue;
                var full = NoteRect(note, topP, pxMs, pxP, scrMs);
                if (full.Right < PianoStripWidth || full.Left > w) continue;
                double cx = Math.Max(full.X, PianoStripWidth), cr = Math.Min(full.Right, w);
                var vis = new Rect(cx, full.Y, Math.Max(0, cr - cx), full.Height);
                if (vis.Width <= 0) continue;

                dc.DrawRoundedRectangle(NoteFill(note), note.IsSelected ? NoteSelPen : NoteBodyPen, vis, 2, 2);

                if (vis.Width >= 14 && pxP >= 9)
                {
                    string text = string.IsNullOrEmpty(note.Lyric) ? "·" : note.Lyric;
                    var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        LabelType, Math.Min(pxP - 2, 11), Brushes.White, dpi)
                    { MaxTextWidth = Math.Max(1, vis.Width - 4), Trimming = TextTrimming.CharacterEllipsis };
                    dc.DrawText(ft, new Point(vis.X + 3, full.Y + (pxP - ft.Height) / 2));
                }
            }
        }

        // 5. Rubber band
        if (_drag == DragMode.Rubber)
            dc.DrawRectangle(RubberBrush, RubberPen, new Rect(_dragStart, _rubberEnd));

        // 5b. Magnet guides: where the dragged note snapped to another voice
        if (vm != null && _guideMs >= 0)
        {
            double gx = PianoStripWidth + (_guideMs - scrMs) * pxMs;
            if (gx >= PianoStripWidth && gx <= w) dc.DrawLine(GuidePen, new Point(gx, RulerHeight), new Point(gx, h));
        }
        if (vm != null && _guidePitch >= 0)
        {
            double gy = RulerHeight + (topP - _guidePitch + 0.5) * pxP;
            if (gy >= RulerHeight && gy <= h) dc.DrawLine(GuidePen, new Point(PianoStripWidth, gy), new Point(w, gy));
        }

        // 6. Playhead
        if (vm != null && vm.CurrentTimeMs >= scrMs)
        {
            double px = PianoStripWidth + (vm.CurrentTimeMs - scrMs) * pxMs;
            if (px < w) dc.DrawLine(PlayheadPen, new Point(px, 0), new Point(px, h));
        }

        // 7. Piano key strip
        dc.DrawRectangle(PianoBgBrush, null, new Rect(0, RulerHeight, PianoStripWidth, h - RulerHeight));
        for (int pitch = topP; pitch >= BotMidiPitch; pitch--)
        {
            double y = RulerHeight + (topP - pitch) * pxP;
            if (y > h) break;
            bool black = IsBlackKey[pitch % 12];
            if (!black)
            {
                dc.DrawRectangle(WhiteKeyBrush, PianoSepPen, new Rect(2, y, PianoStripWidth - 4, Math.Max(1, pxP - 0.5)));
                if (pitch % 12 == 0 && pxP >= 8)
                {
                    var ft = new FormattedText($"C{pitch / 12 - 1}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        LabelType, Math.Min(pxP - 2, 10), PianoLabelBrush, dpi);
                    dc.DrawText(ft, new Point(4, y + (pxP - ft.Height) / 2));
                }
            }
            else
            {
                dc.DrawRectangle(BlackKeyBrush, null, new Rect(2, y, PianoStripWidth * 0.62, Math.Max(1, pxP - 0.5)));
            }
        }
        dc.DrawLine(StripSepPen, new Point(PianoStripWidth, RulerHeight), new Point(PianoStripWidth, h));

        // 8. Ruler
        if (vm != null)
        {
            dc.DrawRectangle(RulerBgBrush, null, new Rect(PianoStripWidth, 0, cw, RulerTop));
            dc.DrawRectangle(PianoBgBrush, null, new Rect(0, 0, PianoStripWidth, RulerHeight));

            if (vm.LoopEndMs > vm.LoopStartMs)
            {
                double lx1 = Math.Max(PianoStripWidth, PianoStripWidth + (vm.LoopStartMs - scrMs) * pxMs);
                double lx2 = Math.Min(w, PianoStripWidth + (vm.LoopEndMs - scrMs) * pxMs);
                if (lx2 > lx1)
                    dc.DrawRectangle(vm.IsLoopEnabled ? LoopRulerActiveBrush : LoopRulerInactiveBrush, null,
                        new Rect(lx1, 0, lx2 - lx1, RulerTop));
            }

            double barPx = vm.Grid.MsPerQuarterAt(scrMs) * 4 * pxMs;
            int labelEvery = barPx >= 48 ? 1 : barPx >= 24 ? 2 : barPx >= 12 ? 4 : 8;
            foreach (var line in vm.Grid.Lines(scrMs, rightMs, 4))
            {
                double x = PianoStripWidth + (line.Ms - scrMs) * pxMs;
                if (line.IsBar)
                {
                    dc.DrawLine(BarPen, new Point(x, RulerTop - 9), new Point(x, RulerTop));
                    if (line.BarNumber % labelEvery == 0 || line.BarNumber == 1)
                    {
                        var ft = new FormattedText(line.BarNumber.ToString(), CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight, LabelType, 10, RulerLabelBrush, dpi);
                        if (x + 3 + ft.Width < w) dc.DrawText(ft, new Point(x + 3, 1));
                    }
                }
                else if (line.IsBeat && barPx >= 40)
                    dc.DrawLine(BeatPen, new Point(x, RulerTop - 4), new Point(x, RulerTop));
            }

            var tf = new FormattedText(MidiLyricService.FormatMs(vm.CurrentTimeMs) + "  " + vm.Grid.Label(vm.CurrentTimeMs),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelType, 10, PlayheadBrush, dpi);
            dc.DrawRectangle(RulerBgBrush, null, new Rect(w - tf.Width - 10, 0, tf.Width + 10, RulerTop));
            dc.DrawText(tf, new Point(w - tf.Width - 5, 3));

            double phx = PianoStripWidth + (vm.CurrentTimeMs - scrMs) * pxMs;
            if (phx >= PianoStripWidth && phx < w)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(new Point(phx - 5, 0), true, true);
                    ctx.LineTo(new Point(phx + 5, 0), true, false);
                    ctx.LineTo(new Point(phx, RulerTop - 1), true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(PlayheadBrush, null, geo);
            }
            dc.DrawLine(StripSepPen, new Point(PianoStripWidth, RulerHeight), new Point(w, RulerHeight));
        }
    }

    // ── Coordinate helpers ────────────────────────────────────────────

    /// <summary>
    /// Draws one pitch curve: one point per pixel column (a four-minute song has 24 000 readings,
    /// the screen has ~1 400 columns), broken wherever nobody is singing.
    /// </summary>
    private static void DrawPitchCurve(DrawingContext dc, Services.PitchTrack? track, Pen pen,
                                       double scrMs, double pxMs, double pxP, int topP, double w, double h)
    {
        if (track is null || track.IsEmpty || pxMs <= 0) return;
        double msPerPx = 1.0 / pxMs;
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            bool open = false;
            for (double x = PianoStripWidth; x <= w; x++)
            {
                double t = scrMs + (x - PianoStripWidth) * msPerPx;
                float midi = track.Average(t, t + msPerPx);
                if (float.IsNaN(midi)) { open = false; continue; }
                double y = RulerHeight + (topP - midi) * pxP + pxP / 2;
                if (y < RulerHeight + 6 || y > h) { open = false; continue; }
                if (open) g.LineTo(new Point(x, y), true, false);
                else { g.BeginFigure(new Point(x, y), false, false); open = true; }
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    /// <summary>The line between a note and the «+» that carries it on, as the game's tube.</summary>
    private static void DrawSlopes(DrawingContext dc, PianoRollViewModel vm, double scrMs, double rightMs, double pxMs, double pxP, int topP, double w)
    {
        const double AroundMs = 4000;
        var near = vm.Notes.Where(n => n.EndMs > scrMs - AroundMs && n.StartMs < rightMs + AroundMs && vm.IsNoteVisible(n));
        foreach (var voice in near.GroupBy(n => n.Voice))
            foreach (var (p, x) in VocalSlides.Pairs(voice, n => n.StartMs, n => n.Lyric))
            {
                Rect a = NoteRect(p, topP, pxMs, pxP, scrMs), b = NoteRect(x, topP, pxMs, pxP, scrMs);
                double x1 = Math.Min(a.Right, b.Left), x2 = Math.Max(a.Right, b.Left);
                if (x2 < PianoStripWidth || x1 > w || (p.Pitch == x.Pitch && x2 - x1 < 1)) continue;
                double half = Math.Max(1.5, a.Height / 2 - 1);
                var geo = new StreamGeometry();
                using (var g = geo.Open())
                {
                    Point from = new(x1, a.Top + a.Height / 2), to = new(x2, b.Top + b.Height / 2);
                    var along = to - from;
                    along.Normalize();
                    var side = new Vector(-along.Y, along.X) * half;
                    g.BeginFigure(from + side, true, true);
                    g.LineTo(to + side, true, false);
                    g.LineTo(to - side, true, false);
                    g.LineTo(from - side, true, false);
                }
                geo.Freeze();
                dc.PushClip(new RectangleGeometry(new Rect(PianoStripWidth, RulerHeight, Math.Max(0, w - PianoStripWidth), 1e5)));
                dc.DrawGeometry(NoteFill(p), null, geo);
                dc.Pop();
            }
    }

    private static Rect NoteRect(PianoRollNote note, int topPitch, double pxMs, double pxPitch, double scrollMs)
    {
        double x = PianoStripWidth + (note.StartMs - scrollMs) * pxMs;
        double y = RulerHeight + (topPitch - note.Pitch) * pxPitch;
        double w = note.DurationMs * pxMs;
        return new Rect(x, y, Math.Max(2, w), Math.Max(2, pxPitch - 1));
    }

    /// <summary>Screen rectangle of a note (for the inline lyric editor). False when off-screen.</summary>
    public bool TryGetNoteRect(PianoRollNote note, out Rect rect)
    {
        rect = default;
        var vm = ViewModel; if (vm == null) return false;
        int topP = TopMidiPitch - (int)vm.ScrollOffsetPitch;
        rect = NoteRect(note, topP, vm.HorizontalZoom / 1000.0, vm.VerticalZoom, vm.ScrollOffsetMs);
        return rect.Right > PianoStripWidth && rect.Left < ActualWidth && rect.Top >= RulerHeight && rect.Bottom <= ActualHeight;
    }

    /// <summary>Scrolls so the note is visible (used before editing its lyric).</summary>
    public void EnsureVisible(PianoRollNote note)
    {
        var vm = ViewModel; if (vm == null) return;
        double pxMs = vm.HorizontalZoom / 1000.0;
        double viewMs = Math.Max(0, ActualWidth - PianoStripWidth) / pxMs;
        if (note.StartMs < vm.ScrollOffsetMs || note.EndMs > vm.ScrollOffsetMs + viewMs)
            vm.ScrollOffsetMs = Math.Max(0, note.StartMs - viewMs * 0.2);
        int topP = TopMidiPitch - (int)vm.ScrollOffsetPitch;
        double rows = Math.Max(1, (ActualHeight - RulerHeight) / vm.VerticalZoom);
        if (note.Pitch > topP || note.Pitch < topP - rows + 1)
            vm.CenterOnPitch(note.Pitch);
    }

    private double TimeAt(double x)
    {
        var vm = ViewModel; if (vm == null) return 0;
        return vm.ScrollOffsetMs + (x - PianoStripWidth) / (vm.HorizontalZoom / 1000.0);
    }

    private int PitchAt(double y)
    {
        var vm = ViewModel; if (vm == null) return 60;
        int top = TopMidiPitch - (int)vm.ScrollOffsetPitch;
        // Row for pitch p spans [RulerHeight + (top − p)·vz, +vz) → invert with floor.
        return top - (int)Math.Floor((y - RulerHeight) / vm.VerticalZoom);
    }

    private static Brush NoteFill(PianoRollNote n) => n.Voice switch
    {
        VoiceId.Harmony1 => n.IsSelected ? V1Sel : V1Fill,
        VoiceId.Harmony2 => n.IsSelected ? V2Sel : V2Fill,
        VoiceId.Harmony3 => n.IsSelected ? V3Sel : V3Fill,
        _                => n.IsSelected ? V0Sel : V0Fill,
    };

    // ── Interaction ───────────────────────────────────────────────────

    private enum DragMode { None, AddNote, MoveNote, ResizeLeft, ResizeRight, Scrub, SetLoop, Rubber,
                            PhraseMove, PhraseLeft, PhraseRight, PhraseNew }
    private enum HitPart  { None, Body, LeftEdge, RightEdge }

    private DragMode       _drag = DragMode.None;
    private PianoRollNote? _dragNote;
    private Point          _dragStart, _rubberEnd;
    private double         _origStartMs, _origDurMs, _loopDragAnchorMs;
    private MidiLyricEditor.Models.VocalPhrase? _dragPhrase;
    private double         _phraseAnchorMs, _phraseOrigStart, _phraseOrigEnd;
    private int            _origPitch;
    private bool           _moved;
    private List<(PianoRollNote n, double start, int pitch)> _moveGroup = [];
    private double _guideMs = -1; private int _guidePitch = -1;
    private Point _lastDragPt;
    private readonly System.Windows.Threading.DispatcherTimer _edgeTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private bool _edgeHooked;

    /// <summary>The phrase of the edited voice under a point of the strip (and whether it is on a handle).</summary>
    private MidiLyricEditor.Models.VocalPhrase? PhraseHit(Point pt, out bool onLeft, out bool onRight)
    {
        onLeft = onRight = false;
        var vm = ViewModel; if (vm == null) return null;
        double pxMs = vm.HorizontalZoom / 1000.0;
        foreach (var p in vm.Phrases)
        {
            if (p.Voice != vm.PhraseVoice) continue;
            double x1 = PianoStripWidth + (p.StartMs - vm.ScrollOffsetMs) * pxMs;
            double x2 = PianoStripWidth + (p.EndMs - vm.ScrollOffsetMs) * pxMs;
            if (pt.X < x1 - 4 || pt.X > x2 + 4) continue;
            onLeft = pt.X <= x1 + 4;
            onRight = !onLeft && pt.X >= x2 - 4;
            return p;
        }
        return null;
    }

    private (PianoRollNote? note, HitPart part) HitTest(Point pt)
    {
        var vm = ViewModel; if (vm == null) return default;
        int topP = TopMidiPitch - (int)vm.ScrollOffsetPitch;
        double pm = vm.HorizontalZoom / 1000.0;
        for (int i = vm.Notes.Count - 1; i >= 0; i--)
        {
            var n = vm.Notes[i];
            if (!vm.IsNoteVisible(n)) continue;
            var r = NoteRect(n, topP, pm, vm.VerticalZoom, vm.ScrollOffsetMs);
            if (!r.Contains(pt)) continue;
            if (r.Width > 14 && pt.X <= r.Left + EdgeHitZone)  return (n, HitPart.LeftEdge);
            if (r.Width > 14 && pt.X >= r.Right - EdgeHitZone) return (n, HitPart.RightEdge);
            return (n, HitPart.Body);
        }
        return default;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var pt = e.GetPosition(this);
        var vm = ViewModel; if (vm == null) return;
        if (pt.X < PianoStripWidth)
        {
            // the piano keys sound their note: a reference to check a note against the melody
            if (pt.Y >= RulerHeight) vm.PreviewPitch(Math.Clamp(PitchAt(pt.Y), BotMidiPitch, TopMidiPitch));
            e.Handled = true; return;
        }
        _dragStart = pt; _moved = false;
        if (!_edgeHooked) { _edgeTimer.Tick += OnEdgeTick; _edgeHooked = true; }

        if (pt.Y < RulerTop)
        {
            double t = Math.Max(0, TimeAt(pt.X));
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                _loopDragAnchorMs = t; vm.LoopStartMs = t; vm.LoopEndMs = t; _drag = DragMode.SetLoop;
            }
            else
            {
                vm.BeginScrub(); vm.Seek(vm.SnapTime(t)); _drag = DragMode.Scrub;
            }
            CaptureMouse(); InvalidateVisual(); e.Handled = true; return;
        }

        // the phrase strip: drag an edge to resize, the middle to move, an empty space to create one
        if (pt.Y < RulerHeight)
        {
            double t = Math.Max(0, TimeAt(pt.X));
            var hit = PhraseHit(pt, out bool onLeft, out bool onRight);
            if (hit is not null)
            {
                _dragPhrase = hit;
                _phraseOrigStart = hit.StartMs; _phraseOrigEnd = hit.EndMs; _phraseAnchorMs = t;
                _drag = onLeft ? DragMode.PhraseLeft : onRight ? DragMode.PhraseRight : DragMode.PhraseMove;
            }
            else
            {
                _phraseAnchorMs = t;
                _dragPhrase = new MidiLyricEditor.Models.VocalPhrase { Voice = vm.PhraseVoice, StartMs = t, EndMs = t + 1 };
                vm.AddPhraseObject(_dragPhrase);
                _drag = DragMode.PhraseNew;
            }
            CaptureMouse(); InvalidateVisual(); e.Handled = true; return;
        }

        var (note, part) = HitTest(pt);
        bool ctrl  = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (e.ClickCount == 2 && note != null)
        {
            vm.RequestLyricEdit(note);
            e.Handled = true; return;
        }

        if (note == null)
        {
            if (vm.Tool == RollTool.Pan)
            {
                _panning = true; _panStart = pt; _panOffsetMs = vm.ScrollOffsetMs; _panOffsetPitch = vm.ScrollOffsetPitch;
                Cursor = Cursors.ScrollAll; CaptureMouse(); e.Handled = true; return;
            }
            if (shift || vm.Tool == RollTool.Select)
            {
                if (!ctrl) vm.ClearSelection();
                _drag = DragMode.Rubber; _rubberEnd = pt; CaptureMouse(); InvalidateVisual(); e.Handled = true; return;
            }
            vm.PushUndo();
            if (!ctrl) vm.ClearSelection();
            double startMs = Math.Max(0, vm.SnapTime(TimeAt(pt.X)));
            int pitch = Math.Clamp(PitchAt(pt.Y), BotMidiPitch, TopMidiPitch);
            var added = vm.CreateNote(startMs, pitch, vm.DefaultNoteLengthMs(startMs));
            _drag = DragMode.AddNote; _dragNote = added;
            _origStartMs = startMs; _origDurMs = added.DurationMs;
        }
        else
        {
            if (ctrl) { note.IsSelected = !note.IsSelected; vm.RaiseSelectionCommands(); InvalidateVisual(); e.Handled = true; return; }
            if (!note.IsSelected) { vm.ClearSelection(); note.IsSelected = true; vm.RaiseSelectionCommands(); }
            if (vm.Tool == RollTool.Pan)
            {
                _panning = true; _panStart = pt; _panOffsetMs = vm.ScrollOffsetMs; _panOffsetPitch = vm.ScrollOffsetPitch;
                Cursor = Cursors.ScrollAll; CaptureMouse(); e.Handled = true; return;
            }
            vm.PushUndo();
            _drag = part switch
            {
                HitPart.LeftEdge  => DragMode.ResizeLeft,
                HitPart.RightEdge => DragMode.ResizeRight,
                _                 => DragMode.MoveNote,
            };
            _dragNote = note;
            _origStartMs = note.StartMs; _origDurMs = note.DurationMs; _origPitch = note.Pitch;
            _moveGroup = vm.SelectedNotes().Select(n => (n, n.StartMs, n.Pitch)).ToList();
        }

        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_panning && ViewModel is { } pvm)
        {
            var p = e.GetPosition(this);
            double pxMs = pvm.HorizontalZoom / 1000.0;
            pvm.ScrollOffsetMs = Math.Max(0, _panOffsetMs - (p.X - _panStart.X) / pxMs);
            pvm.ScrollOffsetPitch = Math.Clamp(_panOffsetPitch + (p.Y - _panStart.Y) / pvm.VerticalZoom, 0, 88);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        var pt = e.GetPosition(this);
        var vm = ViewModel;
        if (vm == null || _drag == DragMode.None) { UpdateCursor(pt); return; }
        if ((pt - _dragStart).Length > ClickTolerance) _moved = true;
        _lastDragPt = pt;
        ApplyDrag(pt);
        // near an edge while dragging a note or a box: keep scrolling until the mouse moves back in
        bool edge = _drag is DragMode.MoveNote or DragMode.ResizeLeft or DragMode.ResizeRight or DragMode.AddNote or DragMode.Rubber
                    && (pt.X > ActualWidth - EdgeZonePx || pt.X < PianoStripWidth + EdgeZonePx || pt.Y > ActualHeight - EdgeZonePx || pt.Y < RulerHeight + EdgeZonePx);
        if (edge && !_edgeTimer.IsEnabled) _edgeTimer.Start();
        if (!edge) _edgeTimer.Stop();
        e.Handled = true;
    }

    private void OnEdgeTick(object? sender, EventArgs e)
    {
        var vm = ViewModel;
        if (vm == null || _drag == DragMode.None) { _edgeTimer.Stop(); return; }
        var pt = _lastDragPt;
        double pxMs = vm.HorizontalZoom / 1000.0;
        double stepMs = 18 / pxMs;                                    // ≈ 18 px per tick
        bool any = false;
        if (pt.X > ActualWidth - EdgeZonePx) { vm.ScrollOffsetMs += stepMs; any = true; }
        else if (pt.X < PianoStripWidth + EdgeZonePx && vm.ScrollOffsetMs > 0) { vm.ScrollOffsetMs = Math.Max(0, vm.ScrollOffsetMs - stepMs); any = true; }
        if (_drag is DragMode.MoveNote or DragMode.Rubber)
        {
            if (pt.Y > ActualHeight - EdgeZonePx) { vm.ScrollOffsetPitch = Math.Min(88, vm.ScrollOffsetPitch + 0.5); any = true; }
            else if (pt.Y < RulerHeight + EdgeZonePx) { vm.ScrollOffsetPitch = Math.Max(0, vm.ScrollOffsetPitch - 0.5); any = true; }
        }
        if (!any) { _edgeTimer.Stop(); return; }
        // the view moved under the mouse: the drag lands where the mouse now points
        if (_drag is DragMode.MoveNote or DragMode.Rubber)
            _dragStart = new Point(_dragStart.X - (pt.X > ActualWidth - EdgeZonePx ? 18 : pt.X < PianoStripWidth + EdgeZonePx ? -18 : 0), _dragStart.Y);
        ApplyDrag(pt);
        InvalidateVisual();
    }

    private void ApplyDrag(Point pt)
    {
        var vm = ViewModel; if (vm == null) return;
        _guideMs = -1; _guidePitch = -1;
        switch (_drag)
        {
            case DragMode.Scrub:
                vm.Seek(vm.SnapTime(Math.Max(0, TimeAt(pt.X))));
                break;
            case DragMode.SetLoop:
            {
                double t = vm.SnapTime(Math.Max(0, TimeAt(pt.X)));
                vm.LoopStartMs = Math.Min(t, _loopDragAnchorMs);
                vm.LoopEndMs   = Math.Max(t, _loopDragAnchorMs);
                break;
            }
            case DragMode.PhraseLeft:
            case DragMode.PhraseRight:
            case DragMode.PhraseMove:
            case DragMode.PhraseNew:
            {
                if (_dragPhrase is null) break;
                double t = vm.SnapToGrid ? vm.SnapTime(Math.Max(0, TimeAt(pt.X))) : Math.Max(0, TimeAt(pt.X));
                if (_drag == DragMode.PhraseLeft)
                    _dragPhrase.StartMs = Math.Min(t, _dragPhrase.EndMs - 60);
                else if (_drag == DragMode.PhraseRight)
                    _dragPhrase.EndMs = Math.Max(t, _dragPhrase.StartMs + 60);
                else if (_drag == DragMode.PhraseNew)
                {
                    _dragPhrase.StartMs = Math.Min(t, _phraseAnchorMs);
                    _dragPhrase.EndMs = Math.Max(t, _phraseAnchorMs) + 1;
                }
                else
                {
                    double delta = t - _phraseAnchorMs;
                    double start = Math.Max(0, _phraseOrigStart + delta);
                    _dragPhrase.StartMs = start;
                    _dragPhrase.EndMs = start + (_phraseOrigEnd - _phraseOrigStart);
                }
                _dragPhrase.SourceStartTick = -1; _dragPhrase.SourceEndTick = -1;
                InvalidateVisual();
                break;
            }
            case DragMode.Rubber:
                _rubberEnd = pt; InvalidateVisual();
                break;
            case DragMode.AddNote when _dragNote != null:
            {
                double end = Math.Max(_origStartMs + MinNoteMs, vm.SnapTime(TimeAt(pt.X)));
                _dragNote.DurationMs = end - _dragNote.StartMs;
                break;
            }
            case DragMode.ResizeRight when _dragNote != null:
            {
                double raw = TimeAt(pt.X);
                double end = Math.Max(_dragNote.StartMs + MinNoteMs, vm.SnapTime(raw));
                if (MagnetTime(_dragNote, raw, wantStart: false) is { } m && m > _dragNote.StartMs + MinNoteMs) { end = m; _guideMs = m; }
                _dragNote.DurationMs = end - _dragNote.StartMs;
                break;
            }
            case DragMode.ResizeLeft when _dragNote != null:
            {
                double fixedEnd = _origStartMs + _origDurMs;
                double raw = TimeAt(pt.X);
                double s = Math.Clamp(vm.SnapTime(raw), 0, fixedEnd - MinNoteMs);
                if (MagnetTime(_dragNote, raw, wantStart: true) is { } m && m < fixedEnd - MinNoteMs) { s = Math.Max(0, m); _guideMs = m; }
                _dragNote.StartMs = s; _dragNote.DurationMs = fixedEnd - s;
                break;
            }
            case DragMode.MoveNote when _dragNote != null:
            {
                double rawStart = _origStartMs + TimeAt(pt.X) - TimeAt(_dragStart.X);
                double dtMs = vm.SnapTime(rawStart) - _origStartMs;
                int dp = PitchAt(pt.Y) - PitchAt(_dragStart.Y);
                if (_moveGroup.Count == 1)
                {
                    // one note: it snaps to another voice's note — its start, or its end to that note's end, and its pitch
                    if (MagnetTime(_dragNote, rawStart, wantStart: true) is { } ms) { dtMs = ms - _origStartMs; _guideMs = ms; }
                    else if (MagnetTime(_dragNote, rawStart + _origDurMs, wantStart: false) is { } me) { dtMs = me - _origDurMs - _origStartMs; _guideMs = me; }
                    int wantPitch = _origPitch + dp;
                    if (MagnetPitch(_dragNote, _origStartMs + dtMs, _origStartMs + dtMs + _origDurMs, wantPitch) is { } mp) { dp = mp - _origPitch; _guidePitch = mp; }
                }
                double minStart = _moveGroup.Min(g => g.start);
                if (minStart + dtMs < 0) dtMs = -minStart;
                if (_moveGroup.Any(g => g.pitch + dp < BotMidiPitch || g.pitch + dp > TopMidiPitch)) dp = 0;
                foreach (var (n, start, pitch) in _moveGroup)
                {
                    n.StartMs = start + dtMs;
                    n.Pitch = pitch + dp;
                }
                break;
            }
        }
    }

    /// <summary>The start (or end) of the closest note of another voice within the magnet range, in ms.</summary>
    private double? MagnetTime(PianoRollNote dragged, double rawMs, bool wantStart)
    {
        var vm = ViewModel; if (vm == null || !vm.MagnetToOtherVoices) return null;
        double tolMs = MagnetPx / (vm.HorizontalZoom / 1000.0);
        double? best = null; double bestD = tolMs;
        foreach (var n in vm.MagnetCandidates(dragged, rawMs - tolMs - 5000, rawMs + tolMs + 5000))
        {
            foreach (double t in new[] { n.StartMs, n.EndMs })
            {
                double d = Math.Abs(t - rawMs);
                if (d < bestD) { best = t; bestD = d; }
            }
        }
        return best;
    }

    /// <summary>The pitch of the closest note of another voice that overlaps the dragged note in time, when within a semitone.</summary>
    private int? MagnetPitch(PianoRollNote dragged, double startMs, double endMs, int wantPitch)
    {
        var vm = ViewModel; if (vm == null || !vm.MagnetToOtherVoices) return null;
        int? best = null; int bestD = 2;
        foreach (var n in vm.MagnetCandidates(dragged, startMs, endMs))
        {
            if (n.StartMs >= endMs || n.EndMs <= startMs) continue;
            int d = Math.Abs(n.Pitch - wantPitch);
            if (d < bestD) { best = n.Pitch; bestD = d; }
        }
        return best;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var vm = ViewModel;
        if (_panning && e.ChangedButton == MouseButton.Left)
        {
            _panning = false; ReleaseMouseCapture(); UpdateCursor(e.GetPosition(this)); e.Handled = true; return;
        }
        if (vm != null)
        {
            if (_drag == DragMode.Scrub) vm.EndScrub();
            if (_drag == DragMode.Rubber)
            {
                var rr = new Rect(_dragStart, _rubberEnd);
                int topP = TopMidiPitch - (int)vm.ScrollOffsetPitch;
                double pm = vm.HorizontalZoom / 1000.0;
                foreach (var n in vm.Notes)
                    if (vm.IsNoteVisible(n) && rr.IntersectsWith(NoteRect(n, topP, pm, vm.VerticalZoom, vm.ScrollOffsetMs)))
                        n.IsSelected = true;
                vm.RaiseSelectionCommands();
            }
            if (_drag is DragMode.MoveNote or DragMode.ResizeLeft or DragMode.ResizeRight && !_moved)
                vm.DiscardUndoIfUnchanged();
            if (_drag is DragMode.PhraseLeft or DragMode.PhraseRight or DragMode.PhraseMove or DragMode.PhraseNew && _dragPhrase is not null)
            {
                if (_drag == DragMode.PhraseNew && _dragPhrase.EndMs - _dragPhrase.StartMs < 120)
                {
                    // a plain click on an empty strip: no phrase, just move the playhead there
                    vm.RemovePhraseObject(_dragPhrase);
                    vm.Seek(_dragPhrase.StartMs);
                    vm.CommitPhrases("");
                }
                else
                    vm.CommitPhrases(_drag == DragMode.PhraseNew
                        ? L.F($"Frase nueva {MidiLyricEditor.Services.MidiLyricService.FormatMs(_dragPhrase.StartMs)}–{MidiLyricEditor.Services.MidiLyricService.FormatMs(_dragPhrase.EndMs)}")
                        : L.F($"Frase {MidiLyricEditor.Services.MidiLyricService.FormatMs(_dragPhrase.StartMs)}–{MidiLyricEditor.Services.MidiLyricService.FormatMs(_dragPhrase.EndMs)}"));
            }
            _dragPhrase = null;
        }
        if (_drag == DragMode.MoveNote && vm != null && _moveGroup.Any(g => g.n.Pitch != g.pitch))
            vm.EaseSlides(_moveGroup.Select(g => g.n).ToList());
        _drag = DragMode.None; _dragNote = null; _moveGroup = [];
        _edgeTimer.Stop(); _guideMs = -1; _guidePitch = -1;
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }

    /// <summary>Where the last right click landed (the context menu's «add note here» / «paste here» use it).</summary>
    public double LastRightClickMs { get; private set; } = -1;
    public int LastRightClickPitch { get; private set; } = 60;
    public PianoRollNote? LastRightClickNote { get; private set; }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var pt = e.GetPosition(this);
        var vm = ViewModel;
        if (vm == null || pt.X < PianoStripWidth || pt.Y < RulerTop) { e.Handled = true; return; }
        if (pt.Y < RulerHeight)
        {
            // phrase strip: right click removes the phrase under the pointer
            if (PhraseHit(pt, out _, out _) is { } gone)
            {
                vm.RemovePhraseObject(gone);
                vm.CommitPhrases(L.F($"Frase borrada ({MidiLyricEditor.Services.MidiLyricService.FormatMs(gone.StartMs)})"));
                InvalidateVisual();
            }
            e.Handled = true; return;
        }
        var (note, _) = HitTest(pt);
        LastRightClickMs = Math.Max(0, TimeAt(pt.X));
        LastRightClickPitch = Math.Clamp(PitchAt(pt.Y), BotMidiPitch, TopMidiPitch);
        LastRightClickNote = note;
        if (note != null && !note.IsSelected)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) vm.ClearSelection();
            note.IsSelected = true;
            vm.RaiseSelectionCommands();
            InvalidateVisual();
        }
        // not handled: the ContextMenu set on the control opens on mouse-up
    }

    // ── middle button: pan ────────────────────────────────────────────

    private Point _panStart;
    private double _panOffsetMs, _panOffsetPitch;
    private bool _panning;

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton != MouseButton.Middle || ViewModel == null) return;
        _panning = true;
        _panStart = e.GetPosition(this);
        _panOffsetMs = ViewModel.ScrollOffsetMs;
        _panOffsetPitch = ViewModel.ScrollOffsetPitch;
        Cursor = Cursors.ScrollAll;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton == MouseButton.Middle && _panning)
        {
            _panning = false;
            ReleaseMouseCapture();
            UpdateCursor(e.GetPosition(this));
            e.Handled = true;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var vm = ViewModel; if (vm == null) return;
        double d = e.Delta;
        var pt = e.GetPosition(this);
        bool ctrl  = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && shift)
        {
            int topPitch = TopMidiPitch - (int)vm.ScrollOffsetPitch;
            double contentY = pt.Y - RulerHeight;
            double pitchAtMouse = topPitch - contentY / vm.VerticalZoom;
            vm.VerticalZoom = Math.Clamp(vm.VerticalZoom * (d > 0 ? 1.15 : 1.0 / 1.15), 6, 40);
            vm.ScrollOffsetPitch = Math.Clamp(TopMidiPitch - (pitchAtMouse + contentY / vm.VerticalZoom), 0, 88);
        }
        else if (ctrl)
        {
            double pxPerMs = vm.HorizontalZoom / 1000.0;
            double timeAtMouse = vm.ScrollOffsetMs + (pt.X - PianoStripWidth) / pxPerMs;
            vm.HorizontalZoom *= d > 0 ? 1.15 : 1.0 / 1.15;
            double newPxPerMs = vm.HorizontalZoom / 1000.0;
            vm.ScrollOffsetMs = Math.Max(0, timeAtMouse - (pt.X - PianoStripWidth) / newPxPerMs);
        }
        else if (shift)
        {
            vm.ScrollOffsetPitch -= d / 120.0 * 3;
        }
        else
        {
            double viewMs = Math.Max(0, ActualWidth - PianoStripWidth) / (vm.HorizontalZoom / 1000.0);
            vm.ScrollOffsetMs = Math.Max(0, vm.ScrollOffsetMs - d / 120.0 * viewMs * 0.15);
        }
        InvalidateVisual();
        e.Handled = true;
    }

    private void UpdateCursor(Point pt)
    {
        if (ViewModel is { } hv)
        {
            if (pt.X < PianoStripWidth) hv.HoverInfo = "";
            else if (pt.Y < RulerTop) hv.HoverInfo = L.F($"Regla · {MidiLyricEditor.Services.MidiLyricService.FormatMs(Math.Max(0, TimeAt(pt.X)))} · clic: ir aquí · Shift+arrastrar: loop");
            else if (pt.Y < RulerHeight)
            {
                var ph = PhraseHit(pt, out bool hl, out bool hr);
                hv.HoverInfo = ph is null
                    ? L.F($"Frases de {MidiLyricEditor.Models.VoiceConfig.GetShortLabel(hv.PhraseVoice)} · arrastra aquí para crear una")
                    : L.X("Frase {0}–{1}{2}", MidiLyricEditor.Services.MidiLyricService.FormatMs(ph.StartMs), MidiLyricEditor.Services.MidiLyricService.FormatMs(ph.EndMs), hl || hr ? L.T(" · arrastrar: cambiar el borde") : L.T(" · arrastrar: mover · clic derecho: borrar"));
            }
            else
            {
                var (hn, hp) = HitTest(pt);
                hv.HoverInfo = hn is null
                    ? $"{MidiLyricEditor.Services.MidiLyricService.FormatMs(Math.Max(0, hv.SnapTime(TimeAt(pt.X))))} · {PianoRollViewModel.PitchName(Math.Clamp(PitchAt(pt.Y), BotMidiPitch, TopMidiPitch))}"
                      + hv.Tool switch { RollTool.Draw => L.T(" · clic: nueva nota"), RollTool.Pan => L.T(" · arrastrar: mover la vista"), _ => L.T(" · arrastrar: seleccionar · rueda: desplazar") }
                    : L.X("«{0}» · {1} · {2} · {3:0} ms · {4}{5}", hn.Lyric.Length > 0 ? hn.Lyric : L.T("sin letra"), PianoRollViewModel.PitchName(hn.Pitch), MidiLyricEditor.Services.MidiLyricService.FormatMs(hn.StartMs), hn.DurationMs, MidiLyricEditor.Models.VoiceConfig.GetShortLabel(hn.Voice), hp is HitPart.LeftEdge or HitPart.RightEdge ? L.T(" · arrastrar: cambiar duración") : L.T(" · arrastrar: mover · doble clic: letra · clic derecho: menú"));
            }
        }
        if (pt.X < PianoStripWidth) { Cursor = pt.Y >= RulerHeight ? Cursors.Hand : Cursors.Arrow; return; }
        if (ViewModel is { Tool: RollTool.Pan }) { Cursor = Cursors.ScrollAll; return; }
        if (pt.Y < RulerTop)
        {
            Cursor = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? Cursors.SizeWE : Cursors.IBeam;
            return;
        }
        if (pt.Y < RulerHeight)
        {
            var ph = PhraseHit(pt, out bool cl, out bool cr);
            Cursor = ph is null ? Cursors.Cross : (cl || cr) ? Cursors.SizeWE : Cursors.SizeAll;
            return;
        }
        var (note, part) = HitTest(pt);
        Cursor = (note, part) switch
        {
            (null, _)                                   => ViewModel is { Tool: RollTool.Draw } ? Cursors.Cross : Cursors.Arrow,
            (_, HitPart.LeftEdge or HitPart.RightEdge) => Cursors.SizeWE,
            _                                           => Cursors.SizeAll,
        };
    }

    protected override void OnMouseLeave(MouseEventArgs e) { Cursor = Cursors.Arrow; if (ViewModel is { } v) v.HoverInfo = ""; }
}
