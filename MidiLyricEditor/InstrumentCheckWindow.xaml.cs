using System.Windows;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>
/// Window: what the game would not like about the instrument charts, and the fixes for it. Not modal,
/// so the editor stays usable next to it; the list is redone when it gets the focus back after an edit.
/// </summary>
public partial class InstrumentCheckWindow : Window
{
    public InstrumentCheckWindow(InstrumentCheckViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Activated += (_, _) => vm.RefreshIfStale();
        Closed += (_, _) => vm.Detach();
    }

    private void OnIssueDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is InstrumentCheckViewModel vm) vm.GoToCommand.Execute(null);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
