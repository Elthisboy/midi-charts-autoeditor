using System.Windows;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Window: what the game would not like about the vocal chart, and the fixes for it.</summary>
public partial class VocalCheckWindow : Window
{
    public VocalCheckWindow(VocalCheckViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }

    private void OnIssueDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is VocalCheckViewModel vm) vm.GoTo(vm.Selected);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
