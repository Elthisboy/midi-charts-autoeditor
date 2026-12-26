using System.ComponentModel;
using System.Windows;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: the parts of the song (practice sections), read from the audio or written by hand.</summary>
public partial class SectionsWindow : Window
{
    private readonly SectionsViewModel _vm;

    public SectionsWindow(SectionsViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy) { e.Cancel = true; return; }      // the song is being read
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
