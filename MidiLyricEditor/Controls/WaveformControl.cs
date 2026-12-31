using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.Controls;

/// <summary>A section of the song on the waveform: where it starts (0..1 of the song) and its name.</summary>
public sealed record WaveSection(double Fraction, string Name);

/// <summary>
/// Lightweight custom control that renders a waveform and a playback cursor.
/// Supports click-to-seek, drag-to-scrub, and hover time preview.
/// </summary>
public class WaveformControl : FrameworkElement
{
    // ── Dependency Properties ──────────────────────────────────────────

    public static readonly DependencyProperty WaveformProperty =
        DependencyProperty.Register(nameof(Waveform), typeof(WaveformData), typeof(WaveformControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ProgressProperty =
        DependencyProperty.Register(nameof(Progress), typeof(double), typeof(WaveformControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LyricMarkersProperty =
        DependencyProperty.Register(nameof(LyricMarkers), typeof(double[]), typeof(WaveformControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SectionsProperty =
        DependencyProperty.Register(nameof(Sections), typeof(IReadOnlyList<WaveSection>), typeof(WaveformControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>The song's sections (Intro, Coro…), drawn as labels along the top.</summary>
    public IReadOnlyList<WaveSection>? Sections
    {
        get => (IReadOnlyList<WaveSection>?)GetValue(SectionsProperty);
        set => SetValue(SectionsProperty, value);
    }

    public static readonly DependencyProperty IsPlayingProperty =
        DependencyProperty.Register(nameof(IsPlaying), typeof(bool), typeof(WaveformControl),
            new FrameworkPropertyMetadata(false));

    public WaveformData? Waveform
    {
        get => (WaveformData?)GetValue(WaveformProperty);
        set => SetValue(WaveformProperty, value);
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public double[]? LyricMarkers
    {
        get => (double[]?)GetValue(LyricMarkersProperty);
        set => SetValue(LyricMarkersProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public static readonly DependencyProperty SeekWhilePlayingProperty =
        DependencyProperty.Register(nameof(SeekWhilePlaying), typeof(bool), typeof(WaveformControl),
            new FrameworkPropertyMetadata(false));

    /// <summary>True: a plain click seeks even during playback (default needs Shift while playing).</summary>
    public bool SeekWhilePlaying
    {
        get => (bool)GetValue(SeekWhilePlayingProperty);
        set => SetValue(SeekWhilePlayingProperty, value);
    }

    // ── Events ────────────────────────────────────────────────────────

    /// <summary>Raised when user clicks or scrubs. Passes fraction 0.0–1.0.</summary>
    public event Action<double>? SeekRequested;

    // ── Hover tracking ───────────────────────────────────────────────

    private double _hoverX = -1;

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        _hoverX = e.GetPosition(this).X;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hoverX = -1;
        InvalidateVisual();
    }

    // ── Mouse handling ────────────────────────────────────────────────

    private bool _isDragging;
    private Point _dragStart;
    private const double DragThreshold = 3.0;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _isDragging = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        _hoverX = pos.X;

        if (!IsMouseCaptured)
        {
            InvalidateVisual();
            return;
        }

        if (!_isDragging)
        {
            if (Math.Abs(pos.X - _dragStart.X) > DragThreshold)
                _isDragging = true;
            else
                return;
        }

        // Scrub: seek follows cursor
        RaiseSeek(pos);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        bool wasDragging = _isDragging;
        _isDragging = false;

        if (IsMouseCaptured)
            ReleaseMouseCapture();

        if (!wasDragging)
        {
            // Click: paused → seek, playing → shift+click to seek
            if (!IsPlaying || SeekWhilePlaying || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                RaiseSeek(e.GetPosition(this));
        }

        e.Handled = true;
    }

    private void RaiseSeek(Point pos)
    {
        double fraction = Math.Clamp(pos.X / ActualWidth, 0, 1);
        SeekRequested?.Invoke(fraction);
    }

    // ── Rendering ──────────────────────────────────────────────────────

    // Playback cursor: red line with soft glow
    private static readonly Pen CursorPen = new(new SolidColorBrush(Color.FromRgb(255, 90, 60)), 2);
    private static readonly Pen CursorGlowPen = new(new SolidColorBrush(Color.FromArgb(50, 255, 90, 60)), 6);

    // Hover cursor
    private static readonly Pen HoverPen = new(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), 1)
        { DashStyle = DashStyles.Dash };

    // Played region tint
    private static readonly Brush PlayedTintBrush = new SolidColorBrush(Color.FromArgb(14, 230, 227, 217));

    private static readonly Pen MarkerPen = new(new SolidColorBrush(Color.FromArgb(60, 240, 165, 49)), 1);
    private static readonly Brush WaveBrush = new SolidColorBrush(Color.FromRgb(131, 128, 119));
    private static readonly Brush WavePlayedBrush = new SolidColorBrush(Color.FromRgb(214, 210, 198));
    private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(19, 19, 18));

    // Time labels
    private static readonly Brush TimeLabelBrush = new SolidColorBrush(Color.FromRgb(165, 162, 152));
    private static readonly Brush HoverLabelBg = new SolidColorBrush(Color.FromArgb(200, 32, 31, 30));
    private static readonly Brush HoverLabelFg = new SolidColorBrush(Color.FromRgb(227, 222, 211));
    private static readonly Pen TimeTickPen = new(new SolidColorBrush(Color.FromArgb(30, 156, 153, 146)), 1);

    private static readonly Typeface CachedTypeface = new("Bahnschrift, Segoe UI");
    private static readonly Pen SectionPen = new(new SolidColorBrush(Color.FromArgb(120, 131, 128, 119)), 1);
    private static readonly Brush SectionLabelBg = new SolidColorBrush(Color.FromArgb(170, 26, 25, 24));
    private static readonly Brush SectionLabelFg = new SolidColorBrush(Color.FromRgb(230, 227, 217));

    static WaveformControl()
    {
        CursorPen.Freeze();
        SectionPen.Freeze();
        SectionLabelBg.Freeze();
        SectionLabelFg.Freeze();
        CursorGlowPen.Freeze();
        HoverPen.Freeze();
        PlayedTintBrush.Freeze();
        MarkerPen.Freeze();
        WaveBrush.Freeze();
        WavePlayedBrush.Freeze();
        BgBrush.Freeze();
        TimeLabelBrush.Freeze();
        HoverLabelBg.Freeze();
        HoverLabelFg.Freeze();
        TimeTickPen.Freeze();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        // Background
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        var data = Waveform;
        if (data is null) return;

        int peakCount = data.Mins.Length;
        if (peakCount == 0) return;
        double midY = h / 2;
        double totalSeconds = data.Duration.TotalSeconds;

        // Time markers along the bottom
        DrawTimeMarkers(dc, w, h, totalSeconds);

        // Playback cursor position
        double cx = Progress * w;

        // Draw waveform — split into played (brighter) and unplayed portions
        double barWidth = Math.Max(1, w / peakCount);
        var playedPen = new Pen(WavePlayedBrush, barWidth);
        var unplayedPen = new Pen(WaveBrush, barWidth);
        playedPen.Freeze();
        unplayedPen.Freeze();

        var playedGeo = new StreamGeometry();
        var unplayedGeo = new StreamGeometry();

        using (var pCtx = playedGeo.Open())
        using (var uCtx = unplayedGeo.Open())
        {
            for (int i = 0; i < peakCount; i++)
            {
                double x = (double)i / peakCount * w;
                double yMin = midY - data.Maxs[i] * midY;
                double yMax = midY - data.Mins[i] * midY;

                var ctx = x <= cx ? pCtx : uCtx;
                ctx.BeginFigure(new Point(x, yMin), false, false);
                ctx.LineTo(new Point(x, yMax), true, false);
            }
        }

        playedGeo.Freeze();
        unplayedGeo.Freeze();
        dc.DrawGeometry(null, playedPen, playedGeo);
        dc.DrawGeometry(null, unplayedPen, unplayedGeo);

        // Played region tint overlay
        if (cx > 0)
            dc.DrawRectangle(PlayedTintBrush, null, new Rect(0, 0, cx, h));

        // Lyric markers
        var markers = LyricMarkers;
        if (markers is not null)
        {
            foreach (double m in markers)
            {
                double mx = m * w;
                dc.DrawLine(MarkerPen, new Point(mx, 0), new Point(mx, h));
            }
        }

        // Sections: a line and the name at the top (a label that would cover the previous one is shortened)
        var sections = Sections;
        if (sections is { Count: > 0 })
        {
            double nextFree = 0;
            for (int i = 0; i < sections.Count; i++)
            {
                double sx = sections[i].Fraction * w;
                double until = i + 1 < sections.Count ? sections[i + 1].Fraction * w : w;
                dc.DrawLine(SectionPen, new Point(sx, 0), new Point(sx, h - 15));
                if (sx < nextFree - 1) continue;
                var ft = new FormattedText(sections[i].Name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                                           CachedTypeface, 13, SectionLabelFg, 1.0)
                {
                    MaxTextWidth = Math.Max(8, until - sx - 6),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
                if (until - sx < 14) continue;
                dc.DrawRectangle(SectionLabelBg, null, new Rect(sx + 1, 1, ft.Width + 6, ft.Height + 2));
                dc.DrawText(ft, new Point(sx + 4, 2));
                nextFree = sx + ft.Width + 8;
            }
        }

        // Hover cursor + time tooltip
        if (_hoverX >= 0 && _hoverX <= w)
        {
            dc.DrawLine(HoverPen, new Point(_hoverX, 0), new Point(_hoverX, h));
            DrawHoverTime(dc, _hoverX, w, h, totalSeconds);
        }

        // Playback cursor with glow
        dc.DrawLine(CursorGlowPen, new Point(cx, 0), new Point(cx, h));
        dc.DrawLine(CursorPen, new Point(cx, 0), new Point(cx, h));
    }

    private static void DrawTimeMarkers(DrawingContext dc, double w, double h, double totalSeconds)
    {
        if (totalSeconds <= 0) return;

        // Choose interval: 1s, 5s, 10s, 30s, 60s depending on zoom
        double pixelsPerSecond = w / totalSeconds;
        double interval = pixelsPerSecond > 40 ? 5
                        : pixelsPerSecond > 15 ? 10
                        : pixelsPerSecond > 5 ? 30
                        : 60;

        for (double t = 0; t <= totalSeconds; t += interval)
        {
            double x = t / totalSeconds * w;
            dc.DrawLine(TimeTickPen, new Point(x, h - 14), new Point(x, h));

            int min = (int)(t / 60);
            int sec = (int)(t % 60);
            var ft = new FormattedText($"{min}:{sec:D2}",
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                CachedTypeface, 11, TimeLabelBrush, 1.0);
            dc.DrawText(ft, new Point(Math.Clamp(x - ft.Width / 2, 3, Math.Max(3, w - ft.Width - 3)), h - 14));
        }
    }

    private static void DrawHoverTime(DrawingContext dc, double hx, double w, double h, double totalSeconds)
    {
        double fraction = hx / w;
        double seconds = fraction * totalSeconds;
        int min = (int)(seconds / 60);
        int sec = (int)(seconds % 60);
        int ms = (int)((seconds % 1) * 1000);

        string label = $"{min}:{sec:D2}.{ms:D3}";
        var ft = new FormattedText(label,
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            CachedTypeface, 13, HoverLabelFg, 1.0);

        double padX = 4, padY = 2;
        double boxW = ft.Width + padX * 2;
        double boxH = ft.Height + padY * 2;

        // Position above cursor, flip if near right edge
        double boxX = hx + 6;
        if (boxX + boxW > w) boxX = hx - boxW - 6;
        double boxY = 4;

        dc.DrawRectangle(HoverLabelBg, null, new Rect(boxX, boxY, boxW, boxH));
        dc.DrawText(ft, new Point(boxX + padX, boxY + padY));
    }
}
