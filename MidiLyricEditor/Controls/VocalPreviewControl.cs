using MidiLyricEditor.Services;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Controls;

/// <summary>One note of the AI result as the preview draws it.</summary>
public sealed record PreviewNote(double StartMs, double EndMs, int Midi, VoiceId Voice, bool Review, string Text);

/// <summary>
/// Small piano roll of the generated notes (before importing): every voice in its colour, the notes
/// «para revisar» outlined in red, a playhead, and a time span the user drags to pick a part.
/// Wheel = zoom around the mouse, Shift+wheel = scroll, click = listen from there, drag = select.
/// </summary>
public sealed class VocalPreviewControl : FrameworkElement
{
    public static readonly DependencyProperty NotesProperty = DependencyProperty.Register(nameof(Notes),
        typeof(IReadOnlyList<PreviewNote>), typeof(VocalPreviewControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((VocalPreviewControl)d).OnNotes()));

    public static readonly DependencyProperty PlayheadMsProperty = DependencyProperty.Register(nameof(PlayheadMs),
        typeof(double), typeof(VocalPreviewControl),
        new FrameworkPropertyMetadata(-1.0, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((VocalPreviewControl)d).Follow()));

    public static readonly DependencyProperty SelectionStartMsProperty = DependencyProperty.Register(nameof(SelectionStartMs),
        typeof(double), typeof(VocalPreviewControl),
        new FrameworkPropertyMetadata(-1.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty SelectionEndMsProperty = DependencyProperty.Register(nameof(SelectionEndMs),
        typeof(double), typeof(VocalPreviewControl),
        new FrameworkPropertyMetadata(-1.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty IsFollowingProperty = DependencyProperty.Register(nameof(IsFollowing),
        typeof(bool), typeof(VocalPreviewControl), new PropertyMetadata(false));

    public IReadOnlyList<PreviewNote>? Notes { get => (IReadOnlyList<PreviewNote>?)GetValue(NotesProperty); set => SetValue(NotesProperty, value); }
    public double PlayheadMs { get => (double)GetValue(PlayheadMsProperty); set => SetValue(PlayheadMsProperty, value); }
    public double SelectionStartMs { get => (double)GetValue(SelectionStartMsProperty); set => SetValue(SelectionStartMsProperty, value); }
    public double SelectionEndMs { get => (double)GetValue(SelectionEndMsProperty); set => SetValue(SelectionEndMsProperty, value); }
    /// <summary>While true (playing) the view scrolls to keep the playhead visible.</summary>
    public bool IsFollowing { get => (bool)GetValue(IsFollowingProperty); set => SetValue(IsFollowingProperty, value); }

    // ── as the piano roll of the main window ──────────────────────────

    /// <summary>
    /// The main window: starts zoomed in, bars instead of seconds, the syllables above their notes, a drag
    /// moves through the song (there is nothing to select) and a double click opens the editor.
    /// </summary>
    public bool IsBoard { get; set; }

    public static readonly DependencyProperty ActiveVoiceProperty = DependencyProperty.Register(nameof(ActiveVoice), typeof(VoiceId),
        typeof(VocalPreviewControl), new FrameworkPropertyMetadata(VoiceId.Main, FrameworkPropertyMetadataOptions.AffectsRender));
    /// <summary>Board only: the voice whose syllables are written; the others are drawn dimmer.</summary>
    public VoiceId ActiveVoice { get => (VoiceId)GetValue(ActiveVoiceProperty); set => SetValue(ActiveVoiceProperty, value); }

    public static readonly DependencyProperty BarsProperty = DependencyProperty.Register(nameof(Bars), typeof(Services.TempoGrid),
        typeof(VocalPreviewControl), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Services.TempoGrid? Bars { get => (Services.TempoGrid?)GetValue(BarsProperty); set => SetValue(BarsProperty, value); }

    public event Action? OpenRequested;

    private const double BoardMsPerPx = 13;
    private static readonly Brush Fg = Freeze(new SolidColorBrush(Color.FromRgb(230, 227, 217)));
    private static readonly Pen BarPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(70, 168, 165, 156))), 1));

    /// <summary>The user clicked a time: listen from there.</summary>
    public event Action<double>? Seek;

    private static readonly Brush Bg = Freeze(new SolidColorBrush(Color.FromRgb(19, 19, 18)));
    private static readonly Brush RowAlt = Freeze(new SolidColorBrush(Color.FromRgb(25, 25, 23)));
    private static readonly Pen OctavePen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(70, 168, 165, 156))), 1));
    private static readonly Pen SecondPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(28, 147, 144, 137))), 1));
    private static readonly Brush Label = Freeze(new SolidColorBrush(Color.FromRgb(128, 125, 119)));
    private static readonly Pen ReviewPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(255, 70, 70))), 1.5));
    private static readonly Pen PlayPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(255, 90, 60))), 1.5));
    private static readonly Brush SelBrush = Freeze(new SolidColorBrush(Color.FromArgb(45, 90, 150, 255)));
    private static readonly Pen SelPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(170, 120, 170, 255))), 1));
    private static readonly Brush Empty = Freeze(new SolidColorBrush(Color.FromRgb(103, 101, 96)));

    private double _viewStart;          // ms at the left edge
    private double _msPerPx = 50;
    private bool _fitted;
    private int _lo = 48, _hi = 76;
    private Point? _down;
    private double _downMs;
    private bool _dragging;
    private double _downView;

    public VocalPreviewControl()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = Cursors.IBeam;
        SizeChanged += (_, _) => { if (!_fitted) Fit(); InvalidateVisual(); };
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    private double TotalMs => Notes is { Count: > 0 } n ? n.Max(x => x.EndMs) + 1000 : 60_000;

    private void OnNotes()
    {
        if (Notes is { Count: > 0 } n)
        {
            var pitches = n.Select(x => x.Midi).OrderBy(x => x).ToList();
            _lo = Math.Max(36, pitches[0] - 2);
            _hi = Math.Min(84, pitches[^1] + 2);
            if (_hi - _lo < 14) { int mid = (_lo + _hi) / 2; _lo = mid - 7; _hi = mid + 7; }
        }
        // a new result refits; the same song with other options keeps the zoom the user chose
        if (!IsBoard && Math.Abs(TotalMs - _fittedTotal) > 1500 || !_fitted) Fit();
        else InvalidateVisual();
    }

    private double _fittedTotal;

    /// <summary>The whole song across the width.</summary>
    public void Fit()
    {
        if (ActualWidth <= 0) return;
        _fitted = true;
        _fittedTotal = TotalMs;
        _viewStart = 0;
        _msPerPx = IsBoard ? BoardMsPerPx : Math.Max(1, TotalMs / Math.Max(1, ActualWidth - 30));
        if (IsBoard) Follow();
        InvalidateVisual();
    }

    private double X(double ms) => 30 + (ms - _viewStart) / _msPerPx;
    private double Ms(double x) => _viewStart + (x - 30) * _msPerPx;

    private void Follow()
    {
        if (!(IsFollowing || IsBoard) || PlayheadMs < 0 || ActualWidth <= 0) return;
        double x = X(PlayheadMs);
        if (x < 30 || x > ActualWidth - (IsBoard ? 0.12 * ActualWidth : 20))
        {
            _viewStart = Math.Max(0, PlayheadMs - 0.1 * (ActualWidth - 30) * _msPerPx);
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Bg, null, new Rect(0, 0, w, h));
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (Notes is not { Count: > 0 } notes)
        {
            if (IsBoard) return;
            var t = Text(L.T("La vista previa aparece aquí al terminar de generar."), 12, Empty, dpi);
            dc.DrawText(t, new Point((w - t.Width) / 2, (h - t.Height) / 2));
            return;
        }
        double rows = _hi - _lo + 1, rowH = (h - 14) / rows;
        double top = IsBoard ? 16 : 0;                        // room for the syllables of the highest notes
        rowH = (h - 14 - top) / rows;
        double Y(int midi) => top + (_hi - midi) * rowH;
        if (IsBoard) { DrawBoard(dc, notes, w, h, rowH, Y, dpi); return; }

        // rows: the black keys a shade darker, a line and a label on every C
        for (int m = _lo; m <= _hi; m++)
        {
            int pc = ((m % 12) + 12) % 12;
            if (pc is 1 or 3 or 6 or 8 or 10) dc.DrawRectangle(RowAlt, null, new Rect(30, Y(m), w - 30, rowH));
            if (pc == 0)
            {
                dc.DrawLine(OctavePen, new Point(30, Y(m) + rowH), new Point(w, Y(m) + rowH));
                var lab = Text($"C{m / 12 - 1}", 9, Label, dpi);
                dc.DrawText(lab, new Point(2, Y(m) + rowH - lab.Height));
            }
        }
        // time grid every 5 / 10 / 30 s depending on zoom, labelled at the bottom
        double step = _msPerPx < 40 ? 5000 : _msPerPx < 120 ? 10_000 : 30_000;
        for (double t = Math.Floor(_viewStart / step) * step; X(t) < w; t += step)
        {
            if (X(t) < 30) continue;
            dc.DrawLine(SecondPen, new Point(X(t), 0), new Point(X(t), h - 14));
            var lab = Text(TimeSpan.FromMilliseconds(t).ToString(@"m\:ss"), 9, Label, dpi);
            dc.DrawText(lab, new Point(X(t) + 2, h - 13));
        }

        // selection behind the notes
        if (SelectionStartMs >= 0 && SelectionEndMs > SelectionStartMs)
        {
            double a = Math.Max(30, X(SelectionStartMs)), b = Math.Min(w, X(SelectionEndMs));
            if (b > a) dc.DrawRectangle(SelBrush, SelPen, new Rect(a, 0, b - a, h - 14));
        }

        // the lead last so it sits on top of its copies; with a span picked, what is outside it is dimmed
        bool span = SelectionStartMs >= 0 && SelectionEndMs > SelectionStartMs;
        foreach (var voice in notes.GroupBy(n => n.Voice))
        {
            var c = VoiceConfig.GetColor(voice.Key);
            var pen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(200, c.R, c.G, c.B))), Math.Max(1.5, rowH * 0.6)));
            foreach (var (p, n) in Services.VocalSlides.Pairs(voice, n => n.StartMs, n => n.Text))
                if (X(p.EndMs) >= 30 && X(n.StartMs) <= w && p.Midi != n.Midi)
                    dc.DrawLine(pen, new Point(X(p.EndMs) - 1, Y(p.Midi) + rowH / 2), new Point(X(n.StartMs), Y(n.Midi) + rowH / 2));
        }
        foreach (var n in notes.OrderBy(n => n.Voice == VoiceId.Main ? 1 : 0))
        {
            double x0 = X(n.StartMs), x1 = X(n.EndMs);
            if (x1 < 30 || x0 > w) continue;
            if (n.Midi < _lo || n.Midi > _hi) continue;
            var c = VoiceConfig.GetColor(n.Voice);
            bool outside = span && (n.StartMs < SelectionStartMs || n.StartMs >= SelectionEndMs);
            byte a = outside ? (byte)70 : n.Voice == VoiceId.Main ? (byte)255 : (byte)200;
            var fill = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
            fill.Freeze();
            var r = new Rect(Math.Max(30, x0), Y(n.Midi) + 1, Math.Max(2, x1 - Math.Max(30, x0) - 1), Math.Max(2, rowH - 2));
            dc.DrawRoundedRectangle(fill, n.Review ? ReviewPen : null, r, 1.5, 1.5);
            if (r.Width > 26 && rowH >= 9 && n.Text.Length > 0)
            {
                var t = Text(n.Text, Math.Min(10, rowH - 1), Brushes.Black, dpi);
                t.MaxTextWidth = r.Width - 2; t.MaxLineCount = 1; t.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(t, new Point(r.X + 2, r.Y + (r.Height - t.Height) / 2));
            }
        }

        if (PlayheadMs >= 0 && X(PlayheadMs) >= 30 && X(PlayheadMs) <= w)
            dc.DrawLine(PlayPen, new Point(X(PlayheadMs), 0), new Point(X(PlayheadMs), h - 14));
    }

    private static readonly Dictionary<(VoiceId, byte), Brush> VoiceBrushes = [];

    private static Brush VoiceBrush(VoiceId v, byte alpha)
    {
        if (VoiceBrushes.TryGetValue((v, alpha), out var b)) return b;
        var c = VoiceConfig.GetColor(v);
        return VoiceBrushes[(v, alpha)] = Freeze(new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)));
    }

    private void DrawBoard(DrawingContext dc, IReadOnlyList<PreviewNote> notes, double w, double h, double rowH, Func<int, double> y, double dpi)
    {
        for (int m = _lo; m <= _hi; m++)
        {
            if ((((m % 12) + 12) % 12) is 1 or 3 or 6 or 8 or 10) dc.DrawRectangle(RowAlt, null, new Rect(30, y(m), w - 30, rowH));
            if (m % 12 != 0) continue;
            var lab = Text($"C{m / 12 - 1}", 11, Label, dpi);
            dc.DrawText(lab, new Point(5, y(m) + rowH / 2 - lab.Height / 2));
        }
        double from = Math.Max(0, _viewStart), to = Ms(w);
        if (Bars is { } bars)
        {
            double lastLabel = -100;
            foreach (var line in bars.Lines(from, to, 1))
            {
                if (!line.IsBar || X(line.Ms) < 30) continue;
                dc.DrawLine(BarPen, new Point(X(line.Ms), 0), new Point(X(line.Ms), h - 14));
                if (X(line.Ms) - lastLabel < 60) continue;
                lastLabel = X(line.Ms);
                dc.DrawText(Text(line.BarNumber.ToString(), 11, Label, dpi), new Point(lastLabel + 3, h - 14));
            }
        }
        var typeface = new Typeface(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        double noteBar = Math.Clamp(rowH - 1, 4, 14);
        foreach (var voice in notes.GroupBy(n => n.Voice))              // slides: the line the game draws up to the «+»
        {
            var pen = new Pen(VoiceBrush(voice.Key, voice.Key == ActiveVoice ? (byte)255 : (byte)150), Math.Max(2, noteBar * 0.6));
            pen.Freeze();
            foreach (var (p, n) in Services.VocalSlides.Pairs(voice, n => n.StartMs, n => n.Text))
                if (p.Midi != n.Midi && n.EndMs >= from && p.StartMs <= to && X(p.EndMs) >= 30)
                    dc.DrawLine(pen, new Point(X(p.EndMs) - 1, y(p.Midi) + rowH / 2), new Point(X(n.StartMs), y(n.Midi) + rowH / 2));
        }
        double lastText = -100, lastTextY = 0;
        foreach (var n in notes.Where(n => n.EndMs >= from && n.StartMs <= to).OrderBy(n => n.Voice == ActiveVoice ? 1 : 0).ThenBy(n => n.StartMs))
        {
            if (n.Midi < _lo || n.Midi > _hi) continue;
            bool active = n.Voice == ActiveVoice, sung = active && PlayheadMs >= n.StartMs && PlayheadMs < n.EndMs;
            double x0 = Math.Max(30, X(n.StartMs)), width = Math.Max(3, X(n.EndMs) - x0 - 1);
            double noteH = Math.Clamp(rowH - 1, 4, 14), ny = y(n.Midi) + (rowH - noteH) / 2;
            dc.DrawRectangle(sung ? Brushes.White : VoiceBrush(n.Voice, active ? (byte)255 : (byte)150), null, new Rect(x0, ny, width, noteH));
            if (!active || n.Text.Length == 0 || n.Text[0] == '+' || X(n.StartMs) < 24) continue;
            var t = new FormattedText(n.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 13, Fg, dpi);
            double ty = ny - t.Height - 1;
            if (x0 < lastText && Math.Abs(ty - lastTextY) < t.Height) continue;      // zoomed out: no text over text
            dc.DrawText(t, new Point(x0, ty));
            lastText = x0 + t.Width + 2; lastTextY = ty;
        }
        if (PlayheadMs >= 0 && X(PlayheadMs) >= 30 && X(PlayheadMs) <= w)
            dc.DrawLine(PlayPen, new Point(X(PlayheadMs), 0), new Point(X(PlayheadMs), h - 14));
    }

    private FormattedText Text(string s, double size, Brush b, double dpi) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Bahnschrift, Segoe UI"), Math.Max(6, size), b, dpi);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Notes is not { Count: > 0 }) return;
        double x = e.GetPosition(this).X;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            _viewStart = Math.Clamp(_viewStart - e.Delta * _msPerPx, 0, TotalMs);
        else
        {
            double at = Ms(x);
            double fit = TotalMs / Math.Max(1, ActualWidth - 30);
            _msPerPx = Math.Clamp(_msPerPx * (e.Delta > 0 ? 0.8 : 1.25), 2, fit);
            _viewStart = Math.Max(0, at - (x - 30) * _msPerPx);
        }
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Notes is not { Count: > 0 }) return;
        if (IsBoard && e.ClickCount == 2) { _down = null; OpenRequested?.Invoke(); e.Handled = true; return; }
        if (!IsBoard) Focus();
        _down = e.GetPosition(this);
        _downView = _viewStart;
        _downMs = Math.Max(0, Ms(_down.Value.X));
        _dragging = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_down is null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(this);
        if (!_dragging && Math.Abs(p.X - _down.Value.X) < 4) return;
        _dragging = true;
        if (IsBoard)
        {
            _viewStart = Math.Clamp(_downView - (p.X - _down.Value.X) * _msPerPx, 0, TotalMs);
            InvalidateVisual();
            return;
        }
        double ms = Math.Clamp(Ms(p.X), 0, TotalMs);
        SelectionStartMs = Math.Min(_downMs, ms);
        SelectionEndMs = Math.Max(_downMs, ms);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_down is null) return;
        ReleaseMouseCapture();
        if (!_dragging) Seek?.Invoke(_downMs);
        _down = null;
        _dragging = false;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (IsBoard) return;
        // right click: forget the selected span
        SelectionStartMs = -1; SelectionEndMs = -1;
        e.Handled = true;
    }

}
