using System.Windows;

namespace MidiLyricEditor;

/// <summary>
/// The keyboard-shortcut sheets (F1), in the app's own theme: a message box turned the
/// aligned columns into wrapped text, which is exactly what a cheat sheet must not do.
/// </summary>
public partial class HelpWindow : Window
{
    public HelpWindow(string title, string text)
    {
        InitializeComponent();
        Title = title;
        Body.Text = text;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
