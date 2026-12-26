using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Converters;

/// <summary>
/// Converts a VoiceId to the voice theme color (for text foreground in Voice column).
/// </summary>
public class VoiceForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is VoiceId voice)
        {
            var brush = new SolidColorBrush(VoiceConfig.GetColor(voice));
            brush.Freeze();
            return brush;
        }
        return Brushes.White;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Maps <see cref="ViewModels.ToastKind"/> to the toast background brush.</summary>
public class ToastBrushConverter : IValueConverter
{
    private static readonly Brush Info    = Freeze(Color.FromRgb(0x2A, 0x3A, 0x70));
    private static readonly Brush Success = Freeze(Color.FromRgb(0x1F, 0x5A, 0x3A));
    private static readonly Brush Error   = Freeze(Color.FromRgb(0x7A, 0x2A, 0x2A));

    private static Brush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is ViewModels.ToastKind k
            ? k switch { ViewModels.ToastKind.Success => Success, ViewModels.ToastKind.Error => Error, _ => Info }
            : Info;

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>InstrumentType → the shared <see cref="Services.InstrumentAudio"/> (mute / solo of its stems).</summary>
public class InstrumentAudioConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is InstrumentType t ? Services.InstrumentAudio.For(t) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Instrument → the mute / solo / volume of the stem the chart generator separated for it.</summary>
public class InstrumentAiAudioConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is InstrumentType t ? Services.InstrumentAudio.AiFor(t) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>A song chip's colours by <see cref="Services.PartState"/>: ConverterParameter «bg» or «fg».</summary>
public class PartStateBrushConverter : IValueConverter
{
    private static SolidColorBrush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
    private static readonly SolidColorBrush DoneBg = B(0x1B, 0x36, 0x2A), DoneFg = B(0x86, 0xE0, 0xA8);
    private static readonly SolidColorBrush PartBg = B(0x3A, 0x30, 0x1C), PartFg = B(0xF2, 0xC2, 0x6B);
    private static readonly SolidColorBrush MissBg = B(0x40, 0x22, 0x27), MissFg = B(0xFF, 0x96, 0x96);
    private static readonly SolidColorBrush InfoBg = B(0x24, 0x27, 0x36), InfoFg = B(0xA9, 0xB0, 0xC8);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool bg = (parameter as string) == "bg";
        return value switch
        {
            Services.PartState.Done => bg ? DoneBg : DoneFg,
            Services.PartState.Partial => bg ? PartBg : PartFg,
            Services.PartState.Missing => bg ? MissBg : MissFg,
            _ => bg ? InfoBg : InfoFg,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>True → Collapsed, false → Visible.</summary>
public class InverseBoolToVisConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
