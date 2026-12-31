using MidiLyricEditor.Services;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MidiLyricEditor.Models;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor.Controls;

/// <summary>
/// YARG-style vocal highway: a horizontal scrolling lyric lane.
/// Supports Raw mode (syllable rectangles) and Yarg mode (pitch-based note bars).
/// Click = seek to the time under the cursor. Drag = grab the timeline and slide it
/// (the time under the cursor follows the mouse, like a DAW). Alt/middle-drag pans the
/// view without seeking; wheel zooms around the cursor.
/// </summary>
public class VocalHighwayControl : FrameworkElement
{
    // ── Dependency Properties ──────────────────────────────────────────

    public static readonly DependencyProperty CurrentTimeMsProperty =
        DependencyProperty.Register(nameof(CurrentTimeMs), typeof(double), typeof(VocalHighwayControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EventsProperty =
        DependencyProperty.Register(nameof(Events), typeof(IReadOnlyList<LyricEntryViewModel>),
            typeof(VocalHighwayControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PixelsPerSecondProperty =
        DependencyProperty.Register(nameof(PixelsPerSecond), typeof(double), typeof(VocalHighwayControl),
            new FrameworkPropertyMetadata(200.0,
                FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty IsPlayingProperty =
        DependencyProperty.Register(nameof(IsPlaying), typeof(bool), typeof(VocalHighwayControl),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty HighwayModeProperty =
        DependencyProperty.Register(nameof(HighwayMode), typeof(HighwayMode), typeof(VocalHighwayControl),
            new FrameworkPropertyMetadata(HighwayMode.Raw, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty VocalNotesProperty =
        DependencyProperty.Register(nameof(VocalNotes), typeof(List<VocalNote>), typeof(VocalHighwayControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Star power (overdrive) phrases of the vocals, drawn as gold bands behind the notes.</summary>
    public static readonly DependencyProperty OverdriveProperty =
        DependencyProperty.Register(nameof(Overdrive), typeof(List<VocalPhrase>), typeof(VocalHighwayControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public List<VocalPhrase>? Overdrive
    {
        get => (List<VocalPhrase>?)GetValue(OverdriveProperty);
        set => SetValue(OverdriveProperty, value);
    }

    private static readonly Brush OverdriveBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xD0, 0x40));
    private static readonly Brush OverdriveTextBrush = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xE0, 0x80));

    private void DrawOverdrive(DrawingContext dc, double w, double top, double height, double centerX, double viewCenterMs, double scale)
    {
        var od = Overdrive;
        if (od is null || od.Count == 0) return;
        foreach (var p in od)
        {
            double x1 = centerX + (p.StartMs - viewCenterMs) / 1000.0 * scale;
            double x2 = centerX + (p.EndMs - viewCenterMs) / 1000.0 * scale;
            if (x2 < 0 || x1 > w) continue;
            x1 = Math.Max(0, x1); x2 = Math.Min(w, x2);
            dc.DrawRectangle(OverdriveBrush, null, new Rect(x1, top, x2 - x1, height));
            if (x2 - x1 > 60) dc.DrawText(CreateFormattedText("★ Star Power", 9, OverdriveTextBrush), new Point(x1 + 4, top + 2));
        }
    }

    public double CurrentTimeMs
    {
        get => (double)GetValue(CurrentTimeMsProperty);
        set => SetValue(CurrentTimeMsProperty, value);
    }

    public IReadOnlyList<LyricEntryViewModel>? Events
    {
        get => (IReadOnlyList<LyricEntryViewModel>?)GetValue(EventsProperty);
        set => SetValue(EventsProperty, value);
    }

    public double PixelsPerSecond
    {
        get => (double)GetValue(PixelsPerSecondProperty);
        set => SetValue(PixelsPerSecondProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public HighwayMode HighwayMode
    {
        get => (HighwayMode)GetValue(HighwayModeProperty);
        set => SetValue(HighwayModeProperty, value);
    }

    public List<VocalNote>? VocalNotes
    {
        get => (List<VocalNote>?)GetValue(VocalNotesProperty);
        set => SetValue(VocalNotesProperty, value);
    }

    // ── Events ────────────────────────────────────────────────────────

    /// <summary>Raised on click or scrub. Passes time in milliseconds.</summary>
    public event Action<double>? SeekRequested;

    /// <summary>Raised when a syllable/note is clicked. Passes the event index.</summary>
    public event Action<int>? EventIndexSelected;

    // ── Mouse handling ────────────────────────────────────────────────

    private bool _isDragging;
    private bool _isPanning;
    private Point _lastDragPoint;
    private Point _dragStartPoint;
    private double _panOffsetPixels;
    private double _dragStartMs;   // time when drag began (for delta display)
    private const double DragThreshold = 3.0;

    public const double MinPixelsPerSecond = 40;
    public const double MaxPixelsPerSecond = 1200;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _lastDragPoint = _dragStartPoint = e.GetPosition(this);
        _isDragging = false;
        _isPanning = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        _dragStartMs = CurrentTimeMs;
        _panOffsetPixels = 0;
        CaptureMouse();
        e.Handled = true;
    }

    /// <summary>Zooms around the playhead (buttons). Factor &gt; 1 = closer.</summary>
    public void Zoom(double factor)
    {
        double before = PixelsPerSecond;
        double after = Math.Clamp(before * factor, MinPixelsPerSecond, MaxPixelsPerSecond);
        // keep the pan (in ms) stable
        _panOffsetPixels = _panOffsetPixels / before * after;
        PixelsPerSecond = after;
        InvalidateVisual();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            _lastDragPoint = e.GetPosition(this);
            _isDragging = false;
            _isPanning = true;
            CaptureMouse();
            e.Handled = true;
            return;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;

        var pos = e.GetPosition(this);

        if (!_isDragging)
        {
            if (Math.Abs(pos.X - _lastDragPoint.X) > DragThreshold)
                _isDragging = true;
            else
                return;
        }

        if (_isPanning)
        {
            _panOffsetPixels += pos.X - _lastDragPoint.X;
            _lastDragPoint = pos;
            InvalidateVisual();
        }
        else
        {
            // Scrub by grabbing the timeline: the content follows the mouse, so dragging
            // right goes back in time and dragging left goes forward — independent of
            // where the cursor is relative to the centre line.
            double deltaMs = (pos.X - _dragStartPoint.X) / PixelsPerSecond * 1000.0;
            _panOffsetPixels = 0;
            SeekRequested?.Invoke(Math.Max(0, _dragStartMs - deltaMs));
        }

        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        HandleMouseUp(e);
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
            HandleMouseUp(e);
        else
            base.OnMouseUp(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        // Zoom centered on cursor position
        var pos = e.GetPosition(this);
        double centerX = ActualWidth / 2.0;
        double scale = PixelsPerSecond;

        // Time under the mouse before zoom
        double panOffsetMs = _panOffsetPixels / scale * 1000.0;
        double viewCenterMs = CurrentTimeMs - panOffsetMs;
        double mouseMs = viewCenterMs + (pos.X - centerX) / scale * 1000.0;

        double factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        double newScale = Math.Clamp(scale * factor, MinPixelsPerSecond, MaxPixelsPerSecond);

        // Adjust pan so the time under the mouse stays under the mouse
        double newViewCenterMs = mouseMs - (pos.X - centerX) / newScale * 1000.0;
        _panOffsetPixels = (CurrentTimeMs - newViewCenterMs) / 1000.0 * newScale;

        PixelsPerSecond = newScale;
        e.Handled = true;
    }

    private void HandleMouseUp(MouseButtonEventArgs e)
    {
        bool wasDragging = _isDragging;
        _isDragging = false;
        _isPanning = false;

        if (IsMouseCaptured)
            ReleaseMouseCapture();

        if (!wasDragging)
        {
            var clickPos = e.GetPosition(this);

            // Hit-test: select the clicked syllable/note
            int hitIdx = HitTestEventIndex(clickPos);
            if (hitIdx >= 0)
                EventIndexSelected?.Invoke(hitIdx);

            // Click: paused → seek, playing → shift+click to seek
            if (!IsPlaying || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                RaiseSeek(clickPos);
        }

        e.Handled = true;
    }

    private void RaiseSeek(Point pos)
    {
        _panOffsetPixels = 0; // reset pan on seek
        double centerX = ActualWidth / 2.0;
        double deltaSec = (pos.X - centerX) / PixelsPerSecond;
        double ms = CurrentTimeMs + deltaSec * 1000.0;
        SeekRequested?.Invoke(Math.Max(0, ms));
    }

    // ── Hit testing ────────────────────────────────────────────────────

    private int HitTestEventIndex(Point pos)
    {
        var events = Events;
        if (events is null || events.Count == 0) return -1;

        double centerX = ActualWidth / 2.0;
        double scale = PixelsPerSecond;
        double panOffsetMs = _panOffsetPixels / scale * 1000.0;
        double viewCenterMs = CurrentTimeMs - panOffsetMs;

        double clickMs = viewCenterMs + (pos.X - centerX) / scale * 1000.0;
        if (clickMs < 0) return -1;

        int best = -1;
        for (int i = 0; i < events.Count; i++)
        {
            double evMs = MainViewModel.ParseTimeToMs(events[i].FormattedTime);
            if (evMs <= clickMs)
                best = i;
            else
                break;
        }

        if (best < 0) return -1;

        double bestMs = MainViewModel.ParseTimeToMs(events[best].FormattedTime);
        double endMs = best < events.Count - 1
            ? MainViewModel.ParseTimeToMs(events[best + 1].FormattedTime)
            : bestMs + 500;

        return clickMs <= endMs ? best : -1;
    }

    // ── Frozen brushes & pens ──────────────────────────────────────────

    /// <summary>Only when the view was dragged away from the song: otherwise it would look stopped.</summary>
    private void DrawMovedLabel(DrawingContext dc, double w)
    {
        if (_panOffsetPixels == 0) return;
        var text = CreateFormattedText(L.T("vista movida"), 12, HeaderTextBrush);
        dc.DrawText(text, new Point((w - text.Width) / 2, 4));
    }

    private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(19, 19, 18));
    private static readonly Brush LaneBrush = new SolidColorBrush(Color.FromArgb(30, 107, 105, 99));

    // Cursor: red core + soft glow
    private static readonly Pen CursorPen = new(new SolidColorBrush(Color.FromRgb(255, 80, 80)), 2);
    private static readonly Pen CursorGlowPen = new(new SolidColorBrush(Color.FromArgb(50, 255, 80, 80)), 8);

    // Syllable states (Raw mode)
    private static readonly Brush FutureBrush = new SolidColorBrush(Color.FromRgb(22, 62, 84));       // V0, in its colour like V1-V3
    private static readonly Brush FutureTextBrush = new SolidColorBrush(Color.FromRgb(201, 197, 188));
    private static readonly Brush CurrentBrush = new SolidColorBrush(Color.FromRgb(59, 57, 55));
    private static readonly Brush CurrentFillBrush = new SolidColorBrush(Color.FromRgb(0, 176, 255));
    private static readonly Brush CurrentTextBrush = Brushes.White;
    private static readonly Brush PastBrush = new SolidColorBrush(Color.FromArgb(100, 50, 49, 47));
    private static readonly Brush PastTextBrush = new SolidColorBrush(Color.FromArgb(120, 161, 157, 150));
    private static readonly Pen SyllableBorderPen = new(new SolidColorBrush(Color.FromArgb(60, 141, 139, 132)), 1);
    private static readonly Pen CurrentBorderPen = new(new SolidColorBrush(Color.FromArgb(120, 0, 176, 255)), 1);

    // YARG mode
    private static readonly Brush YargFutureBrush = new SolidColorBrush(Color.FromRgb(22, 62, 84));
    private static readonly Brush YargCurrentBrush = new SolidColorBrush(Color.FromRgb(48, 47, 45));
    private static readonly Brush YargCurrentFillBrush = new SolidColorBrush(Color.FromRgb(0, 176, 255));
    private static readonly Brush YargPastBrush = new SolidColorBrush(Color.FromArgb(80, 45, 44, 42));
    private static readonly Pen YargNoteBorderPen = new(new SolidColorBrush(Color.FromArgb(90, 0, 176, 255)), 1);
    private static readonly Pen YargCurrentBorderPen = new(new SolidColorBrush(Color.FromArgb(100, 0, 176, 255)), 1);
    private static readonly Pen PitchGuidePen = new(new SolidColorBrush(Color.FromArgb(25, 156, 153, 146)), 1);
    private static readonly Brush PitchLabelBrush = new SolidColorBrush(Color.FromArgb(60, 156, 153, 146));

    // Shared
    private static readonly Pen TickPen = new(new SolidColorBrush(Color.FromArgb(40, 156, 153, 146)), 1);
    private static readonly Brush HeaderTextBrush = new SolidColorBrush(Color.FromRgb(165, 162, 152));

    // Drag overlay
    private static readonly Brush OverlayBg = new SolidColorBrush(Color.FromArgb(200, 22, 22, 21));
    private static readonly Brush OverlayFg = new SolidColorBrush(Color.FromRgb(227, 222, 211));
    private static readonly Brush OverlayDeltaFg = new SolidColorBrush(Color.FromRgb(0, 200, 120));

    // Per-voice accent colors (future block tint + active fill)
    // V0 already uses FutureBrush / CurrentFillBrush above.
    // V1 = red family, V2 = gold family — matching toolbar button colors.
    private static readonly Brush V1FutureBrush     = new SolidColorBrush(Color.FromRgb(80, 45, 45));
    private static readonly Brush V1CurrentFillBrush = new SolidColorBrush(Color.FromRgb(220, 70, 70));
    private static readonly Pen   V1BorderPen = new(new SolidColorBrush(Color.FromArgb(80, 220, 80, 80)), 1);
    private static readonly Brush V2FutureBrush      = new SolidColorBrush(Color.FromRgb(72, 62, 28));
    private static readonly Brush V2CurrentFillBrush  = new SolidColorBrush(Color.FromRgb(230, 185, 40));
    private static readonly Pen   V2BorderPen         = new(new SolidColorBrush(Color.FromArgb(80, 230, 190, 60)), 1);
    private static readonly Brush V3FutureBrush      = new SolidColorBrush(Color.FromRgb(28, 66, 42));
    private static readonly Brush V3CurrentFillBrush  = new SolidColorBrush(Color.FromRgb(80, 210, 120));
    private static readonly Pen   V3BorderPen         = new(new SolidColorBrush(Color.FromArgb(80, 100, 230, 140)), 1);

    static VocalHighwayControl()
    {
        BgBrush.Freeze();
        LaneBrush.Freeze();
        OverdriveBrush.Freeze();
        OverdriveTextBrush.Freeze();
        CursorPen.Freeze();
        CursorGlowPen.Freeze();
        FutureBrush.Freeze();
        FutureTextBrush.Freeze();
        CurrentBrush.Freeze();
        CurrentFillBrush.Freeze();
        PastBrush.Freeze();
        PastTextBrush.Freeze();
        SyllableBorderPen.Freeze();
        CurrentBorderPen.Freeze();
        YargFutureBrush.Freeze();
        YargCurrentBrush.Freeze();
        YargCurrentFillBrush.Freeze();
        YargPastBrush.Freeze();
        YargNoteBorderPen.Freeze();
        YargCurrentBorderPen.Freeze();
        PitchGuidePen.Freeze();
        PitchLabelBrush.Freeze();
        TickPen.Freeze();
        HeaderTextBrush.Freeze();
        OverlayBg.Freeze();
        OverlayFg.Freeze();
        OverlayDeltaFg.Freeze();
        V1FutureBrush.Freeze();
        V1CurrentFillBrush.Freeze();
        V1BorderPen.Freeze();
        V2FutureBrush.Freeze();
        V2CurrentFillBrush.Freeze();
        V2BorderPen.Freeze();
        V3FutureBrush.Freeze();
        V3CurrentFillBrush.Freeze();
        V3BorderPen.Freeze();
    }

    // ── Rendering ──────────────────────────────────────────────────────

    // ── Voice-brush helpers ───────────────────────────────────────────

    /// <summary>
    /// Returns the (futureTint, activeFill, borderPen) brushes for a voice.
    /// V0 uses the default blue palette; V1 = red; V2 = gold.
    /// </summary>
    private static (Brush future, Brush fill, Pen border) VoiceBrushes(VoiceId voice) => voice switch
    {
        Models.VoiceId.Harmony1 => (V1FutureBrush, V1CurrentFillBrush, V1BorderPen),
        Models.VoiceId.Harmony2 => (V2FutureBrush, V2CurrentFillBrush, V2BorderPen),
        Models.VoiceId.Harmony3 => (V3FutureBrush, V3CurrentFillBrush, V3BorderPen),
        _                       => (FutureBrush,   CurrentFillBrush,   CurrentBorderPen)
    };

    private const double WindowSeconds = 5.0;
    private const double SyllableHeight = 28.0;
    private const double SyllableMargin = 2.0;
    private const double MinSyllableWidth = 8.0;

    // YARG pitch range
    private const int PitchMin = 36;  // C2
    private const int PitchMax = 84;  // C6
    private const int PitchRange = PitchMax - PitchMin;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        // Clip to bounds
        var clipRect = new Rect(0, 0, w, h);
        var clipGeometry = new RectangleGeometry(clipRect);
        clipGeometry.Freeze();
        dc.PushClip(clipGeometry);

        dc.DrawRectangle(BgBrush, null, clipRect);

        if (HighwayMode == HighwayMode.Yarg)
            RenderYargMode(dc, w, h);
        else
            RenderRawMode(dc, w, h);

        dc.Pop(); // balance PushClip
    }

    // ── Raw Mode ──────────────────────────────────────────────────────

    private void RenderRawMode(DrawingContext dc, double w, double h)
    {
        double centerX = w / 2.0;
        double scale = PixelsPerSecond;
        double currentMs = CurrentTimeMs;
        double panOffsetMs = _panOffsetPixels / scale * 1000.0;
        double viewCenterMs = currentMs - panOffsetMs;
        double viewCenterSec = viewCenterMs / 1000.0;

        // Lane background strip
        double laneY = (h - SyllableHeight) / 2.0;
        dc.DrawRectangle(LaneBrush, null, new Rect(0, laneY - 4, w, SyllableHeight + 8));

        // Tick marks
        DrawTickMarks(dc, w, h, centerX, viewCenterSec, scale);

        // Header
        DrawMovedLabel(dc, w);

        var events = Events;
        if (events is null || events.Count == 0)
        {
            DrawCursor(dc, centerX, h, currentMs, viewCenterMs, scale);
            DrawDragOverlay(dc, w, h, currentMs);
            return;
        }

        double windowMs = WindowSeconds * 1000.0;
        double minMs = viewCenterMs - windowMs;
        double maxMs = viewCenterMs + windowMs;

        // Find the current event index (last event whose time <= currentMs)
        int currentIdx = -1;
        for (int i = 0; i < events.Count; i++)
        {
            double evMs = MainViewModel.ParseTimeToMs(events[i].FormattedTime);
            if (evMs <= currentMs)
                currentIdx = i;
            else
                break;
        }

        // Render syllable rectangles
        for (int i = 0; i < events.Count; i++)
        {
            double evMs = MainViewModel.ParseTimeToMs(events[i].FormattedTime);
            if (evMs > maxMs) break;

            double endMs;
            if (i < events.Count - 1)
                endMs = MainViewModel.ParseTimeToMs(events[i + 1].FormattedTime);
            else
                endMs = evMs + 500;

            if (endMs < minMs) continue;

            double xStart = centerX + (evMs - viewCenterMs) / 1000.0 * scale;
            double xEnd = centerX + (endMs - viewCenterMs) / 1000.0 * scale;
            double syllableW = Math.Max(MinSyllableWidth, xEnd - xStart - SyllableMargin);

            if (xStart + syllableW < 0 || xStart > w) continue;

            var rect = new Rect(xStart, laneY, syllableW, SyllableHeight);
            var (voiceFuture, voiceFill, voiceBorder) = VoiceBrushes(events[i].Voice);

            if (i == currentIdx)
            {
                dc.DrawRectangle(CurrentBrush, voiceBorder, rect);

                double duration = endMs - evMs;
                double elapsed = currentMs - evMs;
                double fraction = duration > 0 ? Math.Clamp(elapsed / duration, 0, 1) : 1;
                double fillW = syllableW * fraction;
                if (fillW > 0)
                {
                    var fillRect = new Rect(xStart, laneY, fillW, SyllableHeight);
                    dc.DrawRectangle(voiceFill, null, fillRect);
                }

                DrawSyllableText(dc, events[i].Text, rect, CurrentTextBrush, 13);
            }
            else if (evMs < currentMs)
            {
                dc.DrawRectangle(PastBrush, null, rect);
                DrawSyllableText(dc, events[i].Text, rect, PastTextBrush, 11);
            }
            else
            {
                dc.DrawRectangle(voiceFuture, voiceBorder, rect);
                DrawSyllableText(dc, events[i].Text, rect, FutureTextBrush, 12);
            }
        }

        DrawCursor(dc, centerX, h, currentMs, viewCenterMs, scale);
        DrawDragOverlay(dc, w, h, currentMs);
    }

    // ── YARG Mode ─────────────────────────────────────────────────────

    private void RenderYargMode(DrawingContext dc, double w, double h)
    {
        double centerX = w / 2.0;
        double scale = PixelsPerSecond;
        double currentMs = CurrentTimeMs;
        double panOffsetMs = _panOffsetPixels / scale * 1000.0;
        double viewCenterMs = currentMs - panOffsetMs;
        double viewCenterSec = viewCenterMs / 1000.0;

        // Margins for pitch area
        const double topMargin = 22.0;
        const double bottomMargin = 18.0;
        double pitchAreaTop = topMargin;
        double pitchAreaHeight = h - topMargin - bottomMargin;
        if (pitchAreaHeight < 20) pitchAreaHeight = 20;

        // Pitch guide lines
        DrawPitchGuides(dc, w, pitchAreaTop, pitchAreaHeight);
        DrawOverdrive(dc, w, pitchAreaTop, pitchAreaHeight, centerX, viewCenterMs, scale);

        // Tick marks
        DrawTickMarks(dc, w, h, centerX, viewCenterSec, scale);

        // Header
        DrawMovedLabel(dc, w);

        var notes = VocalNotes;
        if (notes is null || notes.Count == 0)
        {
            DrawCursor(dc, centerX, h, currentMs, viewCenterMs, scale);
            DrawDragOverlay(dc, w, h, currentMs);
            return;
        }

        double windowMs = WindowSeconds * 1000.0;
        double minMs = viewCenterMs - windowMs;
        double maxMs = viewCenterMs + windowMs;

        double semitoneH = pitchAreaHeight / PitchRange;
        double noteBarH = Math.Max(2, semitoneH - 1);

        // Find current note (start <= currentMs and end > currentMs)
        int currentIdx = -1;
        for (int i = 0; i < notes.Count; i++)
        {
            if (notes[i].StartMs <= currentMs && notes[i].EndMs > currentMs)
            {
                currentIdx = i;
                break;
            }
        }

        // Slides: the line the game draws between a note and the «+» that carries it on
        double MidY(int pitch) => pitchAreaTop + (1.0 - (double)(Math.Clamp(pitch, PitchMin, PitchMax) - PitchMin) / PitchRange) * (pitchAreaHeight - noteBarH) + noteBarH / 2;
        foreach (var voice in notes.Where(n => n.EndMs > minMs - 4000 && n.StartMs < maxMs + 4000).GroupBy(n => n.Voice))
            foreach (var (p, n) in Services.VocalSlides.Pairs(voice, n => n.StartMs, n => n.Text))
            {
                double x1 = centerX + (p.EndMs - viewCenterMs) / 1000.0 * scale, x2 = centerX + (n.StartMs - viewCenterMs) / 1000.0 * scale;
                if (x2 < 0 || x1 > w || p.MidiPitch == n.MidiPitch) continue;
                dc.DrawLine(new Pen(n.StartMs <= currentMs ? YargPastBrush : VoiceBrushes(n.Voice).Item1, noteBarH), new Point(x1, MidY(p.MidiPitch)), new Point(x2, MidY(n.MidiPitch)));
            }

        // Render note bars
        for (int i = 0; i < notes.Count; i++)
        {
            var note = notes[i];
            if (note.StartMs > maxMs) break;
            if (note.EndMs < minMs) continue;

            double xStart = centerX + (note.StartMs - viewCenterMs) / 1000.0 * scale;
            double xEnd = centerX + (note.EndMs - viewCenterMs) / 1000.0 * scale;
            double noteW = Math.Max(2, xEnd - xStart);

            if (xStart + noteW < 0 || xStart > w) continue;

            // Y position: higher pitch → higher on screen (lower Y)
            int clampedPitch = Math.Clamp(note.MidiPitch, PitchMin, PitchMax);
            double yNorm = 1.0 - (double)(clampedPitch - PitchMin) / PitchRange;
            double y = pitchAreaTop + yNorm * (pitchAreaHeight - noteBarH);

            var rect = new Rect(xStart, y, noteW, noteBarH);
            var (voiceFuture, voiceFill, voiceBorder) = VoiceBrushes(note.Voice);

            if (i == currentIdx)
            {
                dc.DrawRectangle(YargCurrentBrush, voiceBorder, rect);

                // Progressive fill
                double duration = note.EndMs - note.StartMs;
                double elapsed = currentMs - note.StartMs;
                double fraction = duration > 0 ? Math.Clamp(elapsed / duration, 0, 1) : 1;
                double fillW = noteW * fraction;
                if (fillW > 0)
                    dc.DrawRectangle(voiceFill, null, new Rect(xStart, y, fillW, noteBarH));

                // Text above note — brighter, larger for current
                if (!string.IsNullOrWhiteSpace(note.Text))
                {
                    var ft = CreateFormattedText(note.Text.Trim(), 11, CurrentTextBrush);
                    double textX = xStart + (noteW - ft.Width) / 2;
                    dc.DrawText(ft, new Point(Math.Max(xStart, textX), y - ft.Height - 2));
                }
            }
            else if (note.EndMs <= currentMs)
            {
                dc.DrawRectangle(YargPastBrush, null, rect);
            }
            else
            {
                dc.DrawRectangle(voiceFuture, voiceBorder, rect);

                // Text above note for future notes
                if (!string.IsNullOrWhiteSpace(note.Text) && noteW > 12)
                {
                    var ft = CreateFormattedText(note.Text.Trim(), 9, FutureTextBrush);
                    if (ft.Width > noteW) ft.MaxTextWidth = Math.Max(1, noteW);
                    double textX = xStart + (noteW - ft.Width) / 2;
                    dc.DrawText(ft, new Point(Math.Max(xStart, textX), y - ft.Height - 1));
                }
            }
        }

        DrawCursor(dc, centerX, h, currentMs, viewCenterMs, scale);
        DrawDragOverlay(dc, w, h, currentMs);
    }

    private void DrawPitchGuides(DrawingContext dc, double w, double pitchAreaTop, double pitchAreaHeight)
    {
        // Draw lines at each C note
        for (int pitch = PitchMin; pitch <= PitchMax; pitch++)
        {
            int noteInOctave = pitch % 12;
            if (noteInOctave != 0) continue;

            double yNorm = 1.0 - (double)(pitch - PitchMin) / PitchRange;
            double y = pitchAreaTop + yNorm * pitchAreaHeight;

            dc.DrawLine(PitchGuidePen, new Point(0, y), new Point(w, y));

            int octave = pitch / 12 - 1;
            var ft = CreateFormattedText($"C{octave}", 8, PitchLabelBrush);
            dc.DrawText(ft, new Point(2, y - ft.Height));
        }
    }

    // ── Shared helpers ────────────────────────────────────────────────

    private void DrawCursor(DrawingContext dc, double centerX, double h,
        double currentMs, double viewCenterMs, double scale)
    {
        double cursorX = centerX + (currentMs - viewCenterMs) / 1000.0 * scale;

        // Soft glow behind cursor
        dc.DrawLine(CursorGlowPen, new Point(cursorX, 0), new Point(cursorX, h));
        // Sharp core line
        dc.DrawLine(CursorPen, new Point(cursorX, 0), new Point(cursorX, h));
    }

    /// <summary>
    /// During scrub drag, shows current time and delta from drag start.
    /// </summary>
    private void DrawDragOverlay(DrawingContext dc, double w, double h, double currentMs)
    {
        if (!_isDragging || _isPanning) return;

        double deltaMs = currentMs - _dragStartMs;
        string timeLabel = FormatMs(currentMs);
        string deltaLabel = $"{(deltaMs >= 0 ? "+" : "")}{deltaMs:F0}ms";

        var timeFt = CreateFormattedText(timeLabel, 12, OverlayFg);
        var deltaFt = CreateFormattedText(deltaLabel, 10, OverlayDeltaFg);

        double padX = 6, padY = 3, gap = 2;
        double boxW = Math.Max(timeFt.Width, deltaFt.Width) + padX * 2;
        double boxH = timeFt.Height + deltaFt.Height + gap + padY * 2;
        double boxX = (w - boxW) / 2;
        double boxY = 4;

        dc.DrawRectangle(OverlayBg, null, new Rect(boxX, boxY, boxW, boxH));
        dc.DrawText(timeFt, new Point(boxX + (boxW - timeFt.Width) / 2, boxY + padY));
        dc.DrawText(deltaFt, new Point(boxX + (boxW - deltaFt.Width) / 2, boxY + padY + timeFt.Height + gap));
    }

    private void DrawTickMarks(DrawingContext dc, double w, double h,
        double centerX, double viewCenterSec, double scale)
    {
        int startSec = (int)Math.Floor(viewCenterSec - WindowSeconds);
        int endSec = (int)Math.Ceiling(viewCenterSec + WindowSeconds);

        for (int s = startSec; s <= endSec; s++)
        {
            double x = centerX + (s - viewCenterSec) * scale;
            if (x < 0 || x > w) continue;

            dc.DrawLine(TickPen, new Point(x, 0), new Point(x, h));

            int min = Math.Abs(s) / 60;
            int sec = Math.Abs(s) % 60;
            string label = s < 0 ? $"-{min}:{sec:D2}" : $"{min}:{sec:D2}";
            var ft = CreateFormattedText(label, 9, HeaderTextBrush);
            dc.DrawText(ft, new Point(x - ft.Width / 2, h - ft.Height - 2));
        }
    }

    private static void DrawSyllableText(DrawingContext dc, string text, Rect rect,
        Brush brush, double fontSize)
    {
        string display = text.Trim();
        if (string.IsNullOrEmpty(display)) return;

        var ft = CreateFormattedText(display, fontSize, brush);

        double maxTextW = Math.Max(1, rect.Width - 4);
        if (ft.Width > maxTextW)
            ft.MaxTextWidth = maxTextW;

        double textX = rect.X + (rect.Width - ft.Width) / 2;
        double textY = rect.Y + (rect.Height - ft.Height) / 2;

        dc.DrawText(ft, new Point(Math.Max(rect.X + 2, textX), textY));
    }

    private static string FormatMs(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)t.TotalMinutes}:{t.Seconds:D2}.{t.Milliseconds:D3}";
    }

    private static readonly Typeface CachedTypeface = new("Bahnschrift, Segoe UI");

    private static FormattedText CreateFormattedText(string text, double size, Brush brush)
    {
        return new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            CachedTypeface,
            size,
            brush,
            1.0);
    }
}
