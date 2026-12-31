using MidiLyricEditor.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MidiLyricEditor.Models;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>
/// Live "nudge a whole voice" tool: every click moves the voice at once, so the user can
/// fix the sync while the song plays. One undo step per voice touched.
/// </summary>
public partial class ShiftVoiceWindow : Window
{
    private readonly MainViewModel _vm;
    private VoiceId _voice;
    private readonly Dictionary<VoiceId, double> _total = [];

    public ShiftVoiceWindow(MainViewModel vm, VoiceId voice)
    {
        InitializeComponent();
        // Space keeps working as play/pause while this window has the focus
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Space && System.Windows.Input.Keyboard.FocusedElement is not System.Windows.Controls.TextBox
                && vm.PlayPauseCommand.CanExecute(null))
            { vm.PlayPauseCommand.Execute(null); e.Handled = true; }
        };
        _vm = vm;
        DataContext = vm;
        SetVoice(voice);
    }

    private void SetVoice(VoiceId voice)
    {
        _voice = voice;
        V0.IsChecked = voice == VoiceId.Main;
        V1.IsChecked = voice == VoiceId.Harmony1;
        V2.IsChecked = voice == VoiceId.Harmony2;
        V3.IsChecked = voice == VoiceId.Harmony3;
        int n = _vm.NotesOf(voice).Count;
        VoiceInfo.Text = n == 0 ? L.T("sin notas") : L.F($"{n} notas");
        RefreshTotal();
    }

    private void RefreshTotal()
    {
        double t = _total.GetValueOrDefault(_voice);
        TotalLabel.Text = $"{t:+0;-0;0} ms";
    }

    private void OnVoiceClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag }) SetVoice((VoiceId)int.Parse(tag));
    }

    private void OnNudge(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !double.TryParse(tag, out var delta)) return;
        if (_vm.NotesOf(_voice).Count == 0) return;
        bool first = !_total.ContainsKey(_voice);
        double before = _vm.NotesOf(_voice).Min(n => n.StartMs);
        _vm.ShiftVoice(_voice, delta, pushUndo: first);
        double applied = _vm.NotesOf(_voice).Min(n => n.StartMs) - before;   // clamped at 0
        _total[_voice] = _total.GetValueOrDefault(_voice) + applied;
        RefreshTotal();
    }

    private void OnRevert(object sender, RoutedEventArgs e)
    {
        if (!_total.TryGetValue(_voice, out var t) || Math.Abs(t) < 0.001) return;
        _vm.ShiftVoice(_voice, -t, pushUndo: false);
        _total[_voice] = 0;
        RefreshTotal();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
