using System.Windows;
using System.Windows.Media;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>The short tour of the program. Not modal: the steps can be followed while it stays open.</summary>
public partial class TourWindow : Window
{
    public TourWindow(TourViewModel vm, double scale)
    {
        InitializeComponent();
        DataContext = vm;
        // the interface scale, as long as the window fits the screen
        var area = SystemParameters.WorkArea;
        scale = Math.Min(scale, Math.Min((area.Width - 40) / (Root.Width + 40), (area.Height - 60) / (Root.Height + 36)));
        Root.LayoutTransform = new ScaleTransform(scale, scale);
        vm.Finished += Close;
        Loaded += (_, _) => NextButton.Focus();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
