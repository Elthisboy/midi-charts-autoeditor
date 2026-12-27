using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Melanchall.DryWetMidi.Core;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using NAudio.Wave;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>«Analizar una carpeta de canciones»: what it finds and what the fixes leave behind.</summary>
public class LibraryTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "mle_lib_" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_base, "Songs");

    public LibraryTests() => Directory.CreateDirectory(Root);
    public void Dispose() { try { Directory.Delete(_base, true); } catch { /* temp */ } }

    private static void Wav(string path, double seconds)
    {
        using var w = new WaveFileWriter(path, new WaveFormat(44100, 16, 2));
        var r = new Random(4);
        float level = 0;
        for (int i = 0; i < (int)(seconds * 44100); i++)
        {
            if (i % 6000 == 0) level = (float)r.NextDouble() * 0.5f;
            w.WriteSample(level * (float)(r.NextDouble() * 2 - 1));
            w.WriteSample(level * (float)(r.NextDouble() * 2 - 1));
        }
    }

    private static void Png(string path, int size, bool noise = false)
    {
        var px = new byte[size * size * 3];
        if (noise) new Random(1).NextBytes(px);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgr24, null, px, size * 3)));
        using var s = File.Create(path);
        enc.Save(s);
    }

    /// <summary>A song with guitar in the given difficulties, 60 notes over 30 s.</summary>
    private string Song(string name, Difficulty[] guitar, double audioSeconds = 32, bool ini = true)
    {
        var dir = Path.Combine(Root, name);
        Directory.CreateDirectory(dir);
        var file = SongProject.BuildEmptyMidi(120, 480, 32_000, "test");
        var track = new InstrumentTrack(InstrumentType.Guitar);
        foreach (var d in guitar)
            for (int i = 0; i < 60; i++)
                track.NotesByDifficulty[d].Add(new InstrumentNote { StartMs = 1000 + i * 500, DurationMs = 60, Lane = i * 7 % 5 });
        InstrumentMidiParser.ApplyTracks(file, [track]);
        file.Write(Path.Combine(dir, "notes.mid"), true);
        if (audioSeconds > 0) Wav(Path.Combine(dir, "song.wav"), audioSeconds);
        if (ini) File.WriteAllText(Path.Combine(dir, "song.ini"), $"[song]\nname = {name}\nartist = Alguien\nsong_length = 32000\nhopo_frequency = 170\n");
        return dir;
    }

    private static LibrarySong Read(string dir) { var s = LibraryCheck.ReadFiles(dir); LibraryCheck.ReadAudio(s); return s; }

    private static readonly Difficulty[] All = Enum.GetValues<Difficulty>();

    [Fact]
    public void Finds_what_is_wrong_and_nothing_in_a_complete_song()
    {
        var good = Song("Buena", All);
        Png(Path.Combine(good, "album.png"), 500);
        // uncompressed audio is only an observation
        var s = Read(good);
        Assert.DoesNotContain(s.Issues, i => i.Level != CheckLevel.Info);
        Assert.True(s.Has(LibraryProblem.LosslessAudio));
        Assert.InRange(s.SavingBytes, 4_000_000, 5_500_000);

        var bad = Song("Grupo - Mala", [Difficulty.Expert, Difficulty.Hard], audioSeconds: 20, ini: false);
        Png(Path.Combine(bad, "album.png"), 128);
        File.WriteAllBytes(Path.Combine(bad, "video.mp4"), new byte[300_000]);
        File.WriteAllBytes(Path.Combine(bad, "Mala_rb3con"), [.. "CON "u8, .. new byte[600_000]]);
        File.WriteAllBytes(Path.Combine(bad, "algo.dat"), new byte[600_000]);        // unknown: not called junk
        s = Read(bad);
        Assert.Equal(("Mala", "Grupo"), (s.Title, s.Artist));
        foreach (var kind in new[] { LibraryProblem.Difficulties, LibraryProblem.LateNotes, LibraryProblem.PoorCover, LibraryProblem.Metadata, LibraryProblem.Video })
            Assert.True(s.Has(kind), kind.ToString());
        Assert.Contains("Medio, Fácil", s.Issues.Single(i => i.Kind == LibraryProblem.Difficulties).Text);
        Assert.Equal("Mala_rb3con", Path.GetFileName(Assert.Single(s.Issues.Single(i => i.Kind == LibraryProblem.Leftovers).Files!)));

        s = Read(Song("Sin experto", [Difficulty.Medium]));
        Assert.True(s.Has(LibraryProblem.NoExpert));
        Assert.False(s.Has(LibraryProblem.Difficulties));       // nothing to make them from yet
        Assert.True(s.Has(LibraryProblem.NoCover));
    }

    [Fact]
    public void Songs_are_found_at_any_depth_and_the_removed_files_are_not_songs()
    {
        var a = Song(Path.Combine("Pack", "A"), All, 0);
        var b = Song("B", All, 0);
        var removed = Path.Combine(Root, "x" + LibraryCheck.RemovedSuffix, "C");
        Directory.CreateDirectory(removed);
        File.WriteAllText(Path.Combine(removed, "song.ini"), "[song]\n");
        Assert.Equal(new[] { a, b }.Order(), LibraryCheck.FindSongs(Root).Order());

        var songs = new[] { LibraryCheck.ReadFiles(b), LibraryCheck.ReadFiles(b), LibraryCheck.ReadFiles(a) };
        LibraryCheck.MarkDuplicates(songs);
        Assert.Equal([true, true, false], songs.Select(s => s.Has(LibraryProblem.Duplicate)));
    }

    [Fact]
    public async Task Missing_difficulties_are_made_and_the_existing_ones_stay()
    {
        var dir = Song("Una", [Difficulty.Expert, Difficulty.Medium]);
        var midi = Path.Combine(dir, "notes.mid");
        List<(double, int)> Notes(Difficulty d)
        {
            var t = new InstrumentTrack(InstrumentType.Guitar);
            Assert.True(InstrumentMidiParser.PopulateTracks(midi, [t]));
            return t.NotesByDifficulty[d].Select(n => (n.StartMs, n.Lane)).Order().ToList();
        }
        var (expert, medium) = (Notes(Difficulty.Expert), Notes(Difficulty.Medium));
        var original = File.ReadAllBytes(midi);

        await new LibraryFix(Root).ApplyAsync(Read(dir), [LibraryProblem.Difficulties]);

        Assert.Equal(expert, Notes(Difficulty.Expert));
        Assert.Equal(medium, Notes(Difficulty.Medium));
        Assert.NotEmpty(Notes(Difficulty.Hard));
        Assert.NotEmpty(Notes(Difficulty.Easy));
        Assert.False(Read(dir).Has(LibraryProblem.Difficulties));
        Assert.Contains(SongVersions.List(midi), v => File.ReadAllBytes(v.Path).AsSpan().SequenceEqual(original));
    }

    [Fact]
    public async Task What_leaves_a_song_is_kept_next_to_the_library_and_only_what_was_asked_changes()
    {
        var dir = Song("Pesada", All, audioSeconds: 70);
        File.WriteAllBytes(Path.Combine(dir, "video.mp4"), new byte[300_000]);
        File.WriteAllText(Path.Combine(dir, "notes.mid.bak"), "x");
        var wav = File.ReadAllBytes(Path.Combine(dir, "song.wav"));
        var ini = File.ReadAllText(Path.Combine(dir, "song.ini"));
        var fix = new LibraryFix(Root);

        var said = await fix.ApplyAsync(Read(dir), [LibraryProblem.LosslessAudio, LibraryProblem.Video]);

        Assert.DoesNotContain(said, t => t.StartsWith('⚠'));
        Assert.False(File.Exists(Path.Combine(dir, "song.wav")));
        Assert.True(File.Exists(Path.Combine(dir, "notes.mid.bak")));          // not asked for
        Assert.Equal(ini, File.ReadAllText(Path.Combine(dir, "song.ini")));
        var kept = Path.Combine(_base, "Songs" + LibraryCheck.RemovedSuffix, "Pesada");
        Assert.Equal(wav, File.ReadAllBytes(Path.Combine(kept, "song.wav")));
        Assert.True(File.Exists(Path.Combine(kept, "video.mp4")));
        var match = RecordingMatch.Compare(AudioAlign.Envelope([Path.Combine(kept, "song.wav")]), AudioAlign.Envelope([Path.Combine(dir, "song.ogg")]));
        Assert.Equal(RecordingKind.Same, match.Kind);
        Assert.InRange(match.OffsetMs, -3, 3);
        Assert.Single(LibraryCheck.FindSongs(_base));
    }

    [Fact]
    public async Task A_cover_is_only_replaced_by_a_bigger_one()
    {
        var dir = Song("Con foto", All, 0);
        Png(Path.Combine(dir, "album.png"), 256);
        var file = Path.Combine(_base, "x.png");
        LibraryFix Fix(int size)
        {
            Png(file, size);
            var bytes = File.ReadAllBytes(file);
            return new LibraryFix(Root) { FindCover = (_, _) => Task.FromResult<byte[]?>(bytes) };
        }
        await Fix(200).ApplyAsync(LibraryCheck.ReadFiles(dir), [LibraryProblem.PoorCover]);
        Assert.Equal((256, 256), LibraryCheck.CoverSize(Path.Combine(dir, "album.png")));

        await Fix(1000).ApplyAsync(LibraryCheck.ReadFiles(dir), [LibraryProblem.PoorCover]);
        Assert.Equal(Path.Combine(dir, "album.jpg"), SongSummary.FindCover(dir));
        Assert.Equal((1000, 1000), LibraryCheck.CoverSize(Path.Combine(dir, "album.jpg")));

        // and a heavy one loses weight
        File.Delete(Path.Combine(dir, "album.jpg"));
        Png(Path.Combine(dir, "album.png"), 1300, noise: true);
        var s = LibraryCheck.ReadFiles(dir);
        Assert.True(s.Has(LibraryProblem.HeavyCover));
        await new LibraryFix(Root).ApplyAsync(s, [LibraryProblem.HeavyCover]);
        Assert.Equal((1024, 1024), LibraryCheck.CoverSize(SongSummary.FindCover(dir)!));
    }

    [Fact]
    public async Task A_missing_song_ini_is_written_and_a_full_one_keeps_every_key()
    {
        var dir = Song("Grupo - Tema", All, 32, ini: false);
        await new LibraryFix(Root).ApplyAsync(Read(dir), [LibraryProblem.Metadata]);
        var ini = SongIni.TryLoad(dir)!;
        Assert.Equal(("Tema", "Grupo"), (ini.Get("name"), ini.Get("artist")));
        Assert.InRange(ini.GetInt("song_length", 0), 31_900, 32_100);

        File.WriteAllText(Path.Combine(dir, "song.ini"), "[song]\nname = Otro\nartist = Quien\nsong_length = 0\ndelay = 30\n");
        await new LibraryFix(Root).ApplyAsync(Read(dir), [LibraryProblem.Metadata]);
        ini = SongIni.TryLoad(dir)!;
        Assert.Equal(("Otro", "Quien", "30"), (ini.Get("name"), ini.Get("artist"), ini.Get("delay")));
        Assert.InRange(ini.GetInt("song_length", 0), 31_900, 32_100);
    }

    [Fact]
    public void The_cover_search_only_takes_the_same_song()
    {
        static string T(string title, string artist, string album, int seconds, string url) =>
            $$"""{"title":"{{title}}","duration":{{seconds}},"artist":{"name":"{{artist}}"},"album":{"title":"{{album}}","cover_xl":"{{url}}"} }""";
        string json = "{\"data\":[" + string.Join(",",
            T("Take On Me (MTV Unplugged)", "a-ha", "MTV Unplugged", 253, "live"),
            T("Take On Me", "Otro Grupo", "Hunting High and Low", 225, "cover"),
            T("Take On Me", "a-ha", "Grandes éxitos", 226, "best"),
            T("Take On Me", "a-ha", "Hunting High and Low", 230, "album")) + "]}";
        Assert.Equal("album", CoverSearch.Pick(json, "A-Ha", "Take on Me (2x Bass Pedal)", "Hunting High And Low", 225_000));
        Assert.Equal("best", CoverSearch.Pick(json, "a-ha", "Take On Me", "", 226_000));
        Assert.Null(CoverSearch.Pick(json, "Reel Big Fish", "Take On Me", "", 0));
        Assert.Null(CoverSearch.Pick("{\"error\":{}}", "a", "b", "", 0));
    }

    [Fact]
    public void Stems_are_judged_as_one_song()
    {
        AudioQualityReport Q(double? cutoff, double rms, double clip = 0, int rate = 44100) =>
            new() { SampleRate = rate, Channels = 2, CutoffHz = cutoff, RmsDb = rms, ClippedShare = clip, DurationMs = 1000 };
        Assert.Equal(AudioQualityLevel.Good, LibraryCheck.Together([Q(6000, -25), Q(null, -20), Q(null, -90)]).Level);     // a bass has no treble
        Assert.True(LibraryCheck.Together([Q(9000, -20), Q(11000, -20)]).IsBad);
        Assert.Contains("no se puede leer", LibraryCheck.Together([Q(null, -20), new AudioQualityReport()]).Summary);
    }

    /// <summary>Runs on an STA thread with a dispatcher, as the window does.</summary>
    private static void Ui(Func<Task> work) => ImportIntoSongTests.Sta(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        if (Application.Current is null) { var app = new App(); app.InitializeComponent(); }
        var task = work();
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        if (!task.IsCompleted) Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        return 0;
    });

    [Fact]
    public void The_window_lists_filters_and_fixes_but_never_the_song_open_in_the_editor()
    {
        var a = Song("Falta", [Difficulty.Expert], 32);
        var b = Song("Abierta", [Difficulty.Expert], 32);
        Song("Completa", All, 32);
        var open = File.ReadAllBytes(Path.Combine(b, "notes.mid"));
        Ui(async () =>
        {
            var cache = new LibraryAudioCache(Path.Combine(_base, "cache.json"));
            var vm = new LibraryViewModel(() => b, cache);
            await vm.AnalyzeAsync(Root);
            Assert.Equal(3, vm.Songs.Count);
            Assert.All(vm.Songs, s => Assert.True(s.AudioDone));
            Assert.False(vm.FixCommand.CanExecute(null));                // nothing marked: nothing to do

            vm.FilterIndex = vm.FilterNames.ToList().FindIndex(n => n.StartsWith("Faltan"));                                          // «Faltan dificultades»
            Assert.Equal(2, vm.View.Count);
            vm.MarkCommand.Execute(null);
            Assert.Equal(2, vm.MarkedCount);
            foreach (var f in vm.Fixes) f.On = f.Kinds.Contains(LibraryProblem.Difficulties);

            if (Environment.GetEnvironmentVariable("MLE_LIBRARY_OUT") is { Length: > 0 } outDir)
            {
                vm.FilterIndex = 0;
                var win = new LibraryWindow(vm, "") { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowInTaskbar = false, ShowActivated = false };
                win.Show();
                await Task.Delay(300);
                var rtb = new RenderTargetBitmap((int)win.ActualWidth, (int)win.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(win);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using (var s = File.Create(Path.Combine(outDir, "library.png"))) enc.Save(s);
                win.Close();
            }

            await vm.FixAsync();
            Assert.False(LibraryCheck.ReadFiles(a).Has(LibraryProblem.Difficulties));
            Assert.Equal(open, File.ReadAllBytes(Path.Combine(b, "notes.mid")));
            Assert.Contains("abierta", vm.Songs.Single(s => s.Folder == b).Status);
            vm.FilterIndex = 0;                                          // the list saved is the one on screen
            Assert.Contains("Falta", vm.ToCsv());
            // the second look does not decode anything again
            Assert.NotNull(new LibraryAudioCache(Path.Combine(_base, "cache.json")).Get(new FileInfo(Path.Combine(a, "song.wav"))));
        });
    }
}
