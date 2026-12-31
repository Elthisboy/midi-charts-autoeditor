using MidiLyricEditor.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>
/// Instrument Editor window — one editor with two views (timeline / highway).
/// All keyboard shortcuts are handled here in PreviewKeyDown so they work
/// regardless of which child control has focus.
/// </summary>
public partial class InstrumentEditorWindow : Window
{
    private const string ShortcutHelpText =
        "Atajos — Editor de instrumentos\n" +
        "──────────────────────────────────────\n" +
        "Espacio          Reproducir / pausar\n" +
        "Inicio / Fin     Ir al inicio / final\n" +
        "← / →            Mover el cursor un paso de rejilla\n" +
        "Shift+← / →      Mover el cursor ±1 s\n" +
        "F5 / F6          Vista línea de tiempo / highway\n" +
        "F7               Highway en 3D / en 2D (clic en la vista 3D = editar en 2D)\n" +
        "1 – 4            Dificultad Easy / Medium / Hard / Expert\n" +
        "\n" +
        "Clic             Añadir nota (arrastrar = sustain)\n" +
        "Ctrl+clic        Añadir/quitar de la selección\n" +
        "Mayús+clic       Batería en la autopista: poner un bombo\n" +
        "Shift+arrastrar  Selección por caja (línea de tiempo)\n" +
        "Clic derecho     Borrar nota\n" +
        "A / D            Mover selección un paso de rejilla\n" +
        "W / S            Cambiar de carril la selección\n" +
        "H / G            HOPO / nota fantasma\n" +
        "P / O / F        Star Power / solo sobre la selección; fill (batería) en el cursor\n" +
        "Shift+P          Quitar el Star Power / solo / fill bajo el cursor\n" +
        "Supr             Borrar selección\n" +
        "Ctrl+A           Seleccionar todo\n" +
        "Ctrl+C / V / D   Copiar / pegar (en el cursor) / duplicar\n" +
        "Ctrl+Z / Y       Deshacer / rehacer\n" +
        "Ctrl++ / −       Zoom\n" +
        "Ctrl+S           Guardar la canción\n" +
        "Ctrl+Shift+R     Revisar el chart (reglas del juego) y arreglarlo\n" +
        "H/M/E desde X  Rehacer Hard / Medium / Easy a partir del Expert\n" +
        "\n" +
        "Onda de audio: clic / arrastrar = ir a ese punto (casilla «Onda de audio» para ocultarla)\n" +
        "M / S junto a cada pista: silenciar / solo de su audio (igual que el mezclador)\n" +
        "IA junto a cada pista: oír la pista que separó el generador (batería, bajo, guitarra, teclado)\n" +
        "Volúmenes: silenciar y ajustar el volumen de cada pista y el general\n" +
        "Regla: clic = ir a; Shift+arrastrar = región de loop\n" +
        "Rueda: desplazar · Ctrl+rueda: zoom · Shift+rueda: alto de carril";

    public InstrumentEditorWindow(InstrumentEditorViewModel? vm = null)
    {
        InitializeComponent();
        if (vm != null)
        {
            (DataContext as InstrumentEditorViewModel)?.DetachMixer();   // the design-time one XAML created
            DataContext = vm;
        }
        Closed += (_, _) => (DataContext as InstrumentEditorViewModel)?.DetachMixer();

        foreach (var d in InstrumentEditorViewModel.SnapDivisions)
            SnapCombo.Items.Add(new ComboBoxItem { Content = InstrumentEditorViewModel.DivisionLabel(d), Tag = d });
        SyncSnapCombo();
        if (DataContext is InstrumentEditorViewModel ivm)
            ivm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(InstrumentEditorViewModel.SnapDivision)) SyncSnapCombo(); };

        PreviewKeyDown += OnPreviewKeyDown;
        WaveformBar.SeekRequested += f =>
        {
            if (DataContext is InstrumentEditorViewModel v) v.Seek(f * v.SongEndMs);
        };
        Loaded += (_, _) =>
        {
            TimelineControl.Focus();
            if (DataContext is InstrumentEditorViewModel v && v.OpenCheckOnShow)
            {
                v.OpenCheckOnShow = false;
                OpenCheck();
            }
        };
        if (DataContext is InstrumentEditorViewModel evm)
        {
            evm.CheckRequested += OpenCheck;
            evm.ReduceRequested += OnReduceRequested;
        }
    }

    private InstrumentCheckWindow? _check;

    /// <summary>The check sits next to the editor (not modal); a second request brings it to the front.</summary>
    private void OpenCheck()
    {
        if (DataContext is not InstrumentEditorViewModel vm) return;
        if (_check is { IsLoaded: true })
        {
            _check.Activate();
            return;
        }
        _check = new InstrumentCheckWindow(new InstrumentCheckViewModel(vm)) { Owner = this };
        _check.Closed += (_, _) => _check = null;
        _check.Show();
    }

    private void OnReduceMenu(object sender, RoutedEventArgs e)
    {
        if (ReduceButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = ReduceButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.DataContext = DataContext;
        menu.IsOpen = true;
    }

    /// <summary>Asks before replacing difficulties that already have notes, then rebuilds them.</summary>
    private void OnReduceRequested(bool all)
    {
        if (DataContext is not InstrumentEditorViewModel vm) return;
        if (vm.ReduceQuestion(all) is { } question &&
            MessageBox.Show(this, question, L.T("Hard / Medium / Easy desde Expert"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        vm.ReduceDifficulties(all);
    }

    private bool _syncingSnap;

    private void SyncSnapCombo()
    {
        if (DataContext is not InstrumentEditorViewModel vm) return;
        _syncingSnap = true;
        for (int i = 0; i < SnapCombo.Items.Count; i++)
            if ((SnapCombo.Items[i] as ComboBoxItem)?.Tag is int d && d == vm.SnapDivision) { SnapCombo.SelectedIndex = i; break; }
        _syncingSnap = false;
    }

    private void OnSnapChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSnap || DataContext is not InstrumentEditorViewModel vm) return;
        if (SnapCombo.SelectedItem is ComboBoxItem { Tag: int d }) vm.SnapDivision = d;
        Keyboard.Focus(vm.IsHighwayView ? HighwayControl : TimelineControl);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not InstrumentEditorViewModel vm) return;
        bool typing = Keyboard.FocusedElement is TextBox;
        bool ctrl  = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.R when shift: vm.CheckCommand.Execute(null); break;
                case Key.S: vm.RequestSave(); break;
                case Key.Z: vm.UndoCommand.Execute(null); break;
                case Key.Y: vm.RedoCommand.Execute(null); break;
                case Key.A when !typing: vm.SelectAll(); break;
                case Key.C when !typing: vm.CopySelected(); break;
                case Key.V when !typing: vm.Paste(); break;
                case Key.D when !typing: vm.DuplicateSelected(); break;
                case Key.OemPlus or Key.Add:      vm.ZoomInCommand.Execute(null); break;
                case Key.OemMinus or Key.Subtract: vm.ZoomOutCommand.Execute(null); break;
                default: return;
            }
            e.Handled = true;
            return;
        }

        if (typing) return;

        switch (e.Key)
        {
            case Key.Space:
                if (!e.IsRepeat) vm.Playback?.PlayPauseCommand.Execute(null);
                break;
            case Key.Home: vm.Seek(0); break;
            case Key.End:  vm.Seek(vm.SongEndMs); break;
            case Key.Left:  if (shift) vm.SeekRelative(-1000); else vm.SeekStep(-1); break;
            case Key.Right: if (shift) vm.SeekRelative(+1000); else vm.SeekStep(+1); break;
            case Key.A: vm.NudgeSelected(-1, pushUndo: !e.IsRepeat); break;
            case Key.D: vm.NudgeSelected(+1, pushUndo: !e.IsRepeat); break;
            case Key.W: if (!e.IsRepeat) vm.ShiftLane(vm.IsHighwayView ? +1 : -1); break;
            case Key.S: if (!e.IsRepeat) vm.ShiftLane(vm.IsHighwayView ? -1 : +1); break;
            case Key.H: if (!e.IsRepeat) vm.ToggleHopoCommand.Execute(null); break;
            case Key.G: if (!e.IsRepeat) vm.ToggleGhostCommand.Execute(null); break;
            case Key.P: if (!e.IsRepeat) (shift ? vm.RemovePhraseHereCommand : vm.StarPowerSelectionCommand).Execute(null); break;   // star Power
            case Key.O: if (!e.IsRepeat) vm.SoloSelectionCommand.Execute(null); break;
            case Key.F: if (!e.IsRepeat) vm.FillHereCommand.Execute(null); break;
            case Key.Delete or Key.Back: vm.DeleteSelected(); break;
            case Key.Escape: vm.ClearSelection(); break;
            case Key.F5: vm.View = InstrumentView.Timeline; break;
            case Key.F6: vm.View = InstrumentView.Highway; break;
            case Key.F7: if (!e.IsRepeat && vm.IsHighwayView) vm.Highway3D = !vm.Highway3D; break;
            case Key.D1 or Key.NumPad1: vm.ActiveDifficulty = Models.Difficulty.Easy; break;
            case Key.D2 or Key.NumPad2: vm.ActiveDifficulty = Models.Difficulty.Medium; break;
            case Key.D3 or Key.NumPad3: vm.ActiveDifficulty = Models.Difficulty.Hard; break;
            case Key.D4 or Key.NumPad4: vm.ActiveDifficulty = Models.Difficulty.Expert; break;
            case Key.F1:
                new HelpWindow(L.T("Atajos — Editor de instrumentos"), ShortcutHelpText) { Owner = this }.ShowDialog();
                break;
            default: return;
        }
        e.Handled = true;
    }
}
