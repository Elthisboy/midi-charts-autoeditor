using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using MidiLyricEditor.Controls;
using MidiLyricEditor.Converters;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>The two themes, read from the source files: colours in one place, legible, and every name that is used exists.</summary>
public class ThemeTests
{
    private static string App([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "..", "MidiLyricEditor");
    private static string Read(string file) => File.ReadAllText(Path.Combine(App(), file));

    private static Dictionary<string, string> Palette(string name) =>
        Regex.Matches(Read($"Themes/{name}.xaml"), "x:Key=\"([^\"]+)\"\\s+Color=\"(#[0-9A-Fa-f]+)\"").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            double c = int.Parse(hex[^6..].Substring(at, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(0) + 0.7152 * Channel(2) + 0.0722 * Channel(4);
    }

    [Fact]
    public void The_two_themes_have_the_same_names()
    {
        var keys = Palette("Grafito").Keys.Order().ToList();
        Assert.True(keys.Count > 60);
        Assert.Equal(keys, Palette("Oscuro").Keys.Order());
    }

    [Theory]
    [InlineData("Grafito")]
    [InlineData("Oscuro")]
    public void Text_has_enough_contrast(string theme)
    {
        var p = Palette(theme);
        foreach (var (text, back) in new[]
                 {
                     ("Text.Fg", "Win.Bg"), ("Text.Dim", "Win.Bg"), ("Text.Faint", "Win.Bg"), ("Text.Ok", "Win.Bg"), ("Text.Bad", "Win.Bg"), ("Text.Warn", "Win.Bg"),
                     ("Text.Faint", "Panel.Bg"), ("Ctrl.Fg", "Btn.Bg"), ("Ctrl.Fg", "Input.Bg"), ("Toggle.Checked.Fg", "Toggle.Checked.Bg"), ("Primary.Fg", "Primary.Bg"),
                     ("Generate.Fg", "Generate.Bg"), ("Accent.Fg", "Accent"), ("Tape.Fg", "Tape.Bg"), ("Text.Dim", "Channel.Selected"), ("Light.OnFg", "Light.On"),
                     ("Screen.Fg", "Screen.Bg"), ("Screen.Dim", "Screen.Bg"), ("Accent", "Screen.Bg"), ("Generate.Fg", "Toast.Info"), ("Generate.Fg", "Toast.Success"), ("Generate.Fg", "Toast.Error"),
                 })
        {
            double a = Luminance(p[text]), b = Luminance(p[back]), contrast = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
            Assert.True(contrast >= 4.5, $"{theme}: {text} sobre {back} = {contrast:0.00}");
        }
    }

    [Fact]
    public void Windows_have_no_colours_of_their_own()
    {
        var loose = Directory.GetFiles(App(), "*.xaml").SelectMany(f => Regex.Matches(File.ReadAllText(f), "=\"(#[0-9A-Fa-f]{3,8}|White|Black|Red|Gray|Blue)\"")
            .Select(m => $"{Path.GetFileName(f)}: {m.Value}")).ToList();
        Assert.Empty(loose);
    }

    /// <summary>A name with a typo is not an error when compiling: it fails (or paints nothing) when the window opens.</summary>
    [Fact]
    public void Every_resource_that_is_used_exists()
    {
        var shared = Regex.Matches(Read("Themes/Grafito.xaml") + Read("Themes/DarkTheme.xaml") + Read("Themes/EditorStyles.xaml") + Read("App.xaml"), "x:Key=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        var missing = new List<string>();
        foreach (var f in Directory.GetFiles(App(), "*.xaml").Concat(Directory.GetFiles(Path.Combine(App(), "Themes"), "*.xaml")))
        {
            var text = File.ReadAllText(f);
            var own = Regex.Matches(text, "x:Key=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
            missing.AddRange(Regex.Matches(text, "\\{(?:Static|Dynamic)Resource ([A-Za-z][\\w.]*)\\}").Select(m => m.Groups[1].Value).Distinct()
                .Where(k => !own.Contains(k) && !shared.Contains(k)).Select(k => $"{Path.GetFileName(f)}: {k}"));
        }
        foreach (var f in Directory.GetFiles(App(), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
            missing.AddRange(Regex.Matches(File.ReadAllText(f), "Theme\\.Brush\\(\"([^\"]+)\"\\)").Select(m => m.Groups[1].Value).Where(k => !shared.Contains(k)).Select(k => $"{Path.GetFileName(f)}: {k}"));
        Assert.Empty(missing);
    }

    [Fact]
    public void An_unknown_theme_is_the_usual_one()
    {
        Assert.Equal(Theme.Grafito, Theme.Normalize(null));
        Assert.Equal(Theme.Grafito, Theme.Normalize("Rosa"));
        Assert.Equal(Theme.Oscuro, Theme.Normalize("Oscuro"));
    }
}

public class AiStampTests
{
    /// <summary>The same files with the other line ending are the same AI: nothing to download again.</summary>
    [Fact]
    public void Line_endings_do_not_ask_for_a_new_installation()
    {
        static string Sha(string s) => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..16];
        string[] files = ["torch==1\n", "a==1\nb==2\n"];
        Assert.True(Services.VocalAi.VocalAiEnvironment.StampMatches(Sha("torch==1\na==1\nb==2\n"), files));
        Assert.True(Services.VocalAi.VocalAiEnvironment.StampMatches(Sha("torch==1\na==1\r\nb==2\r\n") + "\n", files));
        Assert.False(Services.VocalAi.VocalAiEnvironment.StampMatches(Sha("torch==2\na==1\nb==2\n"), files));
    }
}

/// <summary>What the main window shows: channels, phrases, warnings, the link of the start screen and the export window.</summary>
[Collection("AppSettings")]
public class BoardTests
{
    private static void WithSong(Action<MainViewModel> test)
    {
        var folder = Path.Combine(Path.GetTempPath(), "mle_board_" + Guid.NewGuid().ToString("N"), "Banda - Tema");
        Directory.CreateDirectory(folder);
        try
        {
            using (var w = new NAudio.Wave.WaveFileWriter(Path.Combine(folder, "song.wav"), new NAudio.Wave.WaveFormat(8000, 16, 1))) w.Write(new byte[16000 * 20], 0, 16000 * 20);
            var made = SongProject.Create(new SongProject.Options { Folder = folder, Title = "Tema", Artist = "Banda", Bpm = 120, AudioPath = Path.Combine(folder, "song.wav") });
            ImportIntoSongTests.Sta(() =>
            {
                var vm = new MainViewModel();
                Assert.True(vm.LoadMidiFile(made.MidiPath));
                var words = new[] { "Ho-", "la", "a", "to-", "dos", "Y", "a-", "diós" };
                var notes = words.Select((t, i) => { double at = 2000 + i * 400 + (i > 4 ? 3000 : 0); return new VocalNote { StartMs = at, EndMs = at + 300, MidiPitch = 60 + i, Text = t }; }).ToList();
                vm.ImportVocalNotes(notes, VoiceId.Main, replace: true);
                vm.EnableBoard();
                Settle();
                test(vm);
                return 0;
            });
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(folder)!, true); } catch (IOException) { } }
    }

    private static void Settle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    [Fact]
    public void Every_part_is_a_channel_and_an_empty_one_offers_to_fill_it() => WithSong(vm =>
    {
        Assert.Equal(["Voz", "Guitarra", "Bajo", "Batería", "Teclado"], vm.Channels.Select(c => c.Title).OrderBy(t => Array.IndexOf(["Voz", "Guitarra", "Bajo", "Batería", "Teclado"], t)));
        var voice = vm.Channels[0];
        Assert.True(voice.HasNotes);
        Assert.True(voice.IsSelected);
        Assert.All(vm.Channels.Skip(1), c => Assert.True(c.IsEmpty));
        Assert.All(vm.Channels.Skip(1), c => Assert.Equal(["F", "M", "D", "X"], c.Lights.Select(l => l.Letter)));
        Assert.IsType<GeneralChannel>(vm.Strips[^1]);
        Assert.Equal(vm.Channels.Count + 1, vm.Strips.Count);
    });

    [Fact]
    public void Generating_from_a_channel_remembers_which_instrument() => WithSong(vm =>
    {
        vm.Channels.First(c => c.Instrument == InstrumentType.Bass).GenerateCommand.Execute(null);
        Assert.Equal(InstrumentType.Bass, vm.GenerateFocus);
    });

    [Fact]
    public void The_lyrics_are_read_by_phrases_and_one_is_chosen_with_a_click() => WithSong(vm =>
    {
        Assert.Equal(vm.PhrasesOf(VoiceId.Main).Count, vm.PhraseLines.Count);
        Assert.Contains("Hola a todos", string.Join(" ", vm.PhraseLines.Select(p => p.Text)));
        Assert.DoesNotContain(vm.PhraseLines, p => p.Text.Contains('-'));
        var last = vm.PhraseLines[^1];
        vm.GoToPhrase(last);
        Assert.Same(last, vm.CurrentPhrase);
        Assert.InRange(vm.CurrentTimeMs, last.StartMs - 600, last.EndMs);
        Assert.Equal(8, vm.BoardNotes!.Count);
    });

    [Fact]
    public void Phrases_and_syllables_are_one_or_the_other() => WithSong(vm =>
    {
        Assert.True(vm.ShowPhrases);
        vm.ShowSyllables = true;
        Assert.False(vm.ShowPhrases);
        vm.ShowSyllables = false;                             // pressing the lit button does not leave both off
        Assert.True(vm.ShowSyllables);
        vm.ShowPhrases = true;
        Assert.False(vm.ShowSyllables);
    });

    [Fact]
    public void The_export_window_says_first_what_is_wrong_and_fixes_the_voices() => WithSong(vm =>
    {
        var note = vm.NotesOf(VoiceId.Main)[0];
        note.EndMs = note.StartMs + 20;                       // too short for the game
        var export = new ExportSongViewModel(vm);
        Assert.Contains(export.Warnings, w => w.IsVoice && w.CanFix);
        Assert.Contains(export.Missing, m => m.Contains("carátula"));
        Assert.DoesNotContain(export.Missing, m => m.Contains("audio"));
        Assert.True(export.Parts.First(p => p.Name == "Voz").IsOn);
        Assert.False(export.Parts.First(p => p.Name == "Guitarra").IsOn);
        Assert.True(export.ExportCommand.CanExecute(null));   // the warnings never stop it
        export.FixVoicesCommand.Execute(null);
        Assert.DoesNotContain(export.Warnings, w => w.IsVoice && w.CanFix);

        bool closed = false;
        export.CloseRequested += () => closed = true;
        var see = new ExportWarning("0:02", "Voz", "x", 2000, true, false);
        export.SeeCommand.Execute(see);
        Assert.True(closed);
        Assert.Same(see, export.GoTo);
    });

    [Fact]
    public void The_destination_is_one_path() => WithSong(vm =>
    {
        var export = new ExportSongViewModel(vm) { FullPath = @"D:\Juegos\Songs\Banda - Tema\" };
        Assert.Equal(@"D:\Juegos\Songs", export.BaseFolder);
        Assert.Equal("Banda - Tema", export.FolderName);
        export.FullPath = @"D:\Tema";
        Assert.Equal(@"D:\", export.BaseFolder);
        Assert.Equal(@"D:\Tema", export.Destination);
        export.FullPath = "Tema";                             // no folder to put it in
        Assert.False(export.ExportCommand.CanExecute(null));
    });

    [Fact]
    public void The_link_of_the_start_screen_goes_to_the_import_window_once() => ImportIntoSongTests.Sta(() =>
    {
        var vm = new MainViewModel();
        int asked = 0;
        vm.FromUrlRequested += () => asked++;
        vm.StartLink = "hola";
        Assert.False(vm.CreateFromLinkCommand.CanExecute(null));
        vm.StartLink = " https://youtu.be/x ";
        Assert.True(vm.CreateFromLinkCommand.CanExecute(null));
        vm.CreateFromLinkCommand.Execute(null);
        Assert.Equal(1, asked);
        Assert.Equal("https://youtu.be/x", vm.TakeStartLink());
        Assert.Equal("", vm.TakeStartLink());
        return 0;
    });

    [Fact]
    public void Every_part_has_its_sign()
    {
        foreach (var part in new object[] { "Voz", "Armonía 2", "3 armonías", "Guitarra", "Bajo", "Batería", "Teclado", VoiceId.Main, InstrumentType.Drums })
            Assert.False(PartIcon.For(part)!.Bounds.IsEmpty);
        Assert.Null(PartIcon.For("General"));
    }

    [Fact]
    public void A_short_hint_drops_the_measurements_and_keeps_downloads_and_credits()
    {
        var s = ShortHintConverter.Shorten("Escribe la guitarra entera: acierta el 71 % de los ataques. Calca el 66 % de las figuras. Necesita Node.js; descarga ≈ 710 MB. Built with Autochart.");
        Assert.Equal("Escribe la guitarra entera. Necesita Node.js; descarga ≈ 710 MB. Built with Autochart.", s);
        Assert.Equal("Solo 5 % más.", ShortHintConverter.Shorten("Solo 5 % más."));
    }
}
