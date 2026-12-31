using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Controls;

/// <summary>
/// The sign of a part of the band: microphone, headstocks of guitar and bass, drums and keys. Drawn here, for this
/// program (24 × 24, one colour: the one of the text around it). With no room for it, it is not drawn at all.
/// </summary>
public sealed class PartIcon : FrameworkElement
{
    public static readonly DependencyProperty PartProperty = DependencyProperty.Register(nameof(Part), typeof(object), typeof(PartIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    /// <summary>An <see cref="InstrumentType"/>, a <see cref="VoiceId"/> or the name of the part as it is written.</summary>
    public object? Part { get => GetValue(PartProperty); set => SetValue(PartProperty, value); }

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(PartIcon));
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    public double Size { get; set; } = 18;

    private static Geometry Parse(string data, double angle = 0)
    {
        var g = Geometry.Parse(data).Clone();
        if (angle != 0) g.Transform = new RotateTransform(angle, 12, 12);
        g.Freeze();
        return g;
    }

    // F0 = even-odd: a circle inside a shape is a hole
    private static readonly Geometry Mic = Parse(
        "F0 M7,8 V6.4 A5,5 0 0 1 17,6.4 V8 Z M7,9.5 H17 L15.6,12.4 L14.4,21.5 H9.6 L8.4,12.4 Z M12,13 A1.2,1.2 0 1 0 12,15.4 A1.2,1.2 0 1 0 12,13 Z");
    private static readonly Geometry Guitar = Parse(
        "F0 M9.6,3.6 C10.4,1.2 16.4,0.6 17,4.2 C17.4,7 14.8,7.4 14.6,9.6 L14.2,17 H9.8 L9.2,14 Z M9.8,18.4 H14.2 V23 H9.8 Z " +
        "M5.2,3 H8.4 V4.5 H5.2 Z M5.2,5.2 H8.3 V6.7 H5.2 Z M5.2,7.4 H8.2 V8.9 H5.2 Z M5.2,9.6 H8.1 V11.1 H5.2 Z M5.2,11.8 H8 V13.3 H5.2 Z M5.2,14 H8 V15.5 H5.2 Z", 38);
    private static readonly Geometry Bass = Parse(
        "F0 M8,2.4 L12,1 L16,2.4 L15.4,13 L14.4,17 H9.6 L8.6,13 Z M9.6,18.4 H14.4 V23 H9.6 Z " +
        "M2.6,4 H7 V7.4 H2.6 Z M2.8,9.6 H7.2 V13 H2.8 Z M17,4 H21.4 V7.4 H17 Z M16.8,9.6 H21.2 V13 H16.8 Z " +
        "M10.4,5 A1,1 0 1 0 10.4,7 A1,1 0 1 0 10.4,5 Z M13.6,5 A1,1 0 1 0 13.6,7 A1,1 0 1 0 13.6,5 Z M10.6,10 A1,1 0 1 0 10.6,12 A1,1 0 1 0 10.6,10 Z M13.4,10 A1,1 0 1 0 13.4,12 A1,1 0 1 0 13.4,10 Z");
    private static readonly Geometry Drums = Parse(
        "F0 M12,9.4 A6.6,6.6 0 1 0 12,22.6 A6.6,6.6 0 1 0 12,9.4 Z M12,11 A5,5 0 1 1 12,21 A5,5 0 1 1 12,11 Z M12,12.4 A3.6,3.6 0 1 0 12,19.6 A3.6,3.6 0 1 0 12,12.4 Z " +
        "M12.8,3.4 H19.4 V8.2 H12.8 Z M1,4.6 L10,2.2 L10.4,3.7 L1.4,6.1 Z M4.4,6.8 H5.8 V13 L4.4,15 Z M20,11 H22.4 V21.6 H20 Z");
    private static readonly Geometry Keys = Parse(
        "F0 M1.5,4 H4.6 V13 H6 V20 H1.5 Z M8.2,4 H9.6 V13 H11.3 V20 H7 V13 H8.2 Z M13.8,4 H15.4 V13 H16.8 V20 H12.3 V13 H13.8 Z M19.4,4 H22.5 V20 H17.8 V13 H19.4 Z");

    internal static Geometry? For(object? part) => part switch
    {
        VoiceId => Mic,
        InstrumentType.Guitar => Guitar,
        InstrumentType.Bass => Bass,
        InstrumentType.Drums => Drums,
        InstrumentType.Keys => Keys,
        string s when s.StartsWith("Guitarra", true, CultureInfo.InvariantCulture) || s.StartsWith("Guitar", true, CultureInfo.InvariantCulture) => Guitar,
        string s when s.StartsWith("Bajo", true, CultureInfo.InvariantCulture) || s.StartsWith("Bass", true, CultureInfo.InvariantCulture) => Bass,
        string s when s.StartsWith("Batería", true, CultureInfo.InvariantCulture) || s.StartsWith("Drums", true, CultureInfo.InvariantCulture) => Drums,
        string s when s.StartsWith("Teclado", true, CultureInfo.InvariantCulture) || s.StartsWith("Keys", true, CultureInfo.InvariantCulture) => Keys,
        string s when s.StartsWith("Voz", true, CultureInfo.InvariantCulture) || s.StartsWith("Vocals", true, CultureInfo.InvariantCulture) || s.StartsWith("Voice", true, CultureInfo.InvariantCulture) || s.Contains("armonía", StringComparison.CurrentCultureIgnoreCase) || s.Contains("harmony", StringComparison.CurrentCultureIgnoreCase) => Mic,
        _ => null,
    };

    protected override Size MeasureOverride(Size available) => new(Math.Min(Size, available.Width), Math.Min(Size, available.Height));

    protected override void OnRender(DrawingContext dc)
    {
        if (For(Part) is not { } icon || ActualWidth < Size - 0.5) return;
        double k = Size / 24;
        dc.PushTransform(new MatrixTransform(k, 0, 0, k, ActualWidth - Size, (ActualHeight - Size) / 2));      // at the right end of its room
        dc.DrawGeometry(Foreground, null, icon);
        dc.Pop();
    }
}
