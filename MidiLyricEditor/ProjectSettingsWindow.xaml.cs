using System.Windows;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: edit the loaded song's song.ini (credits, timing, difficulties) in place.</summary>
public partial class ProjectSettingsWindow : Window
{
    public ProjectSettingsWindow(ProjectSettingsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Saved += Close;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
