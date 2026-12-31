using MidiLyricEditor.Services;
using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: put a better copy of the audio in the song folder and keep the chart in sync.</summary>
public partial class ReplaceAudioWindow : Window
{
    private readonly ReplaceAudioViewModel _vm;

    public ReplaceAudioWindow(ReplaceAudioViewModel vm, string? startFolder)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        _vm.BrowseRequested += () => Browse(startFolder);
        _vm.Finished += Close;
    }

    private void Browse(string? startFolder)
    {
        var dialog = new OpenFileDialog
        {
            Title = L.T("Audio nuevo (la misma canción con más calidad)"),
            Filter = ReplaceAudioViewModel.Filter,
            InitialDirectory = startFolder is not null && Directory.Exists(startFolder) ? startFolder : "",
        };
        if (dialog.ShowDialog(this) == true) _vm.SetNewAudio(dialog.FileName);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy) { e.Cancel = true; return; }      // the files are being rewritten
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
