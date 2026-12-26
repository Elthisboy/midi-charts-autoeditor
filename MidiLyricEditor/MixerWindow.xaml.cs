using System.Windows;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Non-modal stem mixer (mute / solo / fader per stem + master).</summary>
public partial class MixerWindow : Window
{
    public MixerWindow(MainViewModel vm)
    {
        InitializeComponent();
        // Space keeps working as play/pause while this window has the focus
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Space && System.Windows.Input.Keyboard.FocusedElement is not System.Windows.Controls.TextBox
                && vm.PlayPauseCommand.CanExecute(null))
            { vm.PlayPauseCommand.Execute(null); e.Handled = true; }
        };
        DataContext = vm;
    }

    /// <summary>Places the window at the bottom-right corner of its owner the first time.</summary>
    public void PlaceNearOwner()
    {
        if (Owner is null) return;
        Loaded += (_, _) =>
        {
            Left = Math.Max(0, Owner.Left + Owner.ActualWidth - ActualWidth - 24);
            Top  = Math.Max(0, Owner.Top + Owner.ActualHeight - ActualHeight - 60);
        };
    }
}
