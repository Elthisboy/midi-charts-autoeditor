using MidiLyricEditor.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MidiLyricEditor.ViewModels;

namespace MidiLyricEditor;

/// <summary>Phrase-by-phrase lyric editor (translation / writing new lyrics).</summary>
public partial class PhraseEditorWindow : Window
{
    public PhraseEditorWindow(PhraseEditorViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.PasteRequested += OnPasteRequested;
        PreviewKeyDown += (_, e) =>
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (ctrl && e.Key == Key.Z && Keyboard.FocusedElement is not TextBox) { vm.UndoCommand.Execute(null); e.Handled = true; }
            if (ctrl && e.Key == Key.Enter) { vm.ApplyAllCommand.Execute(null); e.Handled = true; }
        };
    }

    private void OnPasteRequested()
    {
        if (DataContext is not PhraseEditorViewModel vm) return;

        var win = new Window
        {
            Title = L.T("Pegar letra completa"), Width = 640, Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Background = Services.Theme.Brush("Win.Bg"), Foreground = Services.Theme.Brush("Text.Fg"), FontFamily = (System.Windows.Media.FontFamily)FindResource("UiFont"),
        };
        var dock = new DockPanel { Margin = new Thickness(12) };
        dock.Children.Add(new TextBlock
        {
            Text = L.F($"Una línea por frase, en el mismo orden que la canción ({vm.Rows.Count} frases). Las líneas vacías se ignoran."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
        });
        DockPanel.SetDock(dock.Children[0], Dock.Top);

        var ok = new Button { Content = L.T("Asignar a las frases"), Style = (Style)FindResource("TbBtn"), Margin = new Thickness(8, 0, 0, 0), IsDefault = false };
        var fix = new Button
        {
            Content = L.T("Arreglar letra"), Style = (Style)FindResource("TbBtn"),
            ToolTip = L.T("Números a letras según el idioma («21» → «veintiuno» / «twenty one»), «x2» y encabezados [Coro], apóstrofos y espacios dobles"),
        };
        var fixInfo = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        var bottom = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(ok, Dock.Right);
        DockPanel.SetDock(fix, Dock.Right);
        bottom.Children.Add(ok);
        bottom.Children.Add(fix);
        bottom.Children.Add(fixInfo);
        DockPanel.SetDock(bottom, Dock.Bottom);
        dock.Children.Add(bottom);

        var tb = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 14,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = string.Join("\n", vm.Rows.Select(r => r.NewText)),
        };
        dock.Children.Add(tb);
        ok.Click += (_, _) => { vm.PasteLines(tb.Text); win.DialogResult = true; };
        fix.Click += (_, _) =>
        {
            var lang = vm.Language switch
            {
                Services.SyllableLanguage.Spanish => "es",
                Services.SyllableLanguage.English => "en",
                _ => Services.LyricsCheck.DetectLanguage(tb.Text) ?? "en",
            };
            var r = Services.LyricsFixer.Fix(tb.Text, lang);
            if (!r.Changed) { fixInfo.Text = L.T("Nada que arreglar."); return; }
            // through the selection, so Ctrl+Z in the box undoes it
            tb.Focus();
            tb.SelectAll();
            tb.SelectedText = r.Text;
            fixInfo.Text = L.X("{0} cambio{1} (Ctrl+Z para deshacer): {2}{3}", r.Changes.Count, r.Changes.Count == 1 ? "" : "s", string.Join(", ", r.Changes.Take(4).Select(c => c.To.Length == 0 ? L.F($"sin «{c.From}»") : $"{c.From} → {c.To}")), r.Changes.Count > 4 ? "…" : "");
        };
        win.Content = dock;
        win.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        win.ShowDialog();
    }
}
