using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using NAudio.Wave;
using Xunit;

namespace MidiLyricEditor.Tests;

public class UltraStarBatchTests
{
    private const string Karaoke = """
        #TITLE:Doggy Style
        #ARTIST:31 Minutos
        #GENRE:Infantil
        #YEAR:2004
        #BPM:120
        #GAP:500
        : 0 4 0 Nues
        : 4 4 2 tro
        : 8 4 4  a
        : 12 4 4 mo
        - 18
        * 20 4 5 ya
        * 24 4 5  se
        : 28 4 4  fue
        E
        """;

    private const string Duet = """
        #TITLE:A dos voces
        #ARTIST:Banda
        #BPM:120
        #GAP:0
        #DUETSINGERP1:Ana
        #DUETSINGERP2:Beto
        P 1
        : 0 4 0 u
        : 4 4 0 no
        - 10
        P 2
        : 12 4 2 dos
        : 16 4 2  tres
        E
        """;

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "mle_batch_" + Guid.NewGuid().ToString("N"));

    /// <summary>A karaoke folder like the ones UltraStar keeps: the .txt, its audio and a cover.</summary>
    private static string MakeSong(string root, string folderName, string text, string audioName, double seconds = 4.0)
    {
        var dir = Path.Combine(root, folderName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, folderName + ".txt"), text.Replace("#MP3:", "#MP3:"));
        var audio = Path.Combine(dir, audioName);
        using (var w = new WaveFileWriter(audio, new WaveFormat(8000, 16, 1)))
            w.Write(new byte[(int)(8000 * 2 * seconds)], 0, (int)(8000 * 2 * seconds));
        File.WriteAllBytes(Path.Combine(dir, folderName + ".jpg"), [0xFF, 0xD8, 0xFF, 0xDB]);
        return dir;
    }

    [Fact]
    public void A_whole_ultrastar_library_is_listed_with_what_each_song_has()
    {
        var root = TempDir();
        try
        {
            MakeSong(root, "31 Minutos - Doggy Style", Karaoke, "cancion.wav");
            MakeSong(root, "Banda - A dos voces", Duet, "cancion.wav");
            // a folder that is not a karaoke at all
            Directory.CreateDirectory(Path.Combine(root, "Notas"));
            File.WriteAllText(Path.Combine(root, "Notas", "leeme.txt"), "esto no es un karaoke");

            var songs = UltraStarScan.Scan(root, CancellationToken.None);

            Assert.Equal(2, songs.Count);
            var doggy = songs.Single(s => s.Title == "Doggy Style");
            Assert.Equal("31 Minutos", doggy.Artist);
            Assert.Equal(7, doggy.NoteCount);
            Assert.Equal(1, doggy.Singers);
            Assert.True(doggy.CanConvert);
            Assert.EndsWith(".jpg", doggy.Cover);
            Assert.Equal("31 Minutos - Doggy Style", doggy.FolderName);

            var duet = songs.Single(s => s.Title == "A dos voces");
            Assert.Equal(2, duet.Singers);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Every_karaoke_becomes_a_song_folder_the_game_can_read()
    {
        var root = TempDir();
        var dest = Path.Combine(root, "salida");
        try
        {
            MakeSong(root, "31 Minutos - Doggy Style", Karaoke, "cancion.wav");
            MakeSong(root, "Banda - A dos voces", Duet, "cancion.wav");
            var songs = UltraStarScan.Scan(Path.Combine(root), CancellationToken.None)
                                     .Where(s => !s.Folder.StartsWith(dest, StringComparison.OrdinalIgnoreCase)).ToList();

            var reports = await new UltraStarBatchRunner().RunAsync(songs, new BatchOptions
            {
                Destination = dest,
                GenerateInstruments = false,      // the AI engine is not part of the test
                Charter = "Yo",
            }, new Progress<BatchStep>(), new Progress<string>(), CancellationToken.None);

            Assert.All(reports, r => Assert.True(r.Ok, r.Message));
            var folder = Path.Combine(dest, "31 Minutos - Doggy Style");
            Assert.True(File.Exists(Path.Combine(folder, "notes.mid")));
            Assert.True(File.Exists(Path.Combine(folder, "song.ini")));
            Assert.True(File.Exists(Path.Combine(folder, "song.wav")));    // audio with the name the game reads
            Assert.True(File.Exists(Path.Combine(folder, "album.jpg")));
            Assert.False(File.Exists(Path.Combine(folder, "31 Minutos - Doggy Style.txt")));   // the karaoke file stays out
            Assert.False(Directory.Exists(Path.Combine(dest, UltraStarBatchRunner.WorkFolderName)));   // cleaned up

            var ini = SongIni.TryLoad(folder)!;
            Assert.Equal("Doggy Style", ini.Get("name"));
            Assert.Equal("31 Minutos", ini.Get("artist"));
            Assert.Equal("Infantil", ini.Get("genre"));
            Assert.Equal("2004", ini.Get("year"));
            Assert.Equal("Yo", ini.Get("charter"));

            // the exported chart really holds the voice of the karaoke
            var service = new MidiLyricService();
            service.Load(Path.Combine(folder, "notes.mid"));
            var notes = service.GetAllVoiceVocalNotes();
            Assert.Equal(7, notes.Count(n => n.Voice == VoiceId.Main));
            Assert.Equal("Nues-", notes[0].Text);
            Assert.NotEmpty(service.GetOverdrive());          // the golden notes became Star Power

            // the duet went to V0 + one harmony per singer
            var duetService = new MidiLyricService();
            duetService.Load(Path.Combine(dest, "Banda - A dos voces", "notes.mid"));
            var duetNotes = duetService.GetAllVoiceVocalNotes();
            Assert.Equal(4, duetNotes.Count(n => n.Voice == VoiceId.Main));
            Assert.Equal(2, duetNotes.Count(n => n.Voice == VoiceId.Harmony1));
            Assert.Equal(2, duetNotes.Count(n => n.Voice == VoiceId.Harmony2));

            // running it again leaves the finished songs alone
            var again = await new UltraStarBatchRunner().RunAsync(songs, new BatchOptions
            {
                Destination = dest, GenerateInstruments = false, SkipExisting = true,
            }, new Progress<BatchStep>(), new Progress<string>(), CancellationToken.None);
            Assert.All(again, r => Assert.True(r.Skipped));

            var report = UltraStarBatchRunner.WriteReport(dest, reports);
            Assert.Contains("OK", File.ReadAllText(report));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void What_the_ai_generates_becomes_tracks_with_star_power_and_fills()
    {
        // what chartai.py hands back: notes in milliseconds, one list per difficulty
        static Dictionary<string, List<ChartAiNote>> Part(int lanes, double step, int count)
        {
            var rows = new List<ChartAiNote>();
            for (int i = 0; i < count; i++)
                rows.Add(new ChartAiNote { StartMs = 1000 + i * step, LengthMs = 120, Lane = i % lanes, Velocity = 100 });
            return new Dictionary<string, List<ChartAiNote>>
            {
                ["expert"] = rows,
                ["hard"] = rows.Where((_, i) => i % 2 == 0).ToList(),
                ["medium"] = rows.Where((_, i) => i % 3 == 0).ToList(),
                ["easy"] = rows.Where((_, i) => i % 4 == 0).ToList(),
            };
        }
        var result = new ChartAiResult
        {
            Bpm = 120,
            Drums = Part(4, 250, 240),
            Bass = Part(5, 500, 120),
        };

        var grid = TempoGrid.Fixed(120, 4, 90_000);
        var report = new BatchSongReport { Song = new BatchSong { Folder = "x", TxtPath = "x.txt" } };
        var tracks = UltraStarBatchRunner.BuildTracks(result, new BatchOptions
        {
            Destination = "x", Drums = true, Bass = true, Guitar = true, Keys = false, StarPower = true,
        }, grid, 90_000, report);

        // only the parts the AI actually made, with all four difficulties
        Assert.Equal([InstrumentType.Drums, InstrumentType.Bass], tracks.Select(t => t.Instrument));
        var drums = tracks[0];
        Assert.Equal(240, drums.NotesByDifficulty[Difficulty.Expert].Count);
        Assert.Equal(120, drums.NotesByDifficulty[Difficulty.Hard].Count);
        Assert.Equal(360, report.InstrumentNotes);

        // star power on every part and activation fills on the drums, like the single-song flow
        Assert.NotEmpty(drums.PhrasesOf(PhraseKind.StarPower));
        Assert.NotEmpty(drums.PhrasesOf(PhraseKind.DrumFill));
        Assert.NotEmpty(tracks[1].PhrasesOf(PhraseKind.StarPower));
        Assert.Empty(tracks[1].PhrasesOf(PhraseKind.DrumFill));

        // and without the option there are no phrases at all
        var plain = UltraStarBatchRunner.BuildTracks(result, new BatchOptions { Destination = "x", StarPower = false }, grid, 90_000);
        Assert.Empty(plain[0].PhrasesOf(PhraseKind.StarPower));
    }

    [Fact]
    public void The_progress_of_the_queue_counts_the_song_being_done()
    {
        Assert.Equal(0, new BatchStep(1, 10, "a", "", 0).TotalPct);
        Assert.Equal(5, new BatchStep(1, 10, "a", "", 50).TotalPct);
        Assert.Equal(10, new BatchStep(2, 10, "a", "", 0).TotalPct);
        Assert.Equal(100, new BatchStep(10, 10, "a", "", 100).TotalPct);
    }
}
