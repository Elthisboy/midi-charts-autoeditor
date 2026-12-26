using System.Windows;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Dialog: create notes.mid + song.ini next to an audio file to start a song from scratch.</summary>
public partial class NewProjectWindow : Window
{
    public SongProject.Result? Result { get; private set; }

    public NewProjectWindow(NewProjectViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Created += r => { Result = r; DialogResult = true; Close(); };
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
