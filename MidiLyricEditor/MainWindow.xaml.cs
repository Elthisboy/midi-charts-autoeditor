using System.IO;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using System.Threading.Tasks;

namespace MidiLyricEditor;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        // Force submenus to open rightward. Windows exposes a "handedness"
        // setting (Tablet PC / pen settings) that flips MenuDropAlignment
        // to true, causing all submenus to open left — overlapping their
        // parent. There is no public API to override this; the only fix
        // is to reset the private backing field once at startup.
        ForceMenuDropAlignmentRight();

        InitializeComponent();

        // Default to ~1200×800, but shrink on small screens (80 % of work area).
        // The Math.Min cap prevents the window from becoming huge on QHD / 4K displays.
        var workArea = SystemParameters.WorkArea;
        Width  = Math.Min(1500, Math.Max(MinWidth,  workArea.Width  * 0.80));
        Height = Math.Min(870,  Math.Max(MinHeight, workArea.Height * 0.80));
        Left   = workArea.Left + (workArea.Width  - Width)  / 2;
        Top    = workArea.Top  + (workArea.Height - Height) / 2;

        if (DataContext is MainViewModel vm)
        {
            vm.ScrollIntoViewRequested += ScrollHandler;
            vm.CommitEditRequested += CommitEditHandler;
            WireControlEvents(vm);
            WireDeviceMenu(vm);
            SyncHighwayModeButtons(vm.HighwayMode);
        }

        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel old)
            {
                old.ScrollIntoViewRequested -= ScrollHandler;
                old.CommitEditRequested -= CommitEditHandler;
                UnwireControlEvents();
                UnwireDeviceMenu(old);
            }
            if (e.NewValue is MainViewModel @new)
            {
                @new.ScrollIntoViewRequested += ScrollHandler;
                @new.CommitEditRequested += CommitEditHandler;
                WireControlEvents(@new);
                WireDeviceMenu(@new);
            }
        };

        // Shift+Click on a row → seek audio
        LyricGrid.PreviewMouseLeftButtonDown += OnGridPreviewMouseDown;

        // Capture undo snapshot before any cell edit commits
        LyricGrid.BeginningEdit += OnGridBeginningEdit;
        LyricGrid.CellEditEnding += OnGridCellEditEnding;

        // Tab navigation within edit mode
        LyricGrid.PreviewKeyDown += OnGridPreviewKeyDown;

        // Bare-key shortcuts (Space, Enter, A, B, L) — must be suppressed
        // while any TextBox has focus, otherwise you can't type those letters.
        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewKeyUp   += OnWindowPreviewKeyUp;

        // Click outside DataGrid → commit edit, clear focus, re-enable shortcuts
        PreviewMouseLeftButtonDown += OnWindowPreviewMouseLeftButtonDown;

        // "Open with" / drag onto the exe / command line: load the folder or file given.
        Loaded += (_, _) =>
        {
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            if (args.Length == 0 || DataContext is not MainViewModel vm) return;
            var path = args[0];
            if (Directory.Exists(path)) vm.LoadFolder(path);
            else if ((IsMidiFile(path) || IsAudioFile(path)) && File.Exists(path)) vm.LoadMidiFile(path);
        };

        // Never lose work: ask before closing with unsaved changes.
        Closing += (_, e) =>
        {
            if (DataContext is MainViewModel vm)
            {
                CommitEditHandler();
                if (!vm.ConfirmDiscardChanges()) e.Cancel = true;
                else if (_aiInstall is { } install && !install.ConfirmStop()) e.Cancel = true;
            }
        };
    }

    // ── the board: phrases, channels, start screen ────────────────────

    private void OnGoToStart(object sender, RoutedEventArgs e) { if (DataContext is MainViewModel vm) vm.SeekToMs(0); }

    /// <summary>A button that opens its own menu (and gives it the song).</summary>
    private void OnMenuButton(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.DataContext = DataContext;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>The list follows the song; when the user is choosing in it, the selected phrase only has to be in view.</summary>
    private void OnPhraseSelected(object sender, SelectionChangedEventArgs e)
    {
        if (PhraseList.SelectedItem is not { } line || DataContext is not MainViewModel vm) return;
        if (vm.IsPlaying && !vm.AutoFollow) return;
        PhraseList.ScrollIntoView(line);
        // one more after it, to read what comes next
        int next = PhraseList.SelectedIndex + 1;
        if (vm.IsPlaying && next < PhraseList.Items.Count) PhraseList.ScrollIntoView(PhraseList.Items[next]);
    }

    private PhraseLine? LineAt(object source) =>
        source is DependencyObject d && ItemsControl.ContainerFromElement(PhraseList, d) is ListBoxItem { DataContext: PhraseLine line } ? line : null;

    private void OnPhraseClick(object sender, MouseButtonEventArgs e)
    {
        if (LineAt(e.OriginalSource) is { } line && DataContext is MainViewModel vm) vm.GoToPhrase(line);
    }

    private void OnPhraseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LineAt(e.OriginalSource) is not null && DataContext is MainViewModel vm && vm.OpenPhraseEditorCommand.CanExecute(null)) vm.OpenPhraseEditorCommand.Execute(null);
    }

    private void OnVoiceRollOpen()
    {
        if (DataContext is MainViewModel vm && vm.OpenMidiEditorCommand.CanExecute(null)) vm.OpenMidiEditorCommand.Execute(null);
    }

    private void OnLinkKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainViewModel vm || !vm.CreateFromLinkCommand.CanExecute(null)) return;
        vm.CreateFromLinkCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>The parts of a recent song go under its title when there is no room beside it.</summary>
    private void OnRecentListSize(object sender, SizeChangedEventArgs e) => RecentList.Tag = e.NewSize.Width < 760 ? "estrecho" : null;

    /// <summary>In a short window the waveform gives its room to the phrases.</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (info.HeightChanged) WaveRow.Height = new GridLength(info.NewSize.Height < 720 ? 52 : 74);
    }

    private void OnAiChanged() => Dispatcher.BeginInvoke(() => (DataContext as MainViewModel)?.RefreshAiState());

    private void ScrollHandler(object item) => LyricGrid.ScrollIntoView(item);

    // ── grid: right-click menu on the selected syllables ──────────────

    private List<VocalNote> SelectedNotes() =>
        LyricGrid.SelectedItems.OfType<LyricEntryViewModel>().OrderBy(e => e.StartMs).Select(e => e.Note).ToList();

    /// <summary>Right-clicking a row that is not part of the selection selects just that row first.</summary>
    private void OnGridRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject src) return;
        var row = ItemsControl.ContainerFromElement(LyricGrid, src) as DataGridRow;
        if (row is null) return;
        CommitEditHandler();
        if (!row.IsSelected)
        {
            LyricGrid.SelectedItems.Clear();
            row.IsSelected = true;
            LyricGrid.CurrentItem = row.Item;
        }
    }

    private void OnRowMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        int n = LyricGrid.SelectedItems.Count;
        var first = LyricGrid.SelectedItems.OfType<LyricEntryViewModel>().FirstOrDefault();
        var header = menu.Items.OfType<MenuItem>().FirstOrDefault();
        if (header is not null)
            header.Header = n == 1 && first is not null
                ? $"«{first.Text}» ({first.VoiceLabel}, {first.FormattedTime})"
                : L.F($"{n} sílabas seleccionadas");
    }

    private static VoiceId VoiceFromTag(object sender) =>
        sender is MenuItem { Tag: string t } && int.TryParse(t, out var i) ? (VoiceId)i : VoiceId.Main;

    private void OnRowMoveToVoice(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.MoveNotesToVoice(SelectedNotes(), VoiceFromTag(sender));
    }

    private void OnRowCopyToVoice(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.CopyNotesToVoice(SelectedNotes(), VoiceFromTag(sender));
    }

    private void OnRowDelete(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var notes = SelectedNotes();
        if (notes.Count > 1) vm.RemoveNotes(notes);
        else if (vm.RemoveCommand.CanExecute(null)) vm.RemoveCommand.Execute(null);
    }

    private void OnRowPlay(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.PlayFromSelectedCommand.CanExecute(null)) vm.PlayFromSelectedCommand.Execute(null);
    }

    private void CommitEditHandler()
    {
        LyricGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        LyricGrid.CommitEdit(DataGridEditingUnit.Row, true);
        _isEditing = false;
    }

    // ── Bare-key shortcuts (text-input-aware) ─────────────────────────

    /// <summary>
    /// Returns true if the currently focused element is accepting text input
    /// (TextBox, editable ComboBox, DataGrid cell in edit mode).
    /// When true, bare-key shortcuts must not fire.
    /// </summary>
    private static bool IsTextInputActive()
    {
        var focused = Keyboard.FocusedElement;
        return focused is TextBox or RichTextBox
            || (focused is ComboBox cb && cb.IsEditable);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Ctrl + / Ctrl - / Ctrl 0 → highway zoom (not typed anywhere)
        if (Keyboard.Modifiers == ModifierKeys.Control && !IsTextInputActive())
        {
            switch (e.Key)
            {
                case Key.OemPlus or Key.Add:      OnHighwayZoomIn(sender, e);    e.Handled = true; return;
                case Key.OemMinus or Key.Subtract: OnHighwayZoomOut(sender, e);  e.Handled = true; return;
                case Key.D0 or Key.NumPad0:       OnHighwayZoomReset(sender, e); e.Handled = true; return;
            }
        }

        // Let Ctrl/Alt combos through — they're handled by XAML InputBindings
        // and never conflict with typing.
        if (Keyboard.Modifiers is not ModifierKeys.None) return;

        // If a text-input control has focus, do NOT intercept bare keys.
        if (IsTextInputActive()) return;

        if (DataContext is not MainViewModel vm) return;

        switch (e.Key)
        {
            case Key.Space:
                if (vm.PlayPauseCommand.CanExecute(null))
                    vm.PlayPauseCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.A:
                if (vm.LoopSetACommand.CanExecute(null))
                    vm.LoopSetACommand.Execute(null);
                e.Handled = true;
                break;

            case Key.B:
                if (vm.LoopSetBCommand.CanExecute(null))
                    vm.LoopSetBCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.L:
                if (vm.ToggleLoopCommand.CanExecute(null))
                    vm.ToggleLoopCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Delete:
                if (!_isEditing && LyricGrid.SelectedItems.Count > 1)
                {
                    vm.RemoveNotes(SelectedNotes());
                    e.Handled = true;
                }
                else if (!_isEditing && vm.RemoveCommand.CanExecute(null))
                {
                    vm.RemoveCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.F1:
                ShowShortcuts();
                e.Handled = true;
                break;
        }
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e) { }

    // ── Vocal authoring ──────────────────────────────────────────────

    private PhraseEditorWindow? _phraseEditor;

    private void OnOpenPhraseEditorRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (_phraseEditor is { IsLoaded: true })
        {
            _phraseEditor.Activate();
            if (_phraseEditor.DataContext is PhraseEditorViewModel pv) pv.Reload();
            return;
        }
        var voice = vm.VoiceManager.IsHarmonyMode ? vm.VoiceManager.ActiveVoice : VoiceId.Main;
        _phraseEditor = new PhraseEditorWindow(new PhraseEditorViewModel(vm, voice)) { Owner = this };
        _phraseEditor.Closed += (_, _) => _phraseEditor = null;
        _phraseEditor.Show();
    }

    private void OnCopyVoice(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not MenuItem { Tag: string tag }) return;
        var parts = tag.Split(',');
        var from = (VoiceId)int.Parse(parts[0]); var to = (VoiceId)int.Parse(parts[1]);
        if (vm.Notes.Any(n => n.Voice == to) &&
            MessageBox.Show(this, L.F($"{VoiceConfig.GetShortLabel(to)} ya tiene notas. ¿Reemplazarlas con una copia de {VoiceConfig.GetShortLabel(from)}?"),
                L.T("Copiar voz"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        vm.CopyVoice(from, to);
        if (to != VoiceId.Main && !vm.VoiceManager.IsHarmonyMode) vm.VoiceManager.Mode = VoiceMode.Harmony;
    }

    private void OnClearVoice(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not MenuItem { Tag: string tag }) return;
        var voice = (VoiceId)int.Parse(tag);
        if (!vm.Notes.Any(n => n.Voice == voice) && !vm.Phrases.Any(p => p.Voice == voice))
        {
            vm.Notify(L.F($"{VoiceConfig.GetShortLabel(voice)} ya está vacía."), ToastKind.Info);
            return;
        }
        var msg = voice == VoiceId.Main
            ? L.T("¿Borrar todas las notas de V0? (la pista PART VOCALS se conserva vacía)")
            : L.F($"¿Eliminar {VoiceConfig.GetShortLabel(voice)} por completo? Se borran sus notas y frases y, al guardar, la pista {VoiceConfig.GetPrimaryTrackName(voice)} desaparece del archivo (se puede deshacer antes de guardar).");
        if (MessageBox.Show(this, msg, L.T("Eliminar voz"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        vm.ClearVoice(voice);
    }

    // ── Mixer / import / shift windows ────────────────────────────────

    private MixerWindow? _mixer;

    private void OnOpenMixerRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (_mixer is { IsLoaded: true }) { _mixer.Activate(); return; }
        _mixer = new MixerWindow(vm) { Owner = this };
        _mixer.PlaceNearOwner();
        _mixer.Closed += (_, _) => _mixer = null;
        _mixer.Show();
    }

    private void OnImportVocalMidiRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        PlaybackManager.Instance.PauseAll();
        var voice = vm.VoiceManager.IsHarmonyMode ? vm.VoiceManager.ActiveVoice : VoiceId.Main;
        var win = new ImportVocalWindow(new ImportVocalViewModel(vm, voice)) { Owner = this };
        win.ShowDialog();
    }

    private BatchImportWindow? _batch;

    /// <summary>
    /// Archivo → «Limpiar subcarpetas del editor en una biblioteca…»: finds every song that still has
    /// the .mle / original / opus_original subfolders of older versions and moves them out.
    /// </summary>
    private async void OnCleanLibraryRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L.T("Carpeta de canciones (biblioteca de YARG / Clone Hero) que limpiar") };
        if (vm.SongFolder is { } song && Directory.GetParent(song) is { } parent) dlg.InitialDirectory = parent.FullName;
        if (dlg.ShowDialog(this) != true) return;

        Cursor = System.Windows.Input.Cursors.Wait;
        List<string> found;
        try { found = await Task.Run(() => SongData.FindOld(dlg.FolderName)); }
        finally { Cursor = null; }
        if (found.Count == 0)
        {
            vm.Notify(L.T("Ninguna canción de esa carpeta tiene subcarpetas del editor."), ToastKind.Success);
            return;
        }
        var list = string.Join(Environment.NewLine, found.Take(12).Select(f => "  • " + Path.GetFileName(f)));
        if (found.Count > 12) list += L.X("{0}  … y {1} más", Environment.NewLine, found.Count - 12);
        var answer = MessageBox.Show(this,
            L.X("{0} canciones tienen las subcarpetas .mle / original / opus_original de versiones anteriores (YARG avisa de ellas con «Loose chart files halted all traversal…»):{1}{2}{3}{4}{5}¿Moverlas a los datos del editor ({6})? Las canciones no cambian; las versiones y los audios originales siguen disponibles desde «Abrir los datos del editor de esta canción».", found.Count, Environment.NewLine, Environment.NewLine, list, Environment.NewLine, Environment.NewLine, SongData.Root),
            L.T("Limpiar subcarpetas del editor"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        Cursor = System.Windows.Input.Cursors.Wait;
        int files = 0, left = 0;
        try
        {
            await Task.Run(() =>
            {
                foreach (var folder in found)
                {
                    files += SongData.Migrate(folder);
                    if (SongData.NeedsMigration(folder)) left++;
                }
            });
        }
        finally { Cursor = null; }
        vm.Notify(left == 0
            ? L.F($"Listo: {found.Count} canciones limpias ({files} archivos movidos a los datos del editor).")
            : L.F($"{found.Count - left} canciones limpias; en {left} quedó algo que no se pudo mover (mira app.log)."),
            left == 0 ? ToastKind.Success : ToastKind.Error);
    }

    private LibraryWindow? _library;

    private void OnLibraryRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (_library is { IsLoaded: true }) { _library.Activate(); return; }
        var start = vm.SongFolder is { } song && Directory.GetParent(song) is { } parent ? parent.FullName : "";
        _library = new LibraryWindow(new LibraryViewModel(() => vm.SongFolder), start) { Owner = this };
        _library.OpenSongRequested += folder =>
        {
            Activate();
            vm.LoadFolder(folder);          // it asks about unsaved changes itself
        };
        _library.Closed += (_, _) => _library = null;
        _library.Show();
    }

    private AiInstallWindow? _aiInstall;

    private void OnOpenAiInstaller(object sender, RoutedEventArgs e) => ShowAiInstaller();

    /// <summary>«IA → Instalar la IA»: one window; the installation goes on while the user works.</summary>
    public void ShowAiInstaller()
    {
        if (_aiInstall is { IsLoaded: true }) { _aiInstall.Activate(); return; }
        _aiInstall = new AiInstallWindow(new AiInstallViewModel()) { Owner = this };
        _aiInstall.Closed += (_, _) => _aiInstall = null;
        _aiInstall.Show();
    }

    private void OnBatchUltraStarRequested()
    {
        if (_batch is { IsLoaded: true }) { _batch.Activate(); return; }
        _batch = new BatchImportWindow(new BatchImportViewModel()) { Owner = this };
        _batch.Closed += (_, _) => _batch = null;
        _batch.Show();
    }

    /// <summary>The song is being closed or replaced by a new one: the editors of the song close first (they write their edits back).</summary>
    private bool OnSongClosing()
    {
        PlaybackManager.Instance.StopAll();
        foreach (var window in Application.Current.Windows.OfType<Window>()
                     .Where(w => !ReferenceEquals(w, this) && w is not UrlImportWindow and not BatchImportWindow and not LibraryWindow and not AiInstallWindow and not TourWindow).ToList())
            window.Close();
        return !Application.Current.Windows.OfType<Window>()
            .Any(w => !ReferenceEquals(w, this) && w is not UrlImportWindow and not BatchImportWindow and not LibraryWindow and not AiInstallWindow and not TourWindow);
    }

    private UrlImportWindow? _fromUrl;

    private void OnFromUrlRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (_fromUrl is { IsLoaded: true }) { (_fromUrl.DataContext as UrlImportViewModel)?.AddLinks(vm.TakeStartLink()); _fromUrl.Activate(); return; }
        var urlVm = new UrlImportViewModel(vm);
        urlVm.AddLinks(vm.TakeStartLink());
        urlVm.OpenSongRequested += folder => { Activate(); vm.LoadFolder(folder); };
        _fromUrl = new UrlImportWindow(urlVm) { Owner = this };
        _fromUrl.Closed += (_, _) => _fromUrl = null;
        _fromUrl.Show();
    }

    private void OnImportUltraStarRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        PlaybackManager.Instance.PauseAll();
        var voice = vm.VoiceManager.IsHarmonyMode ? vm.VoiceManager.ActiveVoice : VoiceId.Main;
        var win = new ImportUltraStarWindow(new ImportUltraStarViewModel(vm, voice)) { Owner = this };
        win.ShowDialog();
    }

    // ── Replace / trim the song's audio ───────────────────────────────

    private void OnReplaceAudioRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (!CloseEditorsForFileWork()) return;
        var win = new ReplaceAudioWindow(new ReplaceAudioViewModel(vm), vm.SongFolder) { Owner = this };
        win.ShowDialog();
    }

    private void OnImportPartsRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (!CloseEditorsForFileWork()) return;
        var win = new ImportPartsWindow(new ImportPartsViewModel(vm), vm.SongFolder) { Owner = this };
        win.ShowDialog();
    }

    private void OnSectionsRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        var win = new SectionsWindow(new SectionsViewModel(vm)) { Owner = this };
        win.ShowDialog();
    }

    private void OnResyncRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (!CloseEditorsForFileWork()) return;
        var win = new ResyncWindow(new ResyncViewModel(vm)) { Owner = this };
        win.ShowDialog();
    }

    private void OnTrimSongRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (!CloseEditorsForFileWork()) return;
        var win = new TrimSongWindow(new TrimSongViewModel(vm)) { Owner = this };
        win.ShowDialog();
    }

    /// <summary>
    /// The other editors hold the audio files open and Windows does not let an open file be moved,
    /// so they are closed before the song's files get rewritten (their edits reach the model on
    /// close, as always). False when one of them refused to close.
    /// </summary>
    private bool CloseEditorsForFileWork()
    {
        PlaybackManager.Instance.StopAll();
        foreach (var window in Application.Current.Windows.OfType<Window>().Where(w => !ReferenceEquals(w, this)).ToList())
            window.Close();
        var open = Application.Current.Windows.OfType<Window>().Where(w => !ReferenceEquals(w, this)).Select(w => w.Title).ToList();
        if (open.Count == 0) return true;
        MessageBox.Show(this,
            L.X("Para cambiar el audio hay que cerrar las otras ventanas del editor: {0}", string.Join(", ", open)),
            L.T("Audio de la canción"), MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private SongProject.Result? OnNewProjectRequested(string folder, IReadOnlyList<string> audio)
    {
        var win = new NewProjectWindow(new NewProjectViewModel(folder, audio)) { Owner = this };
        return win.ShowDialog() == true ? win.Result : null;
    }

    private void OnAppSettingsRequested()
    {
        var win = new AppSettingsWindow { Owner = this };
        win.ShowDialog();
        (DataContext as MainViewModel)?.RefreshThemeState();
    }

    private void OnProjectSettingsRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        CommitEditHandler();
        var win = new ProjectSettingsWindow(new ProjectSettingsViewModel(vm)) { Owner = this };
        win.ShowDialog();
        vm.RefreshSongInfo();
    }

    private void OnExportSongRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        CommitEditHandler();
        var exportVm = new ExportSongViewModel(vm);
        var win = new ExportSongWindow(exportVm) { Owner = this };
        win.ShowDialog();
        // «Ver»: the dialog closes and the check that found the problem opens on it
        if (exportVm.GoTo is not { } warning) return;
        vm.SeekToMs(Math.Max(0, warning.AtMs - 500));
        if (warning.IsVoice) vm.VocalCheckCommand.Execute(null);
        else vm.InstrumentCheckCommand.Execute(null);
    }

    private VocalAiWindow? _vocalAi;

    private void OnGenerateVocalAiRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (_vocalAi is { IsLoaded: true }) { _vocalAi.Activate(); return; }
        PlaybackManager.Instance.PauseAll();
        var voice = vm.VoiceManager.IsHarmonyMode ? vm.VoiceManager.ActiveVoice : VoiceId.Main;
        _vocalAi = new VocalAiWindow(new VocalAiViewModel(vm, voice)) { Owner = this };
        _vocalAi.Closed += (_, _) => _vocalAi = null;
        _vocalAi.Show();
    }

    private VocalCheckWindow? _vocalCheck;

    private void OnVocalCheckRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (_vocalCheck is { IsLoaded: true }) { _vocalCheck.Activate(); ((ViewModels.VocalCheckViewModel)_vocalCheck.DataContext).Refresh(); return; }
        _vocalCheck = new VocalCheckWindow(new ViewModels.VocalCheckViewModel(vm)) { Owner = this };
        _vocalCheck.Closed += (_, _) => _vocalCheck = null;
        _vocalCheck.Show();
    }

    private ChartAiWindow? _chartAi;

    /// <summary>The song has .opus stems: ask, convert them to .ogg (the originals go to opus_original) and report.</summary>
    private async Task<bool> ConvertOpusAsync(string folder, IReadOnlyList<string> opusFiles)
    {
        if (DataContext is not MainViewModel vm) return false;
        var names = string.Join(", ", opusFiles.Select(System.IO.Path.GetFileName));
        var msg = L.X("Esta canción tiene audio .opus ({0}).\n\nClone Hero y este editor no lo reproducen: ¿convertirlo a .ogg? Los .ogg quedan junto al chart y los .opus originales se guardan en los datos del editor de la canción («{1}»).", names, OpusConverter.BackupFolder);
        if (!OpusConverter.CanConvert)
        {
            MessageBox.Show(this, L.X("{0}\n\nPara convertir hace falta el motor de IA (IA → Instalar la IA).", msg), L.T("Audio .opus"),
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        var r = MessageBox.Show(this, msg, L.T("Audio .opus"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return false;
        vm.SetBusyPublic(true, L.T("Convirtiendo audio .opus a .ogg…"));
        try
        {
            var written = await OpusConverter.ConvertAsync(opusFiles, new Progress<string>(t => vm.SetBusyPublic(true, t)), CancellationToken.None);
            vm.Notify(L.F($"{written.Count} archivos convertidos a .ogg (los .opus están en los datos del editor, «{OpusConverter.BackupFolder}»)."), ToastKind.Success);
            return true;
        }
        finally { vm.SetBusyPublic(false); }
    }

    private void OnGenerateChartAiRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        var focus = vm.GenerateFocus;
        vm.GenerateFocus = null;
        if (_chartAi is { IsLoaded: true }) { _chartAi.Activate(); return; }
        PlaybackManager.Instance.PauseAll();
        var chartVm = new ChartAiViewModel(vm);
        if (focus is { } only)       // asked from the channel of an instrument: just that one
        {
            chartVm.Guitar = only == InstrumentType.Guitar;
            chartVm.Bass = only == InstrumentType.Bass;
            chartVm.Drums = only == InstrumentType.Drums;
            chartVm.Keys = only == InstrumentType.Keys;
        }
        // Imported closes the window first: open the voice one once that is done.
        chartVm.ContinueToVocals += () => Dispatcher.BeginInvoke(new Action(OnGenerateVocalAiRequested));
        _chartAi = new ChartAiWindow(chartVm) { Owner = this };
        _chartAi.Closed += (_, _) => _chartAi = null;
        _chartAi.Show();
    }

    /// <summary>
    /// «Generación rápida»: the instruments window generates and imports on its own and, when it is
    /// done, the voice window opens so the whole chart is one click away.
    /// </summary>
    private void OnQuickGenerateRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (_chartAi is { IsLoaded: true })
        {
            _chartAi.Activate();
            (_chartAi.DataContext as ChartAiViewModel)?.StartAuto(thenVoice: true);
            return;
        }
        PlaybackManager.Instance.PauseAll();
        var chartVm = new ChartAiViewModel(vm);
        if (chartVm.HasExistingNotes)
        {
            var r = MessageBox.Show(this, L.X("{0}\n\n¿Seguir con la generación rápida?", chartVm.ReplaceInfo), L.T("Generación rápida"),
                                    MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
        }
        // Imported closes the window first: open the voice one once that is done.
        chartVm.ContinueToVocals += () => Dispatcher.BeginInvoke(new Action(OnGenerateVocalAiRequested));
        _chartAi = new ChartAiWindow(chartVm) { Owner = this };
        _chartAi.Closed += (_, _) => _chartAi = null;
        _chartAi.Show();
        chartVm.StartAuto(thenVoice: true);
    }

    private ShiftVoiceWindow? _shiftVoice;

    private void OnShiftVoiceRequested()
    {
        if (DataContext is not MainViewModel vm) return;
        if (_shiftVoice is { IsLoaded: true }) { _shiftVoice.Activate(); return; }
        var voice = vm.VoiceManager.IsHarmonyMode ? vm.VoiceManager.ActiveVoice : VoiceId.Main;
        _shiftVoice = new ShiftVoiceWindow(vm, voice) { Owner = this };
        _shiftVoice.Closed += (_, _) => _shiftVoice = null;
        _shiftVoice.Show();
    }

    // ── Highway zoom ──────────────────────────────────────────────────

    private void OnHighwayZoomIn(object sender, RoutedEventArgs e)    { if (DataContext is MainViewModel vm) vm.HighwayZoomIn(); }
    private void OnHighwayZoomOut(object sender, RoutedEventArgs e)   { if (DataContext is MainViewModel vm) vm.HighwayZoomOut(); }
    private void OnHighwayZoomReset(object sender, RoutedEventArgs e) { if (DataContext is MainViewModel vm) vm.HighwayZoomReset(); }

    // ── Help / misc menu handlers ─────────────────────────────────────

    internal const string ShortcutHelpText = """
        Atajos — ventana principal
        ──────────────────────────────────────
        Ctrl+O / Ctrl+Shift+O   Abrir carpeta / archivo MIDI
        Ctrl+Shift+F            Mostrar la carpeta de la canción en el Explorador
        Ctrl+S / Ctrl+Shift+S   Guardar / guardar como
        Ctrl+Z / Ctrl+Y         Deshacer / rehacer
        Ctrl+M / Ctrl+E         Editor de voces / de instrumentos
        Ctrl+L                  Letra por frases (traducir / escribir)
        Ctrl+Shift+I            Importar voz desde un MIDI externo
        Ctrl+Shift+U            Importar voz de UltraStar / WorldParty (.txt)
        Ctrl+Shift+G            Generar voz con IA (experimental)
        Ctrl+Shift+B            Generar instrumentos con IA (experimental)
        Ctrl+Shift+Q            Generación rápida: instrumentos con IA y luego la voz
        Ctrl+Shift+E            Exportar canción a una carpeta nueva
        Ctrl+Shift+D            Desplazar una voz en el tiempo (sincronizar)
        Ctrl+Shift+M            Mezclador de pistas (silenciar / solo / volumen)
        Ctrl+I                  Ajustes del proyecto (song.ini)
        Ctrl+Shift+R            Revisar las voces (reglas del juego)

        Espacio                 Reproducir / pausar
        Clic en una frase       Ir a ella · doble clic: escribir la letra
        Clic en la onda         Ir a ese tiempo
        Notas de la voz         Clic: ir ahí · arrastrar: moverse · rueda: zoom · doble clic: editor
        Shift+clic en sílaba    Ir a ese tiempo (en la tabla de sílabas)
        Highway                 Clic: ir a ese punto · arrastrar: mover la línea de tiempo
                                Rueda o Ctrl + / − / 0: zoom
        A / B / L               Loop: inicio / fin / activar

        Supr                    Eliminar la nota seleccionada
        F2 / doble clic         Editar celda · Tab: siguiente fila · Esc: cancelar
        Ctrl+Enter              Confirmar y bajar a la siguiente fila

        Flujo típico para traducir: Ctrl+L, escribe cada frase en español y aplica.
        Para crear una voz nueva: importa la melodía desde un MIDI (Ctrl+Shift+I),
        sincronízala (Ctrl+Shift+D) y escribe la letra por frases (Ctrl+L).
        Ajusta tono y duración en el Editor de voces (Ctrl+M).

        Karaoke de UltraStar / WorldParty: si tienes el .txt de la canción, Ctrl+Shift+U
        lo convierte en notas con su letra, sus frases y su Star Power (las notas doradas).
        Los archivos de dueto ([MULTI], dos cantantes) se reparten solos: V0 con la letra
        completa y una armonía por cantante. Si abres una carpeta con el .txt y su mp3 y
        no tiene chart, el programa ofrece crear la canción entera desde ahí.

        Las partes de la canción: Edición → «Secciones de la canción…» (Ctrl+Shift+P). El botón
        «Detectar las secciones» lee el audio y propone intro, versos, pre-coros, coros, solos y
        final (unos segundos, sin GPU); se corrigen a mano, se mueven al cursor y se guardan en el
        chart como las secciones de práctica que muestran YARG y Clone Hero. El piano roll las
        pinta de fondo con un color por tipo de parte mientras charteas.

        Por qué importan: el generador de instrumentos chartea con ellas. El riff principal se
        chartea igual cada vez que vuelve (se vota entre todas sus repeticiones, dejando libre el
        último compás de cada frase, donde van los remates), las secciones del mismo tipo se
        parecen entre sí, los colores se deciden por sección —como hacen los charts reales— y la
        guitarra arcade va turnando entre el instrumento protagonista: primero quien toque el
        riff (guitarra, teclado o cualquier otro), luego la guitarra; si la guitarra deja de tocar
        el turno pasa a quien esté tocando, y el bajo solo rellena cuando no suena ningún
        instrumento melódico, así que no quedan tramos largos casi vacíos. Si corriges las
        secciones a mano y vuelves a generar, se usa tu mapa.

        Fretformer 3 (motor recomendado de guitarra y batería): el modelo de Autochart escucha la
        canción entera y escribe la parte. En el banco, guitarra: 71 % de los ataques y 33 % de los
        acordes exactos (el modelo propio, 70 % y 14 %); batería: los mismos golpes que el modelo propio
        y más colores de pad (82 % y 76 %). En bajo es una opción: acierta algo más de colores pero
        dibuja peor las figuras que el modelo propio. Necesita Node.js; la primera vez descarga sus
        modelos (≈ 600–700 MB por instrumento) o, si tienes Autochart instalado, usa los suyos sin
        tocarlos. Uso no comercial («Built with Autochart»). Si no puede correr, lo hace el modelo
        propio y se avisa en el registro.

        Modelo propio (motor recomendado de bajo): un modelo entrenado con unos
        2.300 charts oficiales escucha la canción (MERT sobre la mezcla y las pistas
        separadas) y decide dónde va cada nota, como lo haría un charter. Medido en canciones que no
        vio, desde la mezcla: batería 95 % de los golpes (STRUM 69 %), bajo 87 % de los ataques (el
        detector anterior 77 %), guitarra 70 % (Fretformer solo 65 %). La primera vez descarga MERT
        (≈ 380 MB; uso no comercial) y añade unos 30 s por canción. Cada tarjeta del generador deja
        elegir el motor anterior.
        · Bajo: los colores salen del tono que oye el detector propio, o el de MuScriptor si eliges
          «Modelo propio + colores de MuScriptor» (el que más colores acierta; necesita una cuenta
          gratuita de Hugging Face —acepta la licencia y pega un token de lectura en la tarjeta, una
          sola vez—, tarda 2–3 min más con «medium» y 5–30 min con «large»). Si MuScriptor oye un bajo
          muy distinto, los colores salen del tono propio y se avisa en el registro.
        · Guitarra con «Modelo propio + acordes de Fretformer 3»: los acordes los pone Fretformer 3
          donde toca a la vez que el modelo; si no puede usarse, los del propio modelo.
        Si el modelo propio no puede correr, se usa el motor anterior y se avisa en el registro.

        Voces generadas: la letra decide qué sílaba va cuándo y SOME (un modelo que oye las notas de la
        voz) decide el tono de cada una y parte en notas «+» las sílabas que cambian de nota.

        Canción nueva desde un audio: «Estimar» escucha cada tiempo y dónde empieza cada compás
        (Beat This!) y la rejilla sigue a la canción aunque acelere o frene.

        Autopista del editor de instrumentos: como en el juego, con las gemas, platillos y trastes
        hechos con las texturas de YARG (© YARC contributors, licencia LGPL-3.0; ver Assets\Highway).
        Se abre en 3D de verdad, para ver y reproducir el chart. Un clic en la vista 3D pasa a la
        autopista 2D para editar con el ratón; al reproducir, con F7 o con la casilla «3D» vuelve
        el 3D. Si prefieres siempre la 2D, desactiva «3D»: el programa recuerda tu elección.

        Lipsync para YARG: el cantante mueve los labios con la letra. En «Exportar canción» marca
        «Generar lipsync» (viene marcada) y elige el idioma: Español, Inglés o Automático (mira
        «language» en el song.ini y, si no está, la letra). Para una canción que ya está en tu
        biblioteca: IA → «Generar lipsync para YARG». Se escribe generated-lipsync.milo_xbox en la
        carpeta de la canción a partir de la letra y las notas de voz; si cambias la voz, vuelve a
        generarlo. Si la canción trae su propio lipsync, no se toca. Necesita el motor de IA
        instalado. El español usa pronunciación latinoamericana (z, ce y ci suenan como s).

        Instrumentos generados: Expert sale de la transcripción; Hard, Medium y Easy se hacen con el
        mismo modelo que el botón «H/M/E desde X» (ver más abajo).
        Si una pista ya trae dificultades pero le falta Expert, la ventana ofrece hacer solo lo que
        falta: Expert sale del audio, siguiendo las notas y los colores de la dificultad más alta que
        haya, y las que ya estaban no se tocan. Hace falta el audio de la canción.

        Audio de más calidad: Audio → «Sustituir el audio por otro de más calidad…». Elige el
        archivo nuevo (.ogg, .mp3, .wav, .flac o .m4a) y el programa compara las dos grabaciones
        para saber cuánto se desfasan. Puedes recortar o rellenar el audio nuevo (el chart no se
        toca) o mover el chart entero y dejar el archivo tal cual, que es lo mejor cuando ya está
        en un formato que el juego lee: así se copia sin recodificar y no se pierde calidad.

        Intro o final demasiado largos: Audio → «Recortar la canción (inicio y final)…». Marca
        cuánto quitar del principio y dónde debe acabar (el cursor de reproducción y las primeras
        y últimas notas sirven de guía) y se recortan a la vez el audio de todas las pistas y el
        chart, cortando en el compás más cercano para que la rejilla siga limpia. Los archivos
        originales quedan en «original» dentro de los datos del editor (Archivo → «Abrir los datos
        del editor de esta canción»; fuera de la carpeta de la canción, así YARG no avisa por
        subcarpetas), y el notes.chart antiguo también: el juego
        lo leería en vez del notes.mid recortado.

        Notas desfasadas tras cambiar el audio: Audio → «Re-sincronizar el chart con el audio…». Mide
        el desfase en tramos de 12 s a lo largo de toda la canción, comparando con el audio anterior
        (la copia que se guarda al sustituir o recortar; es lo más exacto) o, si no la hay, los golpes
        de las notas del chart con los del audio (unos ±10 ms, mejor con batería). Propone mover todo
        igual, corregir la velocidad si la grabación nueva va más rápida o más lenta, o seguir la
        canción tramo a tramo, con un ajuste a mano encima. Solo cambia el tempo: las notas no se
        mueven de la rejilla. Antes se guarda una versión (Archivo → Versiones guardadas).

        Combinar charts: Editores → «Importar instrumentos de otro chart…». Eliges la carpeta de otra
        canción (o su notes.mid / notes.chart), marcas qué instrumentos traer y sustituyen a los de
        esta. Se copia la pista entera —notas, HOPO, toms, Star Power, solos, fills, notas abiertas— y se
        mueve al tiempo de esta canción: si la otra trae su audio, se comparan las dos grabaciones para
        sacar el desfase (y una diferencia de velocidad si la hay). Si los dos charts tienen el mismo
        mapa de tempo y el mismo audio, la copia es exacta, tick a tick.

        Revisar los instrumentos: Editores → «Revisar los instrumentos…» (o Ctrl+Shift+R dentro
        del editor de instrumentos). Lista lo que el juego no aceptaría o lo que ningún chart
        oficial hace —notas repetidas, sostenidos que pisan la nota siguiente, acordes o golpes de
        batería imposibles, dificultades vacías o que ya no siguen a Expert, Star Power sin notas—,
        con doble clic para ir a cada aviso y un botón para arreglar lo que se puede solo. Las
        reglas se comprobaron sobre 150 charts oficiales.

        Si editas el Expert a mano, Hard, Medium y Easy se quedan atrás: el botón «H/M/E desde X»
        del editor de instrumentos las rehace a partir del Expert (de esta pista o de todas): menos
        notas, menos colores, acordes más pequeños. Qué notas quedan y qué acorde lleva cada una lo
        decide un modelo aprendido de unos 2.400 charts oficiales (en canciones que
        no vio acierta más que las reglas escritas a mano, sobre todo en batería); las colas, los
        HOPO y las formas que permite cada dificultad siguen las reglas. Con pistas muy cortas
        (menos de 16 notas) o si falta el modelo se usan solo las reglas.

        Muchas canciones de golpe: Archivo → «Convertir karaokes de UltraStar en lote…».
        Eliges la carpeta con todos los karaokes y una carpeta de destino, y de cada canción
        hace la voz, genera los instrumentos con la IA y la deja exportada para YARG. Se puede
        parar y continuar otro día: las que ya estén hechas se saltan.
        """;

    private void ShowShortcuts() =>
        new HelpWindow(L.T("Atajos de teclado"), Edition.Help(ShortcutHelpText)) { Owner = this }.ShowDialog();

    private void OnOpenGuide(object sender, RoutedEventArgs e) => WebHelp.Open(WebHelp.Start);

    private TourWindow? _tour;

    private void OnShowTour(object sender, RoutedEventArgs e) => ShowTour();

    /// <summary>When the program opens; not if the user has already begun with something else.</summary>
    public void ShowTourAtStart()
    {
        if (IsLoaded && OwnedWindows.Count == 0 && DataContext is MainViewModel { HasContent: false }) ShowTour();
    }

    /// <summary>«Ayuda → Mini recorrido».</summary>
    public void ShowTour()
    {
        if (_tour is { IsLoaded: true }) { _tour.Activate(); return; }
        _tour = new TourWindow(new TourViewModel(ShowAiInstaller, () => WebHelp.Open(WebHelp.Start)),
                               DataContext is MainViewModel vm ? vm.UiScale : 1) { Owner = this };
        _tour.Closed += (_, _) => _tour = null;
        _tour.Show();
    }

    private void OnShowShortcuts(object sender, RoutedEventArgs e) => ShowShortcuts();

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        var dir = AppPaths.DataDir;
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
    }

    /// <summary>
    /// Clicking anywhere outside the DataGrid commits the active edit,
    /// clears keyboard focus, and re-enables bare-key shortcuts.
    /// Uses visual tree walk — works regardless of what panel/element was hit.
    /// </summary>
    private void OnWindowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isEditing) return;

        // Walk up from the hit element — if we reach the DataGrid, the click
        // is inside it and we leave the editing state alone.
        DependencyObject? hit = e.OriginalSource as DependencyObject;
        while (hit is not null)
        {
            if (ReferenceEquals(hit, LyricGrid)) return;
            hit = VisualTreeHelper.GetParent(hit);
        }

        // Click is outside the grid → commit and defocus
        LyricGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        LyricGrid.CommitEdit(DataGridEditingUnit.Row, true);
        _isEditing = false;
        if (DataContext is MainViewModel vm)
            vm.IsEditingCell = false;

        Keyboard.ClearFocus();
    }

    /// <summary>
    /// Overrides <see cref="SystemParameters.MenuDropAlignment"/> so submenus
    /// always open to the right. This is a well-known WPF workaround — the
    /// property is backed by a private static field with no public setter.
    /// </summary>
    private static void ForceMenuDropAlignmentRight()
    {
        if (!SystemParameters.MenuDropAlignment) return; // already opens right

        var field = typeof(SystemParameters).GetField(
            "_menuDropAlignment",
            BindingFlags.NonPublic | BindingFlags.Static);

        field?.SetValue(null, false);
    }

    // ── Control event wiring ──────────────────────────────────────────

    private void WireControlEvents(MainViewModel vm)
    {
        WaveformBar.SeekRequested += OnWaveformSeek;
        HighwayControl.SeekRequested += OnHighwaySeek;
        PlayPreview.SeekRequested += OnHighwaySeek;
        VoiceRoll.Seek += OnHighwaySeek;
        VoiceRoll.OpenRequested += OnVoiceRollOpen;
        AiInstaller.Changed += OnAiChanged;
        vm.EnableBoard();
        HighwayControl.EventIndexSelected += OnHighwayEventSelected;
        vm.VoiceManager.ModeChanged            += OnVoiceModeChangedInView;
        vm.VoiceManager.ActiveVoiceChanged     += OnActiveVoiceChangedInView;
        vm.OpenMidiEditorRequested             += OnOpenMidiEditorRequested;
        vm.OpenInstrumentEditorRequested       += OnOpenInstrumentEditorRequested;
        vm.OpenPhraseEditorRequested           += OnOpenPhraseEditorRequested;
        vm.OpenMixerRequested                  += OnOpenMixerRequested;
        vm.ImportVocalMidiRequested            += OnImportVocalMidiRequested;
        vm.ImportUltraStarRequested            += OnImportUltraStarRequested;
        vm.BatchUltraStarRequested             += OnBatchUltraStarRequested;
        vm.LibraryRequested                    += OnLibraryRequested;
        vm.FromUrlRequested                    += OnFromUrlRequested;
        vm.SongClosing                         += OnSongClosing;
        vm.CleanLibraryRequested               += OnCleanLibraryRequested;
        vm.ShiftVoiceRequested                 += OnShiftVoiceRequested;
        vm.ReplaceAudioRequested               += OnReplaceAudioRequested;
        vm.ImportPartsRequested                += OnImportPartsRequested;
        vm.TrimSongRequested                   += OnTrimSongRequested;
        vm.ResyncRequested                     += OnResyncRequested;
        vm.SectionsRequested                   += OnSectionsRequested;
        vm.GenerateVocalAiRequested            += OnGenerateVocalAiRequested;
        vm.GenerateChartAiRequested            += OnGenerateChartAiRequested;
        vm.QuickGenerateRequested              += OnQuickGenerateRequested;
        vm.VocalCheckRequested                 += OnVocalCheckRequested;
        vm.ConvertOpusRequested                 = ConvertOpusAsync;
        vm.ExportSongRequested                 += OnExportSongRequested;
        vm.ProjectSettingsRequested            += OnProjectSettingsRequested;
        vm.AppSettingsRequested                += OnAppSettingsRequested;
        vm.NewProjectRequested                  = OnNewProjectRequested;
    }

    private void UnwireControlEvents()
    {
        WaveformBar.SeekRequested -= OnWaveformSeek;
        HighwayControl.SeekRequested -= OnHighwaySeek;
        PlayPreview.SeekRequested -= OnHighwaySeek;
        VoiceRoll.Seek -= OnHighwaySeek;
        VoiceRoll.OpenRequested -= OnVoiceRollOpen;
        AiInstaller.Changed -= OnAiChanged;
        HighwayControl.EventIndexSelected -= OnHighwayEventSelected;
        if (DataContext is MainViewModel vm)
        {
            vm.VoiceManager.ModeChanged            -= OnVoiceModeChangedInView;
            vm.VoiceManager.ActiveVoiceChanged     -= OnActiveVoiceChangedInView;
            vm.OpenMidiEditorRequested             -= OnOpenMidiEditorRequested;
            vm.OpenInstrumentEditorRequested       -= OnOpenInstrumentEditorRequested;
            vm.OpenPhraseEditorRequested           -= OnOpenPhraseEditorRequested;
            vm.OpenMixerRequested                  -= OnOpenMixerRequested;
            vm.ImportVocalMidiRequested            -= OnImportVocalMidiRequested;
            vm.ImportUltraStarRequested            -= OnImportUltraStarRequested;
            vm.BatchUltraStarRequested             -= OnBatchUltraStarRequested;
            vm.LibraryRequested                    -= OnLibraryRequested;
            vm.FromUrlRequested                    -= OnFromUrlRequested;
            vm.SongClosing                         -= OnSongClosing;
            vm.CleanLibraryRequested               -= OnCleanLibraryRequested;
            vm.GenerateVocalAiRequested            -= OnGenerateVocalAiRequested;
            vm.GenerateChartAiRequested            -= OnGenerateChartAiRequested;
            vm.QuickGenerateRequested              -= OnQuickGenerateRequested;
            vm.VocalCheckRequested                 -= OnVocalCheckRequested;
            vm.ConvertOpusRequested                 = null;
            vm.ExportSongRequested                 -= OnExportSongRequested;
            vm.ProjectSettingsRequested            -= OnProjectSettingsRequested;
            vm.AppSettingsRequested                -= OnAppSettingsRequested;
            vm.NewProjectRequested                  = null;
            vm.ShiftVoiceRequested                 -= OnShiftVoiceRequested;
            vm.ReplaceAudioRequested               -= OnReplaceAudioRequested;
            vm.ImportPartsRequested                -= OnImportPartsRequested;
            vm.TrimSongRequested                   -= OnTrimSongRequested;
            vm.ResyncRequested                     -= OnResyncRequested;
            vm.SectionsRequested                   -= OnSectionsRequested;
        }
    }

    // ── Secondary editor helpers ──────────────────────────────────────

    /// <summary>
    /// Creates an <see cref="EditorPlaybackViewModel"/> and loads the same audio
    /// that the Vocals Editor has open.  Returns null when no audio is loaded.
    /// </summary>
    /// <summary>The voices the vocal generator separated for this song (lead.wav / backing.wav in its work folder), if any.</summary>
    private static string[] AiVoiceStems(MainViewModel vm)
    {
        if (vm.LoadedFilePath is not { } midi) return [];
        var work = VocalAiRunner.WorkDirFor(midi);
        return new[] { "lead.wav", "backing.wav" }.Select(f => System.IO.Path.Combine(work, f)).Where(File.Exists).ToArray();
    }

    private EditorPlaybackViewModel? TryCreatePlaybackVm(string editorId, string[]? extra = null)
    {
        if (DataContext is not MainViewModel mainVm) return null;
        var paths = mainVm.LoadedAudioPaths;
        if (paths.Length == 0) return null;
        if (extra is { Length: > 0 })
        {
            foreach (var p in extra) AudioMixer.Ensure(System.IO.Path.GetFileNameWithoutExtension(p));
            paths = [.. paths, .. extra];
        }

        var pbVm = new EditorPlaybackViewModel(editorId);
        if (!pbVm.LoadAudio(paths))
        {
            pbVm.Dispose();
            return null;
        }
        return pbVm;
    }

    // ── Vocal MIDI Editor ─────────────────────────────────────────────

    private void OnOpenMidiEditorRequested(PianoRollViewModel pianoVm)
    {
        MainViewModel? owner = DataContext as MainViewModel;
        if (owner is not null)
        {
            // Bulk edits (duplicate, smart sync) are pushed to the model immediately so
            // the highway reflects them; single-note edits are synced on close / Ctrl+S.
            pianoVm.BulkNotesChanged += () => owner.SyncFromPianoRoll(pianoVm.Notes, L.T("Editar voces en piano roll"));
            pianoVm.PhrasesChanged += () => owner.SyncPhrasesFromPianoRoll(pianoVm.Phrases);
            pianoVm.GhostRequested += () =>
            {
                var dlg = new OpenFileDialog
                {
                    Title = L.T("Chart de referencia (se dibuja detrás, no se modifica)"),
                    Filter = L.T("MIDI de una canción (*.mid;*.midi)|*.mid;*.midi|Todos los archivos (*.*)|*.*"),
                };
                if (dlg.ShowDialog(this) != true) return;
                try
                {
                    var svc = new MidiLyricService();
                    svc.Load(dlg.FileName);
                    var ghost = svc.GetAllVoiceVocalNotes()
                        .Select(n => new PianoRollViewModel.GhostNote(n.StartMs, Math.Max(10, n.EndMs - n.StartMs), n.MidiPitch, n.Voice));
                    pianoVm.SetGhost(ghost, System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(dlg.FileName) ?? dlg.FileName));
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, L.X("No se pudo leer ese MIDI: {0}", ex.Message), L.T("Chart de referencia"),
                                    MessageBoxButton.OK, MessageBoxImage.Warning);
                    AppLog.Error("ghost chart", ex);
                }
            };
            pianoVm.CheckRequested += () =>
            {
                owner.SyncFromPianoRoll(pianoVm.Notes, L.T("Editar voces en piano roll"));   // check what is on screen
                OnVocalCheckRequested();
            };
            pianoVm.SaveRequested += () =>
            {
                owner.SyncFromPianoRoll(pianoVm.Notes);
                pianoVm.IsDirty = false;
                owner.SaveCommand.Execute(null);
            };

            // Give the MIDI editor its own audio instance so it can play independently.
            // PositionChanged keeps the piano roll playhead in sync with the audio.
            pianoVm.AudioPaths = owner.LoadedAudioPaths;
            var pbVm = TryCreatePlaybackVm("midi", AiVoiceStems(owner));
            if (pbVm != null)
            {
                pbVm.PositionChanged += ms => pianoVm.CurrentTimeMs = ms;
                pianoVm.Playback = pbVm;
            }
        }

        var win = new VocalMidiEditorWindow(pianoVm) { Owner = this };
        win.Closed += (_, _) =>
        {
            if (owner is not null && pianoVm.IsDirty)
                owner.SyncFromPianoRoll(pianoVm.Notes);
            pianoVm.DisposePreview();
            pianoVm.Playback?.Dispose();
            pianoVm.Playback = null;
        };
        win.Show();
    }

    // ── Instrument Editor ─────────────────────────────────────────────

    /// <summary>The instrument stems the chart generator separated for this song (strum_*.wav), if any.</summary>
    private static string[] GeneratedInstrumentStems(MainViewModel vm)
        => vm.LoadedFilePath is { } midi ? InstrumentAudio.GeneratedStems(VocalAiRunner.WorkDirFor(midi)) : [];

    private void OnOpenInstrumentEditorRequested(InstrumentEditorViewModel instrVm)
    {
        // Give the Instrument Editor its own audio instance, with the generated stems next to the song's.
        var generated = DataContext is MainViewModel mainForAudio ? GeneratedInstrumentStems(mainForAudio) : [];
        if (DataContext is MainViewModel mainAudio) instrVm.AudioPaths = [.. mainAudio.LoadedAudioPaths, .. generated];
        var pbVm = TryCreatePlaybackVm("instrument", generated);
        if (pbVm != null)
        {
            pbVm.PositionChanged += ms => instrVm.CurrentTimeMs = ms;
            instrVm.Playback = pbVm;
        }

        if (DataContext is MainViewModel ownerI)
            instrVm.SaveRequested += () => ownerI.SaveCommand.Execute(null);

        var win = new InstrumentEditorWindow(instrVm) { Owner = this };
        win.Closed += (_, _) =>
        {
            instrVm.Playback?.Dispose();
            instrVm.Playback = null;
        };
        win.Show();
    }

    // ── Drag and drop ─────────────────────────────────────────────────

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (paths is null || paths.Length == 0) return;

        // Process the first item: folder > MIDI file > audio file
        var path = paths[0];

        if (Directory.Exists(path))
        {
            vm.LoadFolder(path);
        }
        else if (IsMidiFile(path))
        {
            vm.LoadMidiFile(path);
        }
        else if (IsAudioFile(path))
        {
            // a song is open: attach the audio to it; nothing open: start a song from this audio
            if (vm.LoadedFilePath is not null) vm.LoadAudioFromPath(path);
            else vm.LoadMidiFile(path);
        }

        e.Handled = true;
    }

    private static bool IsMidiFile(string path) =>
        path.EndsWith(".mid",  StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".midi", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".chart", StringComparison.OrdinalIgnoreCase);

    private static bool IsAudioFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".ogg" or ".mp3" or ".wav" or ".opus";
    }

    /// <summary>Keeps toolbar/menu in sync when the mode cycles via the ViewModel command.</summary>
    private void OnVoiceModeChangedInView()
    {
        if (DataContext is not MainViewModel vm) return;
        bool dual = vm.VoiceManager.IsDualMode;
        SyncVoiceButtonStates(vm.VoiceManager.ActiveVoice, isDual: dual);
    }

    /// <summary>Keeps toolbar/menu in sync when ActiveVoice changes (e.g. row click in dual mode).</summary>
    private void OnActiveVoiceChangedInView()
    {
        if (DataContext is not MainViewModel vm) return;
        bool dual = vm.VoiceManager.IsDualMode;
        SyncVoiceButtonStates(vm.VoiceManager.ActiveVoice, isDual: dual);
    }

    private void OnWaveformSeek(double fraction)
    {
        if (DataContext is MainViewModel vm)
            vm.SeekToFraction(fraction);
    }

    private void OnHighwaySeek(double ms)
    {
        if (DataContext is MainViewModel vm)
            vm.SeekToMs(ms);
    }

    private void OnHighwayEventSelected(int index)
    {
        if (DataContext is MainViewModel vm && index >= 0 && index < vm.Events.Count)
        {
            vm.SelectedEvent = vm.Events[index];
            LyricGrid.ScrollIntoView(vm.Events[index]);
        }
    }

    // ── Device menu ─────────────────────────────────────────────────────

    private void WireDeviceMenu(MainViewModel vm)
    {
        DeviceMenu.SubmenuOpened += OnDeviceSubmenuOpened;
    }

    private void UnwireDeviceMenu(MainViewModel vm)
    {
        DeviceMenu.SubmenuOpened -= OnDeviceSubmenuOpened;
    }

    /// <summary>
    /// Rebuild device items on-demand, right before the submenu becomes visible.
    /// Avoids rapid Items mutation from CollectionChanged and ensures the popup
    /// measures with the final item list — no stale layout or z-order issues.
    /// </summary>
    private void OnDeviceSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        // Keep the first two items: "Refresh Devices" + Separator
        while (DeviceMenu.Items.Count > 2)
            DeviceMenu.Items.RemoveAt(DeviceMenu.Items.Count - 1);

        foreach (var device in vm.AudioDevices)
        {
            var item = new MenuItem
            {
                Header = device.IsDefault ? L.F($"{device.Name} (predeterminado)") : device.Name,
                IsCheckable = true,
                IsChecked = device == vm.SelectedAudioDevice,
                Tag = device
            };
            item.Click += OnDeviceMenuItemClick;
            DeviceMenu.Items.Add(item);
        }

        if (vm.AudioDevices.Count == 0)
        {
            DeviceMenu.Items.Add(new MenuItem
            {
                Header = L.T("(no se encontraron dispositivos)"),
                IsEnabled = false
            });
        }
    }

    private void OnDeviceMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem clicked || clicked.Tag is not AudioDeviceInfo device) return;
        if (DataContext is not MainViewModel vm) return;

        vm.SelectedAudioDevice = device;

        // Sync checks immediately so the user sees the change before submenu closes
        foreach (var obj in DeviceMenu.Items)
        {
            if (obj is MenuItem mi && mi.Tag is AudioDeviceInfo d)
                mi.IsChecked = d == device;
        }
    }

    // ── Mode toggle ───────────────────────────────────────────────────

    private void OnRawModeClick(object sender, RoutedEventArgs e) => SetHighwayMode(HighwayMode.Raw);
    private void OnYargModeClick(object sender, RoutedEventArgs e) => SetHighwayMode(HighwayMode.Yarg);

    private void SetHighwayMode(HighwayMode mode)
    {
        if (DataContext is MainViewModel vm)
            vm.HighwayMode = mode;
        SyncHighwayModeButtons(mode);
    }

    /// <summary>Radio-style state of the buttons under the highway and the Vista menu.</summary>
    private void SyncHighwayModeButtons(HighwayMode mode)
    {
        if (ModeRawBtn is not null)  ModeRawBtn.IsChecked  = mode == HighwayMode.Raw;
        if (ModeYargBtn is not null) ModeYargBtn.IsChecked = mode == HighwayMode.Yarg;
        if (MenuRawMode is not null && MenuYargMode is not null)
        {
            MenuRawMode.IsChecked = mode == HighwayMode.Raw;
            MenuYargMode.IsChecked = mode == HighwayMode.Yarg;
        }
    }

    // ── Voice selector ────────────────────────────────────────────────

    private void OnVoice0Click(object sender, RoutedEventArgs e) => SetSingleVoice(VoiceId.Main);
    private void OnVoice1Click(object sender, RoutedEventArgs e) => SetSingleVoice(VoiceId.Harmony1);
    private void OnVoice2Click(object sender, RoutedEventArgs e) => SetSingleVoice(VoiceId.Harmony2);
    private void OnVoice3Click(object sender, RoutedEventArgs e) => SetSingleVoice(VoiceId.Harmony3);
    private void OnVoiceDualClick(object sender, RoutedEventArgs e) => SetDualVoiceMode();

    /// <summary>
    /// Switch to single-voice selection. Exits dual mode if active.
    /// </summary>
    private void SetSingleVoice(VoiceId voice)
    {
        if (DataContext is not MainViewModel vm) return;

        // Exiting dual mode → use Harmony (single-voice) mode if a harmony voice was chosen,
        // Single mode if V0 was chosen.
        vm.VoiceManager.Mode = voice == VoiceId.Main ? VoiceMode.Single : VoiceMode.Harmony;
        vm.VoiceManager.ActiveVoice = voice;
        SyncVoiceButtonStates(voice, isDual: false);
    }

    /// <summary>
    /// Switch to HarmonyDual — V1 and V2 visible simultaneously.
    /// </summary>
    private void SetDualVoiceMode()
    {
        if (DataContext is not MainViewModel vm) return;

        vm.VoiceManager.Mode = VoiceMode.HarmonyDual;
        vm.VoiceManager.ActiveVoice = VoiceId.Harmony1; // default; updates on row click
        SyncVoiceButtonStates(VoiceId.Harmony1, isDual: true);
    }

    /// <summary>
    /// Syncs menu check-marks and toolbar bold states to the current voice selection.
    /// </summary>
    private void SyncVoiceButtonStates(VoiceId active, bool isDual)
    {
        // Menu
        MenuVoice0.IsChecked   = !isDual && active == VoiceId.Main;
        MenuVoice1.IsChecked   = !isDual && active == VoiceId.Harmony1;
        MenuVoice2.IsChecked   = !isDual && active == VoiceId.Harmony2;
        MenuVoice3.IsChecked   = !isDual && active == VoiceId.Harmony3;
        MenuVoiceDual.IsChecked = isDual;

        // Toolbar toggles
        VoiceV0Btn.IsChecked   = !isDual && active == VoiceId.Main;
        VoiceV1Btn.IsChecked   = !isDual && active == VoiceId.Harmony1;
        VoiceV2Btn.IsChecked   = !isDual && active == VoiceId.Harmony2;
        VoiceV3Btn.IsChecked   = !isDual && active == VoiceId.Harmony3;
        VoiceDualBtn.IsChecked = isDual;
    }

    // ── DataGrid: Shift+Click to seek ──────────────────────────────────

    private void OnGridPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Shift)
            return;

        var entry = FindRowDataContext(e.OriginalSource as DependencyObject);
        if (entry is null) return;

        if (DataContext is MainViewModel vm)
        {
            vm.SeekToEvent(entry);
            LyricGrid.SelectedItem = entry;
        }

        e.Handled = true;
    }

    private static LyricEntryViewModel? FindRowDataContext(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is DataGridRow row)
                return row.DataContext as LyricEntryViewModel;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    // ── DataGrid: edit tracking + undo ───────────────────────────────

    private bool _isEditing;

    private void OnGridBeginningEdit(object? sender, DataGridBeginningEditEventArgs e)
    {
        _isEditing = true;
        if (DataContext is MainViewModel vm)
        {
            vm.IsEditingCell = true;
            vm.PushUndo("Cell Edit");
        }
    }

    private void OnGridCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        _isEditing = false;
        if (DataContext is not MainViewModel vm) return;
        vm.IsEditingCell = false;

        // The binding writes to the model after this event; check on the next dispatcher pass.
        Dispatcher.BeginInvoke(() =>
        {
            // Cancelled or no-op edits leave the model untouched → drop the undo entry.
            if (!vm.DiscardUndoIfUnchanged())
                vm.NotifyNotesChanged();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    // ── Tools: Export Lyrics JSON ─────────────────────────────────────

    private void OnRecentOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu) return;
        menu.Items.Clear();
        var recent = Services.AppSettings.Recent;
        if (recent.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = L.T("(vacío)"), IsEnabled = false });
            return;
        }
        foreach (var path in recent)
        {
            var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path) ?? "");
            var item = new MenuItem
            {
                Header = folder.Length > 0 ? $"{folder}  ({System.IO.Path.GetFileName(path)})" : path,
                ToolTip = path,
                IsEnabled = File.Exists(path),
            };
            string open = path;
            item.Click += (_, _) => { if (DataContext is MainViewModel vm) vm.LoadMidiFile(open); };
            menu.Items.Add(item);
        }
    }

    private void OnVersionsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || vm.LoadedFilePath is not { } song)
        {
            MessageBox.Show(this, L.T("Abre una canción primero."), L.T("Versiones guardadas"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (vm.IsDirty)
        {
            var ask = MessageBox.Show(this, L.T("Hay cambios sin guardar. ¿Guardarlos antes de mirar las versiones?"),
                                      L.T("Versiones guardadas"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (ask == MessageBoxResult.Cancel) return;
            if (ask == MessageBoxResult.Yes) vm.SaveCommand.Execute(null);
        }
        var win = new VersionsWindow(song) { Owner = this };
        win.ShowDialog();
        if (win.Restored)
        {
            vm.LoadMidiFileDiscarding(song);
            vm.Notify(L.T("Versión restaurada."), ToastKind.Success);
        }
    }

    private void OnExportLrcClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var voice = vm.VoiceManager.IsHarmonyMode ? vm.VoiceManager.ActiveVoice : VoiceId.Main;
        if (vm.Notes.All(n => n.Voice != voice)) voice = VoiceId.Main;
        if (vm.Notes.Count == 0) { vm.Notify(L.T("No hay letra que exportar."), ToastKind.Info); return; }

        var dlg = new SaveFileDialog
        {
            Title = L.T("Exportar letra a .lrc"),
            Filter = L.T("Letra karaoke (*.lrc)|*.lrc"),
            DefaultExt = ".lrc",
            FileName = System.IO.Path.GetFileNameWithoutExtension(vm.LoadedFilePath ?? "lyrics"),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var folder = vm.LoadedFilePath is { } midi ? System.IO.Path.GetDirectoryName(midi) : null;
            var ini = folder is null ? null : SongIni.TryLoad(folder);
            var text = LrcFile.Build(vm.Notes, vm.Phrases, voice, ini?.Get("name"), ini?.Get("artist"));
            LrcFile.Write(dlg.FileName, text);
            vm.Notify(L.F($"Letra de {VoiceConfig.GetShortLabel(voice)} exportada a {System.IO.Path.GetFileName(dlg.FileName)}."), ToastKind.Success);
        }
        catch (Exception ex)
        {
            vm.Notify(L.X("No se pudo exportar: {0}", ex.Message), ToastKind.Error);
            AppLog.Error("lrc export", ex);
        }
    }

    private void OnExportLyricsJsonClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        if (vm.Notes.Count == 0)
        {
            vm.Notify(L.T("No hay letra que exportar."), ToastKind.Info);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title      = L.T("Exportar letra a JSON"),
            Filter     = "JSON Files (*.json)|*.json",
            DefaultExt = ".json",
            FileName   = "lyrics",
        };

        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var notes = vm.Notes
                .Where(n => n.Voice == Models.VoiceId.Main)
                .OrderBy(n => n.StartMs)
                .Select(n => new Note { Start = n.StartMs, Duration = Math.Max(20, n.EndMs - n.StartMs), Text = n.Text })
                .ToList();

            JsonLyricsExporter.Export(
                dlg.FileName,
                notes,
                vm.LoadedAudioPath ?? "",
                vm.AudioDurationMs);

            vm.Notify(L.F($"Letra exportada a {Path.GetFileName(dlg.FileName)}"), ToastKind.Success);
        }
        catch (Exception ex)
        {
            vm.Notify(L.F($"No se pudo exportar: {ex.Message}"), ToastKind.Error);
        }
    }

    // ── DataGrid: Tab to next/previous row ────────────────────────────

    private void OnGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var grid = (DataGrid)sender;

        // Ctrl + ↑/↓: grow the selection one row at a time (Shift + ↑/↓ is the usual range select)
        if (!_isEditing && Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Up or Key.Down)
        {
            var items = grid.ItemsSource?.Cast<object>().ToList() ?? [];
            if (items.Count == 0) return;
            int cur = grid.CurrentItem is not null ? items.IndexOf(grid.CurrentItem) : -1;
            if (cur < 0 && grid.SelectedItem is not null) cur = items.IndexOf(grid.SelectedItem);
            int next = Math.Clamp(cur + (e.Key == Key.Down ? 1 : -1), 0, items.Count - 1);
            var item = items[next];
            if (!grid.SelectedItems.Contains(item)) grid.SelectedItems.Add(item);
            grid.CurrentItem = item;
            grid.ScrollIntoView(item);
            e.Handled = true;
            return;
        }

        // F2: enter edit mode on current cell
        if (e.Key == Key.F2 && !_isEditing)
        {
            grid.BeginEdit();
            e.Handled = true;
            return;
        }

        // Esc while editing: cancel and leave edit mode
        if (e.Key == Key.Escape && _isEditing)
        {
            grid.CancelEdit(DataGridEditingUnit.Cell);
            grid.CancelEdit(DataGridEditingUnit.Row);
            e.Handled = true;
            return;
        }

        // Ctrl+Enter while editing: commit and move to next row (same column)
        if (e.Key == Key.Return && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && _isEditing)
        {
            var column = grid.CurrentColumn;
            var item = grid.CurrentItem;
            if (item is null || column is null) return;

            int idx = grid.Items.IndexOf(item);
            int next = idx + 1;

            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            grid.CommitEdit(DataGridEditingUnit.Row, true);

            if (next < grid.Items.Count)
            {
                var nextItem = grid.Items[next];
                grid.SelectedItem = nextItem;
                grid.CurrentCell = new DataGridCellInfo(nextItem, column);
                grid.ScrollIntoView(nextItem, column);

                grid.Dispatcher.BeginInvoke(() =>
                {
                    grid.BeginEdit();
                }, System.Windows.Threading.DispatcherPriority.Input);
            }

            e.Handled = true;
            return;
        }

        // Tab: move to next/previous row in edit mode
        if (e.Key != Key.Tab || !_isEditing) return;

        {
            var column = grid.CurrentColumn;
            var item = grid.CurrentItem;
            if (item is null || column is null) return;

            bool forward = !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            int idx = grid.Items.IndexOf(item);
            int next = forward ? idx + 1 : idx - 1;

            if (next < 0 || next >= grid.Items.Count)
            {
                e.Handled = true;
                return;
            }

            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            grid.CommitEdit(DataGridEditingUnit.Row, true);

            var nextItem = grid.Items[next];
            grid.SelectedItem = nextItem;
            grid.CurrentCell = new DataGridCellInfo(nextItem, column);
            grid.ScrollIntoView(nextItem, column);

            grid.Dispatcher.BeginInvoke(() =>
            {
                grid.BeginEdit();
            }, System.Windows.Threading.DispatcherPriority.Input);

            e.Handled = true;
        }
    }
}
