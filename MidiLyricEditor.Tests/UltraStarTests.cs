using System.IO;
using System.Text;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

public class UltraStarParseTests
{
    private const string Sample = """
        #TITLE:Prueba
        #ARTIST:Yo
        #CREATOR:Coppo
        #MP3:prueba.mp3
        #BPM:120
        #GAP:1000
        : 0 4 0 Ho
        : 4 4 2 la
        : 8 4 4  mun
        : 12 2 4 do
        : 14 2 4 ~
        - 18
        * 20 4 5 Do
        * 24 4 5 ra
        F 28 4 5 da
        E
        """;

    [Fact]
    public void Header_notes_and_lines_are_read()
    {
        var song = UltraStarSong.Parse(Sample);

        Assert.Equal("Prueba", song.Title);
        Assert.Equal("Yo", song.Artist);
        Assert.Equal("Coppo", song.Creator);
        Assert.Equal(120, song.Bpm);
        Assert.Equal(1000, song.GapMs);
        Assert.Equal(8, song.Notes.Count);
        Assert.Equal(2, song.Lines.Count);
        Assert.Equal(5, song.Lines[0].Notes.Count);
        Assert.True(song.Lines[1].HasGolden);
        Assert.False(song.IsDuet);

        // beat 0 is the GAP, and one beat is a quarter of the BPM unit: 60000 / (120 · 4) = 125 ms
        Assert.Equal(1000, song.BeatToMs(0));
        Assert.Equal(1500, song.BeatToMs(4));
        Assert.Equal("Hola mundo", song.Lines[0].Text);
    }

    [Fact]
    public void A_karaoke_chart_becomes_notes_the_game_understands()
    {
        var song = UltraStarSong.Parse(Sample);
        var r = UltraStarImport.Build(song, new UltraStarImportOptions { GoldenAsOverdrive = true });

        // syllables: "-" joins the pieces of a word, "~" is a held syllable ("+"), F is spoken ("#")
        Assert.Equal(["Ho-", "la", "mun-", "do", "+", "Do-", "ra-", "da#"], r.Notes.Select(n => n.Text));
        Assert.Equal(1, r.Continuations);
        Assert.Equal(1, r.SpokenNotes);

        // pitch 0 is C4 and the times come from the GAP + beats
        Assert.Equal(60, r.Notes[0].MidiPitch);
        Assert.Equal(1000, r.Notes[0].StartMs);
        Assert.Equal(1500, r.Notes[0].EndMs);

        // one phrase per lyric line, and the golden line becomes Star Power over its phrase
        Assert.Equal(2, r.Phrases.Count);
        Assert.All(r.Phrases, p => Assert.Equal(VoiceId.Main, p.Voice));
        var od = Assert.Single(r.Overdrive);
        Assert.Equal(MidiLyricService.OverdrivePitch, od.Pitch);
        Assert.Equal(r.Phrases[1].StartMs, od.StartMs);
        Assert.Equal(r.Phrases[1].EndMs, od.EndMs);

        // every note lies inside its phrase: that is what the game shows and scores
        Assert.All(r.Notes, n => Assert.Contains(r.Phrases, p => n.StartMs >= p.StartMs && n.EndMs <= p.EndMs));
    }

    [Fact]
    public void The_offset_moves_everything_and_the_voice_is_the_chosen_one()
    {
        var song = UltraStarSong.Parse(Sample);
        var r = UltraStarImport.Build(song, new UltraStarImportOptions { Voice = VoiceId.Harmony2, OffsetMs = -750 });

        Assert.Equal(250, r.Notes[0].StartMs);
        Assert.All(r.Notes, n => Assert.Equal(VoiceId.Harmony2, n.Voice));
        Assert.All(r.Phrases, p => Assert.Equal(VoiceId.Harmony2, p.Voice));
        Assert.Empty(r.Overdrive);   // Star Power only belongs to the lead voice
    }

    [Fact]
    public void Notes_too_short_to_score_grow_into_the_gap_without_overlapping()
    {
        // 400 BPM → one beat is 37,5 ms: the length the game cannot score
        var song = UltraStarSong.Parse("#BPM:400\n#GAP:0\n: 0 1 0 ti\n: 4 1 0 ta\nE");
        var grown = UltraStarImport.Build(song, new UltraStarImportOptions { GrowShort = true });
        var raw = UltraStarImport.Build(song, new UltraStarImportOptions { GrowShort = false });

        Assert.Equal(2, grown.ShortNotes);
        Assert.Equal(VocalCheck.MinNoteMs, grown.Notes[0].DurationMs);
        Assert.True(grown.Notes[0].EndMs <= grown.Notes[1].StartMs);
        Assert.True(raw.Notes[0].DurationMs < VocalCheck.MinNoteMs);
    }

    [Fact]
    public void A_chart_written_out_of_range_is_moved_by_octaves_keeping_its_shape()
    {
        var song = UltraStarSong.Parse("#BPM:120\n#GAP:0\n: 0 4 40 al\n: 4 4 47 to\nE");   // C4+40 y C4+47
        var fitted = UltraStarImport.Build(song, new UltraStarImportOptions { FitToRange = true });
        var asIs = UltraStarImport.Build(song, new UltraStarImportOptions { FitToRange = false });

        Assert.Equal(-2, fitted.Octaves);
        Assert.All(fitted.Notes, n => Assert.InRange(n.MidiPitch, MidiLyricService.VocalPitchMin, MidiLyricService.VocalPitchMax));
        Assert.Equal(7, fitted.Notes[1].MidiPitch - fitted.Notes[0].MidiPitch);   // the interval survives
        Assert.Equal(100, asIs.Notes[0].MidiPitch);
    }

    [Fact]
    public void Relative_files_count_each_line_from_the_previous_break()
    {
        var relative = UltraStarSong.Parse("#BPM:120\n#GAP:500\n#RELATIVE:yes\n: 0 4 0 uno\n: 4 2 0  dos\n- 7 10\n: 0 4 0 tres\n- 6 8\n: 2 4 0 cuatro\nE");
        var absolute = UltraStarSong.Parse("#BPM:120\n#GAP:500\n: 0 4 0 uno\n: 4 2 0  dos\n- 7\n: 10 4 0 tres\n- 16\n: 20 4 0 cuatro\nE");
        Assert.True(relative.Relative);
        Assert.Equal(absolute.Notes.Select(n => n.Beat), relative.Notes.Select(n => n.Beat));
        Assert.Equal(absolute.Lines.Select(l => l.BreakBeat), relative.Lines.Select(l => l.BreakBeat));

        // the second number of a break means nothing in a normal file
        var plain = UltraStarSong.Parse("#BPM:120\n#GAP:0\n#RELATIVE:no\n: 0 4 0 uno\n- 7 10\n: 12 4 0 dos\nE");
        Assert.Equal(12, plain.Notes[1].Beat);
    }

    [Fact]
    public void Duet_files_keep_each_singer_apart()
    {
        var song = UltraStarSong.Parse("""
            #BPM:120
            #GAP:0
            #DUETSINGERP1:Ana
            #DUETSINGERP2:Beto
            P1
            : 0 4 0 u
            : 4 4 0 no
            - 10
            P2
            : 12 4 2 dos
            E
            """);

        Assert.True(song.IsDuet);
        Assert.Equal([1, 2], song.Players);
        Assert.Equal("Ana", song.PlayerName(1));
        Assert.Equal("Beto", song.PlayerName(2));

        Assert.Equal(2, UltraStarImport.Build(song, new UltraStarImportOptions { Player = 1 }).Notes.Count);
        Assert.Single(UltraStarImport.Build(song, new UltraStarImportOptions { Player = 2 }).Notes);
        Assert.Equal(3, UltraStarImport.Build(song, new UltraStarImportOptions { Player = 0 }).Notes.Count);
    }

    [Fact]
    public void Golden_notes_become_star_power_at_the_pace_of_the_games()
    {
        // four golden lines in a row and one much later: the karaoke is generous, the game is not
        var text = new System.Text.StringBuilder("#BPM:120\n#GAP:0\n");
        for (int line = 0; line < 4; line++)
        {
            int beat = line * 20;                       // one line every 2,5 s
            text.Append($"* {beat} 4 0 la\n* {beat + 6} 4 0  la\n- {beat + 14}\n");
        }
        text.Append("* 400 4 0 tar\n* 406 4 0 de\nE\n");   // 50 s later

        var song = UltraStarSong.Parse(text.ToString());
        var r = UltraStarImport.Build(song, new UltraStarImportOptions { GoldenAsOverdrive = true });

        Assert.Equal(5, r.Phrases.Count);
        Assert.Equal(5, r.GoldenLines);
        // the four bunched lines leave one Star Power phrase; the far one gets its own
        Assert.Equal(2, r.Overdrive.Count);
        Assert.True(r.Overdrive[1].StartMs - r.Overdrive[0].EndMs >= 20_000);
        Assert.All(r.Overdrive, p => Assert.Equal(MidiLyricService.OverdrivePitch, p.Pitch));
    }

    [Fact]
    public void A_multi_file_is_spread_into_the_voices_of_the_game()
    {
        // WorldParty writes duets as "[MULTI]" files: "P 1" / "P 2" and beats that start over
        var song = UltraStarSong.Parse("""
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
            E
            """);

        var parts = UltraStarImport.BuildAll(song, new UltraStarImportOptions { GoldenAsOverdrive = true });

        // V0 keeps the whole lyric (the one-player chart) and each singer gets a harmony voice
        Assert.Equal([VoiceId.Main, VoiceId.Harmony1, VoiceId.Harmony2], parts.Select(p => p.Voice));
        Assert.Equal(3, parts[0].Result.Notes.Count);
        Assert.Equal(2, parts[1].Result.Notes.Count);
        Assert.Single(parts[2].Result.Notes);
        Assert.All(parts[1].Result.Notes, n => Assert.Equal(VoiceId.Harmony1, n.Voice));

        // a song with one singer is still a single voice
        var solo = UltraStarImport.BuildAll(UltraStarSong.Parse(Sample), new UltraStarImportOptions());
        Assert.Single(solo);
        Assert.Equal(VoiceId.Main, solo[0].Voice);
    }

    [Fact]
    public void With_a_solo_and_a_multi_file_the_duet_one_wins()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_multi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var solo = Path.Combine(dir, "cancion.txt");
            var multi = Path.Combine(dir, "cancion [MULTI].txt");
            File.WriteAllText(solo, """
                #BPM:120
                #GAP:0
                : 0 4 0 a
                E
                """);
            File.WriteAllText(multi, """
                #BPM:120
                #GAP:0
                P 1
                : 0 4 0 a
                - 6
                P 2
                : 8 4 0 b
                E
                """);
            File.WriteAllText(Path.Combine(dir, "leeme.txt"), "esto no es un karaoke");

            Assert.Equal(2, UltraStarSong.FindAllIn(dir).Count);
            Assert.Equal(multi, UltraStarSong.FindIn(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Old_karaoke_files_are_windows_1252_and_the_accents_survive()
    {
        var path = Path.Combine(Path.GetTempPath(), "mle_us_" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(path, "#TITLE:Canción\n#ARTIST:31 Minutos\n#BPM:231,04\n#GAP:7468\n: 0 5 6 Nues\n: 6 3 6 tro\nE", Encoding.Latin1);

            Assert.True(UltraStarSong.LooksLikeUltraStar(path));
            var song = UltraStarSong.Load(path);
            Assert.Equal("Canción", song.Title);
            Assert.Equal(231.04, song.Bpm);        // written with a comma, as WorldParty does
            Assert.Equal(7468, song.GapMs);
            Assert.Equal(115.52, song.SuggestedSongBpm());   // folded into a usable grid
            Assert.Equal(["Nues-", "tro"], UltraStarImport.Build(song, new UltraStarImportOptions()).Notes.Select(n => n.Text));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Tempo_changes_and_plain_text_files_are_handled()
    {
        // "B <beat> <bpm>": the second half of the song runs at twice the speed
        var song = UltraStarSong.Parse("#BPM:120\n#GAP:0\nB 8 240\n: 0 4 0 a\n: 8 4 0 b\nE");
        Assert.Equal(1000, song.BeatToMs(8));                  // 8 · 125 ms
        Assert.Equal(1000 + 4 * 62.5, song.BeatToMs(12));      // then 62,5 ms per beat

        // a .txt that is only lyrics is not an UltraStar file
        var plain = Path.Combine(Path.GetTempPath(), "mle_plain_" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(plain, "Hola mundo\nesto es una letra normal");
            Assert.False(UltraStarSong.LooksLikeUltraStar(plain));
        }
        finally { File.Delete(plain); }
    }
}
