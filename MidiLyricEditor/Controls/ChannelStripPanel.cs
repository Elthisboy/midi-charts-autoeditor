using System.Windows;
using System.Windows.Controls;

namespace MidiLyricEditor.Controls;

/// <summary>
/// The strip of channels: every child the same width, between <see cref="MinChannel"/> and <see cref="MaxChannel"/>,
/// and the last one («General») with what is left, never less than <see cref="MinLast"/>.
/// </summary>
public sealed class ChannelStripPanel : Panel
{
    public double MinChannel { get; set; } = 118;
    public double MaxChannel { get; set; } = 226;
    public double MinLast { get; set; } = 210;

    private double WidthFor(double total) =>
        InternalChildren.Count < 2 ? 0 : Math.Floor(Math.Clamp((total - MinLast * Math.Clamp(total / 1150, 1, 1.25)) / (InternalChildren.Count - 1), MinChannel, MaxChannel));

    protected override Size MeasureOverride(Size available)
    {
        double total = double.IsInfinity(available.Width) ? 1200 : available.Width, w = WidthFor(total), h = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            bool last = i == InternalChildren.Count - 1;
            InternalChildren[i].Measure(new Size(last ? Math.Max(MinLast, total - w * (InternalChildren.Count - 1)) : w, available.Height));
            h = Math.Max(h, InternalChildren[i].DesiredSize.Height);
        }
        return new Size(total, h);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double w = WidthFor(final.Width), x = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            bool last = i == InternalChildren.Count - 1;
            double width = last ? Math.Max(MinLast, final.Width - x) : w;
            InternalChildren[i].Arrange(new Rect(x, 0, width, final.Height));
            x += width;
        }
        return final;
    }
}
