using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: measure how far the chart is from the audio along the song and move it back in time.</summary>
public partial class ResyncWindow : Window
{
    private readonly ResyncViewModel _vm;

    public ResyncWindow(ResyncViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        _vm.Finished += Close;
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(ResyncViewModel.Plot)) Draw(); };
        Loaded += (_, _) => _ = _vm.AnalyzeAsync();
    }

    private void OnPlotSizeChanged(object sender, SizeChangedEventArgs e) => Draw();

    /// <summary>The measured points (time → lag) and the line that will be applied.</summary>
    private void Draw()
    {
        PlotCanvas.Children.Clear();
        double w = PlotCanvas.ActualWidth, h = PlotCanvas.ActualHeight;
        if (_vm.Analysis is not { Usable: true } a || w < 20 || h < 20) return;

        double t0 = 0, t1 = Math.Max(a.Points[^1].AtMs, a.Rejected.Count > 0 ? a.Rejected.Max(p => p.AtMs) : 0) + 6000;
        var line = Enumerable.Range(0, 101).Select(i => t0 + (t1 - t0) * i / 100.0).Select(t => (t, _vm.LagAt(t))).ToList();
        var values = a.Points.Select(p => p.LagMs).Concat(line.Select(p => p.Item2)).Append(0).ToList();
        double lo = values.Min(), hi = values.Max();
        double pad = Math.Max(10, (hi - lo) * 0.15);
        lo -= pad; hi += pad;

        double X(double t) => 8 + (w - 16) * (t - t0) / (t1 - t0);
        double Y(double lag) => 6 + (h - 12) * (hi - lag) / (hi - lo);

        var faint = (Brush)FindResource("Text.Faint");
        var dim = (Brush)FindResource("Text.Dim");
        var accent = (Brush)FindResource("Accent");

        // zero line and a scale
        PlotCanvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = Y(0), Y2 = Y(0), Stroke = faint, StrokeThickness = 1, StrokeDashArray = [4, 4] });
        AddLabel("0 ms", 4, Y(0) - 14, faint);
        if (Y(0) - 14 > 16) AddLabel($"{hi:+0;-0} ms", 4, 2, faint);
        if (h - 16 - Y(0) > 16) AddLabel($"{lo:+0;-0} ms", 4, h - 16, faint);
        AddLabel(MidiLyricService.FormatMs(t1), w - 44, h - 16, faint);

        foreach (var p in a.Rejected.Where(p => p.LagMs >= lo && p.LagMs <= hi))
            AddDot(X(p.AtMs), Y(p.LagMs), 3, faint);
        foreach (var p in a.Points)
            AddDot(X(p.AtMs), Y(p.LagMs), 5, dim);

        var poly = new Polyline { Stroke = accent, StrokeThickness = 2 };
        foreach (var (t, lag) in line) poly.Points.Add(new Point(X(t), Y(lag)));
        PlotCanvas.Children.Add(poly);
    }

    private void AddDot(double x, double y, double size, Brush brush)
    {
        var dot = new Ellipse { Width = size, Height = size, Fill = brush };
        Canvas.SetLeft(dot, x - size / 2);
        Canvas.SetTop(dot, y - size / 2);
        PlotCanvas.Children.Add(dot);
    }

    private void AddLabel(string text, double x, double y, Brush brush)
    {
        var label = new TextBlock { Text = text, FontSize = 10, Foreground = brush };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        PlotCanvas.Children.Add(label);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy && _vm.Analysis is not null) { e.Cancel = true; return; }      // the chart is being rewritten
        _vm.Cancel();
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
