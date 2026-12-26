using System.ComponentModel;
using System.Windows;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: cut the intro and/or the ending of the song (audio and chart together).</summary>
public partial class TrimSongWindow : Window
{
    private readonly TrimSongViewModel _vm;

    public TrimSongWindow(TrimSongViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        _vm.Finished += Close;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy) { e.Cancel = true; return; }      // the files are being rewritten
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
