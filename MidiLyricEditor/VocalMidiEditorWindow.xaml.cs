using MidiLyricEditor.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

public partial class VocalMidiEditorWindow : Window
{
    private PianoRollNote? _editingNote;

    public VocalMidiEditorWindow(PianoRollViewModel? vm = null)
    {
        InitializeComponent();
        if (vm != null) DataContext = vm;

        foreach (var d in InstrumentEditorViewModel.SnapDivisions)
            SnapCombo.Items.Add(new ComboBoxItem { Content = InstrumentEditorViewModel.DivisionLabel(d), Tag = d });
        SyncSnapCombo();

        if (DataContext is PianoRollViewModel prVm)
        {
            prVm.ConfirmRequested = msg =>
                MessageBox.Show(this, msg, L.T("Confirmar"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;
            prVm.LyricEditRequested += BeginLyricEdit;
            prVm.EnsureVisibleRequested += n => Roll.EnsureVisible(n);
            prVm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PianoRollViewModel.SnapDivision)) SyncSnapCombo();
                // Keep the floating editor glued to its note while scrolling / zooming.
                if (_editingNote != null && e.PropertyName is nameof(PianoRollViewModel.ScrollOffsetMs)
                    or nameof(PianoRollViewModel.ScrollOffsetPitch) or nameof(PianoRollViewModel.HorizontalZoom)
                    or nameof(PianoRollViewModel.VerticalZoom))
                    PositionLyricBox();
            };
        }

        LyricBox.PreviewKeyDown += OnLyricBoxKeyDown;
        LyricBox.LostKeyboardFocus += (_, _) => { if (_editingNote != null) CommitLyricEdit(moveTo: 0); };
        PreviewKeyDown += OnPreviewKeyDown;
        WaveformBar.SeekRequested += f =>
        {
            if (DataContext is PianoRollViewModel v) v.Seek(f * v.SongEndMs);
        };
        Loaded += (_, _) => Roll.Focus();
    }

    // ── Snap combo ────────────────────────────────────────────────────

    private bool _syncingSnap;

    private void SyncSnapCombo()
    {
        if (DataContext is not PianoRollViewModel vm) return;
        _syncingSnap = true;
        for (int i = 0; i < SnapCombo.Items.Count; i++)
            if ((SnapCombo.Items[i] as ComboBoxItem)?.Tag is int d && d == vm.SnapDivision) { SnapCombo.SelectedIndex = i; break; }
        _syncingSnap = false;
    }

    private void OnSnapChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSnap || DataContext is not PianoRollViewModel vm) return;
        if (SnapCombo.SelectedItem is ComboBoxItem { Tag: int d }) vm.SnapDivision = d;
        Roll.Focus();
    }

    private void ShowShortcutsHelp()
    {
        if (DataContext is PianoRollViewModel vm) vm.ShowHelp = !vm.ShowHelp;
    }

    // ── Context menu of the roll ──────────────────────────────────────

    private void OnRollMenuOpened(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PianoRollViewModel vm) return;
        int n = vm.SelectedCount;
        RollMenuHeader.Header = Roll.LastRightClickNote is { } note
            ? (n > 1 ? L.F($"{n} notas seleccionadas") : $"«{(note.Lyric.Length > 0 ? note.Lyric : L.T("sin letra"))}» · {PianoRollViewModel.PitchName(note.Pitch)} · {Services.MidiLyricService.FormatMs(note.StartMs)}")
            : $"{Services.MidiLyricService.FormatMs(Math.Max(0, vm.SnapTime(Roll.LastRightClickMs)))} · {PianoRollViewModel.PitchName(Roll.LastRightClickPitch)}";
    }

    private void OnRollMenuPlayHere(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PianoRollViewModel vm) return;
        double t = Roll.LastRightClickNote is { } n ? n.StartMs : Roll.LastRightClickMs;
        vm.Seek(Math.Max(0, t - 300));
        if (vm.Playback is { IsPlaying: false }) vm.Playback.PlayPauseCommand.Execute(null);
    }

    private void OnRollMenuSplitHere(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PianoRollViewModel vm) return;
        if (Roll.LastRightClickNote is { } n && Roll.LastRightClickMs > n.StartMs + 20 && Roll.LastRightClickMs < n.EndMs - 20)
            vm.Seek(Roll.LastRightClickMs);
        vm.SplitAtCursor();
    }

    private void OnRollMenuPasteHere(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PianoRollViewModel vm) return;
        vm.Seek(Math.Max(0, Roll.LastRightClickMs));
        vm.Paste();
    }

    private void OnRollMenuAddHere(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PianoRollViewModel vm) return;
        vm.PushUndo();
        vm.ClearSelection();
        double start = Math.Max(0, vm.SnapTime(Roll.LastRightClickMs));
        var note = vm.CreateNote(start, Roll.LastRightClickPitch, vm.DefaultNoteLengthMs(start));
        vm.RaiseSelectionCommands();
        BeginLyricEdit(note);
    }

    // ── Inline lyric editing ──────────────────────────────────────────

    private void BeginLyricEdit(PianoRollNote note)
    {
        if (DataContext is not PianoRollViewModel vm) return;
        if (_editingNote != null) CommitLyricEdit(moveTo: 0);

        vm.ClearSelection();
        note.IsSelected = true;
        Roll.EnsureVisible(note);
        _editingNote = note;
        LyricBox.Text = note.Lyric;
        LyricBox.Visibility = Visibility.Visible;
        PositionLyricBox();
        LyricBox.Focus();
        LyricBox.SelectAll();
    }

    private void PositionLyricBox()
    {
        if (_editingNote == null) return;
        if (!Roll.TryGetNoteRect(_editingNote, out var r))
        {
            Roll.EnsureVisible(_editingNote);
            if (!Roll.TryGetNoteRect(_editingNote, out r)) return;
        }
        Canvas.SetLeft(LyricBox, Math.Max(0, r.Left));
        Canvas.SetTop(LyricBox, Math.Max(0, r.Top - 1));
        LyricBox.Width = Math.Max(90, Math.Min(r.Width + 40, Roll.ActualWidth - r.Left));
    }

    /// <summary>Applies the typed lyric; moveTo = +1 / −1 continues editing the next / previous note.</summary>
    private void CommitLyricEdit(int moveTo)
    {
        if (_editingNote == null || DataContext is not PianoRollViewModel vm) return;
        var note = _editingNote;
        _editingNote = null;
        vm.SetLyric(note, LyricBox.Text.Trim());
        LyricBox.Visibility = Visibility.Collapsed;

        var next = moveTo != 0 ? vm.NextNote(note, moveTo) : null;
        if (next != null) BeginLyricEdit(next);
        else Roll.Focus();
    }

    private void CancelLyricEdit()
    {
        _editingNote = null;
        LyricBox.Visibility = Visibility.Collapsed;
        Roll.Focus();
    }

    private void OnLyricBoxKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:  CommitLyricEdit(moveTo: 0); e.Handled = true; break;
            case Key.Tab:    CommitLyricEdit(moveTo: (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : +1); e.Handled = true; break;
            case Key.Escape: CancelLyricEdit(); e.Handled = true; break;
        }
    }

    private void OnHarmonyMenuOpened(object sender, RoutedEventArgs e)
    {
        if (DataContext is PianoRollViewModel vm) KeyInfoItem.Header = vm.KeyInfo;
    }

    private void OnCopySelectionToVoice(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PianoRollViewModel vm || sender is not MenuItem { Tag: string t } || !int.TryParse(t, out var v)) return;
        vm.CopySelectedToVoice((VoiceId)v);
    }

    // ── Keyboard shortcuts ────────────────────────────────────────────

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not PianoRollViewModel vm) return;
        bool typing = Keyboard.FocusedElement is TextBox;
        bool ctrl  = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        bool alt   = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

        bool hasSel = vm.SelectedCount > 0;
        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.S: if (_editingNote != null) CommitLyricEdit(0); vm.RequestSave(); break;
                case Key.Z when !typing: vm.UndoCommand.Execute(null); break;
                case Key.Y when !typing: vm.RedoCommand.Execute(null); break;
                case Key.A when !typing: vm.SelectAll(); break;
                case Key.C when !typing: vm.CopySelected(); break;
                case Key.V when !typing: vm.Paste(); break;
                case Key.D when !typing: vm.DuplicateSelected(); break;
                case Key.Left when !typing:  vm.MoveSelected(-10, pushUndo: !e.IsRepeat); break;
                case Key.Right when !typing: vm.MoveSelected(+10, pushUndo: !e.IsRepeat); break;
                case Key.Up when !typing:    vm.TransposeSelected(+12, pushUndo: !e.IsRepeat); break;
                case Key.Down when !typing:  vm.TransposeSelected(-12, pushUndo: !e.IsRepeat); break;
                // Ctrl+1..4 move the selection to V0..V3; with Shift they copy it
                case Key.D1 or Key.NumPad1 when !typing: if (shift) vm.CopySelectedToVoice(VoiceId.Main); else vm.MoveSelectedToVoice(VoiceId.Main); break;
                case Key.D2 or Key.NumPad2 when !typing: if (shift) vm.CopySelectedToVoice(VoiceId.Harmony1); else vm.MoveSelectedToVoice(VoiceId.Harmony1); break;
                case Key.D3 or Key.NumPad3 when !typing: if (shift) vm.CopySelectedToVoice(VoiceId.Harmony2); else vm.MoveSelectedToVoice(VoiceId.Harmony2); break;
                case Key.D4 or Key.NumPad4 when !typing: if (shift) vm.CopySelectedToVoice(VoiceId.Harmony3); else vm.MoveSelectedToVoice(VoiceId.Harmony3); break;
                case Key.OemPlus or Key.Add:       vm.ZoomInCommand.Execute(null); break;
                case Key.OemMinus or Key.Subtract: vm.ZoomOutCommand.Execute(null); break;
                case Key.D0 or Key.NumPad0:        vm.ResetZoomCommand.Execute(null); break;
                default: return;
            }
            e.Handled = true;
            return;
        }

        if (typing) return;

        // Alt+↑ / Alt+↓: one step of the scale (WPF reports Alt+key as Key.System)
        var sys = e.Key == Key.System ? e.SystemKey : e.Key;
        if (alt && hasSel && sys is Key.Up or Key.Down)
        {
            vm.TransposeSelectedDegrees(sys == Key.Up ? +1 : -1, pushUndo: !e.IsRepeat);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Space: if (!e.IsRepeat) vm.Playback?.PlayPauseCommand.Execute(null); break;
            case Key.Home:  vm.Seek(0); break;
            case Key.End:   vm.Seek(vm.SongEndMs); break;
            // Alt + arrows / L: move through the phrases of this voice
            case Key.Left when alt:  if (!e.IsRepeat) vm.GoToPhrase(-1); break;
            case Key.Right when alt: if (!e.IsRepeat) vm.GoToPhrase(+1); break;
            case Key.L when alt:     if (!e.IsRepeat) vm.LoopCurrentPhrase(); break;
            // arrows: with a selection they edit it, otherwise they move the playhead
            case Key.Left:
                if (hasSel) { if (shift) vm.ResizeSelected(-1, pushUndo: !e.IsRepeat); else vm.NudgeSelected(-1, pushUndo: !e.IsRepeat); }
                else if (shift) vm.SeekRelative(-1000); else vm.SeekStep(-1);
                break;
            case Key.Right:
                if (hasSel) { if (shift) vm.ResizeSelected(+1, pushUndo: !e.IsRepeat); else vm.NudgeSelected(+1, pushUndo: !e.IsRepeat); }
                else if (shift) vm.SeekRelative(+1000); else vm.SeekStep(+1);
                break;
            case Key.Up:   if (hasSel) vm.TransposeSelected(shift ? +12 : +1, pushUndo: !e.IsRepeat); else vm.ScrollPitch(-1); break;
            case Key.Down: if (hasSel) vm.TransposeSelected(shift ? -12 : -1, pushUndo: !e.IsRepeat); else vm.ScrollPitch(+1); break;
            case Key.Tab:  vm.SelectNext(shift ? -1 : +1); break;
            case Key.A: vm.NudgeSelected(-1, pushUndo: !e.IsRepeat); break;
            case Key.D: vm.NudgeSelected(+1, pushUndo: !e.IsRepeat); break;
            case Key.W: vm.TransposeSelected(shift ? +12 : +1, pushUndo: !e.IsRepeat); break;
            case Key.S: vm.TransposeSelected(shift ? -12 : -1, pushUndo: !e.IsRepeat); break;
            case Key.X: if (!e.IsRepeat) vm.SplitAtCursor(); break;
            case Key.J: if (!e.IsRepeat) vm.JoinSelected(); break;
            case Key.K: if (!e.IsRepeat) { if (shift) vm.RemoveSlide(); else vm.MakeSlide(); } break;
            case Key.Q: if (!e.IsRepeat) vm.QuantizeSelected(); break;
            case Key.G: if (!e.IsRepeat) vm.SnapToGrid = !vm.SnapToGrid; break;
            case Key.V: if (!e.IsRepeat) vm.Tool = RollTool.Select; break;
            case Key.H: if (!e.IsRepeat) vm.Tool = RollTool.Pan; break;
            case Key.N: if (!e.IsRepeat) vm.Tool = RollTool.Draw; break;
            case Key.I: if (!e.IsRepeat) vm.MagnetToOtherVoices = !vm.MagnetToOtherVoices; break;
            case Key.F: if (!e.IsRepeat) { if (shift) vm.SplitPhraseAtCursor(); else vm.NewPhrase(); } break;
            case Key.OemOpenBrackets:  if (!e.IsRepeat) vm.SetLoopPoint(true); break;
            case Key.OemCloseBrackets: if (!e.IsRepeat) vm.SetLoopPoint(false); break;
            case Key.P: if (!e.IsRepeat) vm.PlaySelection(); break;
            case Key.L: if (!e.IsRepeat) vm.LoopSelection(); break;
            case Key.D1 or Key.NumPad1: vm.IsV0Active = true; break;
            case Key.D2 or Key.NumPad2: vm.IsV1Active = true; break;
            case Key.D3 or Key.NumPad3: vm.IsV2Active = true; break;
            case Key.D4 or Key.NumPad4: vm.IsV3Active = true; break;
            case Key.D5 or Key.NumPad5: vm.IsDualActive = true; break;
            case Key.Delete or Key.Back: vm.DeleteSelected(); break;
            case Key.Escape: if (vm.ShowHelp && !hasSel) vm.ShowHelp = false; else vm.ClearSelection(); break;
            case Key.F2 or Key.Enter:
            {
                var sel = vm.SelectedNotes().Where(vm.IsNoteVisible).MinBy(n => n.StartMs);
                if (sel != null) BeginLyricEdit(sel);
                break;
            }
            case Key.F1: if (!e.IsRepeat) ShowShortcutsHelp(); break;
            default: return;
        }
        e.Handled = true;
    }
}
