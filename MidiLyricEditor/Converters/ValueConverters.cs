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

/// <summary>
/// What an AI engine does, without its measurements (the whole text is the tooltip). What it downloads, what it
/// needs and the credits always stay.
/// </summary>
public class ShortHintConverter : IValueConverter
{
    public static string Shorten(string text)
    {
        var kept = new List<string>();
        foreach (var part in text.Split(". ", StringSplitOptions.RemoveEmptyEntries))
        {
            var s = part.TrimEnd('.');
            if (!s.Contains('%')) { kept.Add(s); continue; }
            int colon = s.IndexOf(':');
            if (kept.Count == 0 && colon > 0 && !s[..colon].Contains('%')) kept.Add(s[..colon]);
        }
        return kept.Count == 0 ? text : string.Join(". ", kept) + ".";
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is string s ? Shorten(s) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Maps <see cref="ViewModels.ToastKind"/> to the toast background brush.</summary>
public class ToastBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is ViewModels.ToastKind k
            ? k switch { ViewModels.ToastKind.Success => Services.Theme.Brush("Toast.Success"), ViewModels.ToastKind.Error => Services.Theme.Brush("Toast.Error"), _ => Services.Theme.Brush("Toast.Info") }
            : Services.Theme.Brush("Toast.Info");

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

/// <summary>True → Collapsed, false → Visible.</summary>
public class InverseBoolToVisConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
