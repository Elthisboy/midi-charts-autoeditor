using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>Sources that say who sings a duet: they help where the voices agree, and nothing else changes.</summary>
public class SingerCluesTests
{
    private static readonly string[] Text =
    [
        "sale el sol temprano", "duerme la ciudad", "pasa un tren vacío", "cae la lluvia lenta", "suena una campana", "brilla el mar azul",
        "corre el río abajo", "vuela un ave gris", "crece el trigo nuevo", "arde leña seca", "llega el viento norte", "calla la montaña",
    ];

    private static int Truth(int line) => line % 2 == 0 ? 1 : 2;
    private static float[] Print(double at) => [(float)Math.Cos(at * Math.PI / 2), (float)Math.Sin(at * Math.PI / 2), 0.1f];

    private static VocalAiSingers Duet(Func<int, int> detected, Func<int, double>? voice = null) => new()
    {
        TwoSingers = true,
        Lines = Enumerable.Range(0, 12).ToDictionary(l => l.ToString(), detected),
        Prints = Enumerable.Range(0, 12).ToDictionary(l => l.ToString(), l => Print(voice?.Invoke(l) ?? (Truth(l) == 1 ? 0.05 : 0.95))),
    };

    private static int MostlyA(int line) => line == 11 ? 2 : 1;
    private static Dictionary<int, int> Clues(Func<int, int> who) => Enumerable.Range(0, 12).ToDictionary(l => l, who);

    // ── against the voices ──

    [Fact]
    public void A_source_that_the_voices_agree_with_names_the_lines()
    {
        var s = Duet(MostlyA);
        var r = s.ApplyClues(Clues(Truth), _ => true);
        Assert.Equal(CluesOutcome.Applied, r.Outcome);
        Assert.Equal(5, r.Changed);
        Assert.All(Enumerable.Range(0, 12), l => Assert.Equal(Truth(l), s.SingerOf(l)));
        s.Reset();
        Assert.All(Enumerable.Range(0, 12), l => Assert.Equal(MostlyA(l), s.SingerOf(l)));
        Assert.Null(s.FromClues);
    }

    [Fact]
    public void The_first_singer_of_the_source_may_be_B()
    {
        var s = Duet(MostlyA);
        Assert.Equal(CluesOutcome.Applied, s.ApplyClues(Clues(l => 3 - Truth(l)), _ => true).Outcome);
        Assert.All(Enumerable.Range(0, 12), l => Assert.Equal(Truth(l), s.SingerOf(l)));
    }

    [Fact]
    public void A_source_of_another_version_is_turned_away()
    {
        var s = Duet(MostlyA);
        Assert.Equal(CluesOutcome.VoicesDisagree, s.ApplyClues(Clues(l => l < 6 ? 1 : 2), _ => true).Outcome);
        Assert.All(Enumerable.Range(0, 12), l => Assert.Equal(MostlyA(l), s.SingerOf(l)));
    }

    [Fact]
    public void A_line_where_the_voice_says_otherwise_stays()
    {
        var s = Duet(MostlyA, l => l == 7 ? 0.05 : Truth(l) == 1 ? 0.05 : 0.95);
        Assert.Equal(CluesOutcome.Applied, s.ApplyClues(Clues(Truth), _ => true).Outcome);
        Assert.Equal(1, s.SingerOf(7));
        Assert.Equal(2, s.SingerOf(9));
    }

    [Fact]
    public void Lines_the_source_lacks_go_by_the_voice_and_lines_of_both_stay()
    {
        var s = Duet(l => l == 9 ? 3 : MostlyA(l));
        var clues = Clues(Truth);
        clues.Remove(7);
        Assert.Equal(CluesOutcome.Applied, s.ApplyClues(clues, _ => true).Outcome);
        Assert.Equal(2, s.SingerOf(7));
        Assert.Equal(3, s.SingerOf(9));
    }

    [Fact]
    public void The_users_answers_are_not_touched_and_say_which_singer_is_A()
    {
        var s = Duet(MostlyA);
        s.SetSinger(0, 2); s.Confirmed.Add(0);
        s.SetSinger(1, 1); s.Confirmed.Add(1);
        s.SetSinger(2, 2); s.Confirmed.Add(2);
        Assert.Equal(CluesOutcome.Applied, s.ApplyClues(Clues(Truth), _ => true).Outcome);
        Assert.All(Enumerable.Range(0, 12), l => Assert.Equal(3 - Truth(l), s.SingerOf(l)));
    }

    [Fact]
    public void A_split_that_was_already_right_and_old_results_are_left_alone()
    {
        Assert.Equal(CluesOutcome.AlreadyRight, Duet(l => l == 11 ? 1 : Truth(l)).ApplyClues(Clues(Truth), _ => true).Outcome);
        var old = Duet(MostlyA);
        old.Prints = [];
        Assert.Equal(CluesOutcome.NoPrints, old.ApplyClues(Clues(Truth), _ => true).Outcome);
        Assert.Equal(CluesOutcome.TooFew, Duet(MostlyA).ApplyClues(Clues(Truth), l => l < 5).Outcome);
    }

    [Fact]
    public void What_a_source_named_comes_back_and_the_samples_start_from_it()
    {
        var s = Duet(MostlyA);
        s.ApplyClues(Clues(Truth), _ => true);
        var again = new VocalAiResult { Singers = Duet(MostlyA) };
        again.RestoreSingers(s.Lines, false, [0, 1, 2, 3, 4, 5], s.FromClues);
        Assert.Equal(SamplesOutcome.AlreadyRight, again.Singers!.NameTheRest(_ => true, false).Outcome);
        Assert.All(Enumerable.Range(0, 12), l => Assert.Equal(Truth(l), again.Singers.SingerOf(l)));
    }

    // ── reading ──

    private static Dictionary<int, int> Read(List<ClueWord> clues, out double common) =>
        SingerClues.ByLine(clues, Text.Select((t, i) => (i, t)).ToList(), out common);

    private static string Karaoke(bool duet = true)
    {
        var sb = new System.Text.StringBuilder("#TITLE:Prueba\n#ARTIST:Ana y Luis\n#BPM:120\n#GAP:0\n");
        foreach (var p in new[] { 1, 2 })
        {
            if (duet) sb.Append($"P{p}\n");
            for (int l = 0; l < 12; l++)
            {
                if (l != 5 && Truth(l) != p) continue;                       // line 5: both
                int beat = l * 40;
                foreach (var w in Text[l].Split(' '))
                {
                    sb.Append($": {beat} 2 0  {w[..1]}\n: {beat + 2} 2 0 {w[1..]}\n: {beat + 4} 1 0 ~\n");
                    beat += 6;
                }
                sb.Append($"- {beat}\n");
            }
        }
        return sb.Append("E\n").ToString();
    }

    [Fact]
    public void A_karaoke_of_two_singers_says_who_sings_each_line()
    {
        var by = Read(SingerClues.FromUltraStar(UltraStarSong.Parse(Karaoke())), out var common);
        Assert.Equal(1, common);
        Assert.Equal(12, by.Count);
        Assert.All(by, kv => Assert.Equal(kv.Key == 5 ? 3 : Truth(kv.Key), kv.Value));
        Assert.Empty(SingerClues.FromUltraStar(UltraStarSong.Parse(Karaoke(duet: false))));
    }

    [Theory]
    [InlineData("[Verso {0}: {1}]\n{2}")]
    [InlineData("{1}: {2}")]
    [InlineData("\n{1}\n{2}")]
    [InlineData("\n[{1}]\n{2}")]
    [InlineData("\n{1}:\n{2}")]
    public void Lyrics_with_names_say_it_too(string form)
    {
        var text = string.Join("\n", Text.Select((t, i) => string.Format(form, i + 1, Truth(i) == 1 ? "Ana" : "Luis", t)));
        var by = Read(SingerClues.FromText(text), out var common);
        Assert.Equal(1, common);
        Assert.Equal(12, by.Count);
        Assert.All(by, kv => Assert.Equal(Truth(kv.Key), kv.Value));
    }

    [Fact]
    public void A_guest_who_sings_one_part_counts()
    {
        var text = "Ana\n" + string.Join("\n", Text[..4]) + "\n\nLuis\n" + string.Join("\n", Text[4..8]) + "\n\nAna\n" + string.Join("\n", Text[8..]);
        var by = Read(SingerClues.FromText(text), out _);
        Assert.All(by, kv => Assert.Equal(kv.Key is >= 4 and < 8 ? 2 : 1, kv.Value));
    }

    [Fact]
    public void Lyrics_without_names_say_nothing()
    {
        Assert.Empty(SingerClues.FromText(string.Join("\n", Text)));
        Assert.Empty(SingerClues.FromText(""));
        Assert.Empty(SingerClues.FromText("Amor\n" + string.Join("\n", Text) + "\nAmor\n"));
    }

    [Fact]
    public void Accents_shortened_choruses_and_other_songs()
    {
        var some = Enumerable.Range(0, 12).Where(i => i != 3 && i != 4).Select(i => $"V{Truth(i)}: {Text[i].Replace("í", "i").ToUpperInvariant()}!");
        var by = Read(SingerClues.FromText(string.Join("\n", some)), out var common);
        Assert.True(SingerClues.IsSameLyrics(common));
        Assert.Equal(10, by.Count);
        Assert.All(by, kv => Assert.Equal(Truth(kv.Key), kv.Value));
        Read(SingerClues.FromText("V1: otra cosa distinta\nV2: que no tiene nada"), out common);
        Assert.False(SingerClues.IsSameLyrics(common));
    }

    // ── the window ──

    [Fact]
    public void The_window_uses_a_karaoke_or_copied_lyrics()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, Karaoke());
            ImportIntoSongTests.Sta(() =>
            {
                var result = new VocalAiResult
                {
                    Notes = Text.Select((t, l) => new VocalAiNote { Start = l * 3, End = l * 3 + 2, Midi = 60, Text = "la", Line = l }).ToList(),
                    Phrases = Text.Select((t, l) => new VocalAiPhrase { Start = l * 3, End = l * 3 + 2, Line = l, Text = t }).ToList(),
                    Singers = Duet(MostlyA),
                };
                var vm = new VocalAiViewModel(new MainViewModel(), VoiceId.Main, checkEnvironment: false, workDir: Path.GetTempPath()) { Arrangement = VocalArrangement.DuetAlt };
                vm.UseResult(result);
                vm.UseTextClues("nada que ver");
                Assert.Contains("no dice quién canta", vm.SamplesHint);
                vm.UseTextClues("Ana: otra cosa\nLuis: distinta\nAna: que no\nLuis: es esta");
                Assert.Contains("otra canción", vm.SamplesHint);
                Assert.All(vm.SingerLines, l => Assert.Equal(MostlyA(l.Line), l.Singer));

                vm.UseKaraokeClues(file);
                Assert.Contains("encaja con las voces", vm.SamplesHint);
                Assert.All(vm.SingerLines.Where(l => l.Line != 5), l => Assert.Equal(Truth(l.Line), l.Singer));
                vm.ResetSingersCommand.Execute(null);
                Assert.All(vm.SingerLines, l => Assert.Equal(MostlyA(l.Line), l.Singer));
                Assert.False(vm.SearchCluesCommand.CanExecute(null));        // no song: nothing to look for
                return true;
            });
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Lyrics_found_alone_need_more_words_in_common_and_the_voices()
        => ImportIntoSongTests.Sta(() =>
        {
            var vm = new VocalAiViewModel(new MainViewModel(), VoiceId.Main, checkEnvironment: false, workDir: Path.GetTempPath()) { Arrangement = VocalArrangement.DuetAlt };
            vm.UseResult(new VocalAiResult
            {
                Notes = Text.Select((t, l) => new VocalAiNote { Start = l * 3, End = l * 3 + 2, Midi = 60, Text = "la", Line = l }).ToList(),
                Phrases = Text.Select((t, l) => new VocalAiPhrase { Start = l * 3, End = l * 3 + 2, Line = l, Text = t }).ToList(),
                Singers = Duet(MostlyA),
            });
            List<ClueWord> Source(int lines, Func<int, int> who) => Enumerable.Range(0, lines)
                .SelectMany(l => Text[l].Split(' ').Select(w => new ClueWord(SingerClues.Norm(w), who(l)))).ToList();
            Assert.Contains("otra versión", vm.UseFoundClues([Source(7, Truth)]));
            Assert.Contains("no encaja", vm.UseFoundClues([Source(12, l => l < 6 ? 1 : 2)]));
            Assert.All(vm.SingerLines, l => Assert.Equal(MostlyA(l.Line), l.Singer));
            Assert.Contains("5 líneas", vm.UseFoundClues([Source(7, l => 1 + l % 2), Source(12, Truth)]));
            Assert.All(vm.SingerLines, l => Assert.Equal(Truth(l.Line), l.Singer));
            return true;
        });
}
