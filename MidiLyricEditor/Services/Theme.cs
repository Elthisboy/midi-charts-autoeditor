using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MidiLyricEditor.Services;

/// <summary>
/// The colours of the program: one of the two palettes of Themes/ (Grafito and Oscuro, same keys) is the first
/// dictionary of the application, and every window refers to it with DynamicResource, so a change shows at once
/// in all of them. The controls that draw (waveform, piano rolls, highways) are «screens»: dark in both themes,
/// with their own frozen brushes, so the theme costs nothing per frame.
/// </summary>
public static class Theme
{
    public const string Grafito = "Grafito", Oscuro = "Oscuro";

    public static string Normalize(string? name) => name == Oscuro ? Oscuro : Grafito;

    /// <summary>The palette in use now.</summary>
    public static string Current { get; private set; } = Grafito;

    public static event Action? Changed;

    /// <summary>Puts the palette in the running program without saving it (the settings are the caller's).</summary>
    public static void Apply(string? name)
    {
        name = Normalize(name);
        if (Application.Current is not { } app) return;
        var palette = new ResourceDictionary { Source = new Uri($"/MidiLyricEditor;component/Themes/{name}.xaml", UriKind.Relative) };
        app.Resources.MergedDictionaries[0] = palette;
        Current = name;
        foreach (Window w in app.Windows) PaintTitleBar(w);
        Changed?.Invoke();
    }

    /// <summary>A colour of the palette, for code that has to ask for it (transparent without an application).</summary>
    public static Brush Brush(string key) => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Transparent;

    // ── the title bar of Windows, in the colour of the program ────────

    private static bool _watching;

    /// <summary>From now on every window that opens gets its title bar painted.</summary>
    public static void WatchWindows()
    {
        if (_watching) return;
        _watching = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) => PaintTitleBar((Window)s)));
    }

    private const int DwmDarkMode = 20, DwmCaptionColor = 35, DwmTextColor = 36;

    private static void PaintTitleBar(Window w)
    {
        try
        {
            var handle = new WindowInteropHelper(w).Handle;
            if (handle == IntPtr.Zero) return;
            int dark = 1;
            _ = DwmSetWindowAttribute(handle, DwmDarkMode, ref dark, sizeof(int));
            if (Brush("Title.Bg") is SolidColorBrush bg) Set(DwmCaptionColor, bg.Color);      // Windows 11; ignored before
            if (Brush("Text.Fg") is SolidColorBrush fg) Set(DwmTextColor, fg.Color);
            void Set(int attribute, Color c)
            {
                int bgr = c.R | c.G << 8 | c.B << 16;
                _ = DwmSetWindowAttribute(handle, attribute, ref bgr, sizeof(int));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* the default title bar */ }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
