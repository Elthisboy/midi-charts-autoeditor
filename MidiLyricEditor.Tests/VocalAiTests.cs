using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

public class VocalAiTests
{
    [Theory]
    [InlineData("8.6", "requirements-torch.txt")]          // RTX 30
    [InlineData("12.0", "requirements-torch.txt")]         // RTX 50
    [InlineData("7.5", "requirements-torch.txt")]          // GTX 16 / RTX 20
    [InlineData("6.1", "requirements-torch-cu126.txt")]    // GTX 10
    [InlineData("7.0", "requirements-torch-cu126.txt")]    // Titan V
    [InlineData("No devices were found", "requirements-torch.txt")]
    public void The_torch_build_follows_the_graphics_card(string computeCap, string file) =>
        Assert.Equal(file, VocalAiEnvironment.TorchRequirements([computeCap]));

    private const string SampleJson = """
    {
      "version": 1, "lang": "en", "source": "vocals",
      "stats": { "notes": 4, "phrases": 2, "review": 1 },
      "notes": [
        { "start": 12.30, "end": 12.52, "midi": 48, "text": "A",    "line": 0, "word": 0, "conf": 0.9, "score": -1.2, "review": "" },
        { "start": 12.52, "end": 12.90, "midi": 60, "text": "hun-", "line": 0, "word": 1, "conf": 0.8, "score": -0.9, "review": "" },
        { "start": 12.90, "end": 13.34, "midi": 20, "text": "dred", "line": 0, "word": 1, "conf": 0.8, "score": -0.9, "review": "sin voz" },
        { "start": 16.06, "end": 16.06, "midi": 96, "text": "Since","line": 1, "word": 0, "conf": 0.7, "score": -2.0, "review": "" }
      ],
      "phrases": [
        { "start": 12.25, "end": 13.39, "line": 0, "text": "A hundred" },
        { "start": 16.01, "end": 16.30, "line": 1, "text": "Since" }
      ],
      "harmonies": [
        { "detected": true, "coverage": 0.3, "median_midi": 64,
          "stats": { "notes": 2, "with_text": 1, "extra": 1 },
          "notes": [
            { "start": 12.52, "end": 12.90, "midi": 64, "text": "hun-", "line": 0, "word": 1, "conf": 0.8, "score": 0, "review": "" },
            { "start": 14.00, "end": 14.40, "midi": 62, "text": "",     "line": -1, "word": -1, "conf": 0.7, "score": 0, "review": "sin letra" }
          ],
          "phrases": [ { "start": 12.25, "end": 13.39, "line": 0, "text": "A hundred" } ] },
        { "detected": false, "coverage": 0.01, "median_midi": 55, "stats": { "notes": 0, "with_text": 0, "extra": 0 }, "notes": [], "phrases": [] }
      ],
      "singers": { "two_singers": true, "inter_similarity": 0.30, "model": "ecapa", "lines": { "0": 1, "1": 2 }, "confidence": { "0": 0.9, "1": 0.2 }, "counts": [1, 1] }
    }
    """;

    private static string WriteSample()
    {
        var path = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, SampleJson);
        return path;
    }

    [Fact]
    public void Result_json_becomes_notes_in_ms_with_clamped_pitch_and_min_length()
    {
        var path = WriteSample();
        try
        {
            var r = VocalAiResult.Load(path);
            Assert.Equal("en", r.Lang);
            Assert.Equal(1, r.ReviewCount);

            var notes = r.ToVocalNotes(VoiceId.Harmony2);
            Assert.Equal(4, notes.Count);
            Assert.All(notes, n => Assert.Equal(VoiceId.Harmony2, n.Voice));
            Assert.Equal(12300, notes[0].StartMs, 3);
            Assert.Equal(12520, notes[0].EndMs, 3);
            Assert.Equal("hun-", notes[1].Text);
            Assert.Equal(36, notes[2].MidiPitch);            // below C2 → clamped
            Assert.Equal(84, notes[3].MidiPitch);            // above C6 → clamped
            Assert.True(notes[3].EndMs - notes[3].StartMs >= 20);   // zero-length note gets a minimum

            var phrases = r.ToVocalPhrases(VoiceId.Harmony2);
            Assert.Equal(2, phrases.Count);
            Assert.Equal(12250, phrases[0].StartMs, 3);
            Assert.Equal(16300, phrases[1].EndMs, 3);

            Assert.Equal(2, r.Harmonies.Count);
            Assert.True(r.Harmonies[0].Detected);
            Assert.False(r.Harmonies[1].Detected);
            var h = r.Harmonies[0].ToVocalNotes(VoiceId.Harmony2);
            Assert.Equal(2, h.Count);
            Assert.Equal("hun-", h[0].Text);
            Assert.Equal("", h[1].Text);
            Assert.All(h, n => Assert.Equal(VoiceId.Harmony2, n.Voice));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Duet_lines_split_the_lead_notes_and_phrases_per_singer()
    {
        var path = WriteSample();
        try
        {
            var r = VocalAiResult.Load(path);
            Assert.NotNull(r.Singers);
            Assert.True(r.Singers!.TwoSingers);
            Assert.Equal(1, r.Singers.SingerOf(0));
            Assert.Equal(2, r.Singers.SingerOf(1));
            Assert.Equal(1, r.Singers.SingerOf(99));          // unknown line → first singer

            var a = r.SingerNotes(1, VoiceId.Harmony1);
            var b = r.SingerNotes(2, VoiceId.Harmony2);
            Assert.Equal(3, a.Count);
            Assert.Single(b);
            Assert.Equal("Since", b[0].Text);
            Assert.All(a, n => Assert.Equal(VoiceId.Harmony1, n.Voice));
            Assert.All(b, n => Assert.Equal(VoiceId.Harmony2, n.Voice));
            Assert.Single(r.SingerPhrases(1, VoiceId.Harmony1));
            Assert.Single(r.SingerPhrases(2, VoiceId.Harmony2));
            Assert.Equal(r.Notes.Count, a.Count + b.Count);   // nothing lost, nothing duplicated
            Assert.Equal(0.2, r.Singers.ConfidenceOf(1), 3);
            Assert.Equal(1.0, r.Singers.ConfidenceOf(99), 3);

            // the user moves line 1 back to singer A: counts follow and nothing is left for B
            r.Singers.SetSinger(1, 1);
            Assert.Equal(new List<int> { 2, 0 }, r.Singers.Counts);
            Assert.Empty(r.SingerNotes(2, VoiceId.Harmony2));
            Assert.Equal(4, r.SingerNotes(1, VoiceId.Harmony1).Count);
        }
        finally { File.Delete(path); }
    }

    /// <summary>A man + woman duet: each voice has its own notes; the user's changes and A ↔ B work on them.</summary>
    [Fact]
    public void A_man_and_a_woman_have_their_own_notes_where_both_sing()
    {
        static VocalAiNote N(double s, int midi, string text, int line, int word, int singer = 0) =>
            new() { Start = s, End = s + 0.4, Midi = midi, Text = text, Line = line, Word = word, Singer = singer };
        static VocalAiPhrase P(double a, double b, int line) => new() { Start = a, End = b, Line = line };
        VocalAiResult Make() => new()
        {
            Notes = [N(1, 55, "he", 0, 0, 1), N(3, 67, "she", 1, 0, 2), N(5, 60, "both", 2, 0)],
            Phrases = [P(0.9, 1.5, 0), P(2.9, 3.5, 1), P(4.9, 5.5, 2)],
            Singers = new() { TwoSingers = true, Lines = new() { ["0"] = 1, ["1"] = 2, ["2"] = 3 }, Counts = [1, 1] },
            Duet = [new() { Singer = 1, Who = "man", Notes = [N(1, 55, "he", 0, 0, 1), N(5, 57, "both", 2, 0, 1)] },
                    new() { Singer = 2, Who = "woman", Notes = [N(3, 67, "she", 1, 0, 2), N(5.02, 69, "both", 2, 0, 2)] }],
        };
        static string Text(IEnumerable<VocalNote> v) => string.Join(" ", v.Select(n => n.Text + n.MidiPitch));

        var r = Make();
        Assert.Equal("he55 both57", Text(r.SingerNotes(1, VoiceId.Harmony1)));
        Assert.Equal("she67 both69", Text(r.SingerNotes(2, VoiceId.Harmony2)));
        Assert.Equal(2, r.SingerPhrases(2, VoiceId.Harmony2).Count);

        r.SwapSingers();
        Assert.Equal("she67 both69", Text(r.SingerNotes(1, VoiceId.Harmony1)));
        Assert.Equal(3, r.LineSinger(2));

        // the user: both sing line 0 (she was not heard there: the main voice's notes), only he sings line 2
        r = Make();
        r.Singers!.SetSinger(0, 3);
        r.Singers.SetSinger(2, 1);
        Assert.Equal("he55 both57", Text(r.SingerNotes(1, VoiceId.Harmony1)));
        Assert.Equal("he55 she67", Text(r.SingerNotes(2, VoiceId.Harmony2)));

        // the same after closing and opening the window, swapped or not
        var again = Make();
        again.RestoreSingers(r.Singers.Lines);
        Assert.Equal("he55 she67", Text(again.SingerNotes(2, VoiceId.Harmony2)));
        var swapped = Make();
        swapped.SwapSingers();
        again = Make();
        again.RestoreSingers(swapped.Singers!.Lines);
        Assert.Equal("she67 both69", Text(again.SingerNotes(1, VoiceId.Harmony1)));
        Assert.Empty(again.Singers!.Edited);
    }

    [Fact]
    public void Notes_on_the_same_instant_are_spread_apart_and_never_overlap()
    {
        var notes = new List<VocalAiNote>
        {
            new() { Start = 1.0, End = 1.3, Midi = 60, Text = "a" },
            new() { Start = 1.0, End = 1.02, Midi = 62, Text = "b" },   // same tick in the .chart
            new() { Start = 1.25, End = 1.5, Midi = 64, Text = "c" },   // starts before the previous ends
        };
        var v = VocalAiResult.Convert(notes, VoiceId.Main);
        Assert.Equal(1000, v[0].StartMs, 3);
        Assert.Equal(1020, v[1].StartMs, 3);
        Assert.True(v[0].EndMs <= v[1].StartMs);
        Assert.True(v[1].EndMs <= v[2].StartMs);
        Assert.True(v[1].EndMs - v[1].StartMs >= 20);
    }

    [Fact]
    public void Import_with_phrases_uses_them_and_covers_every_note()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        var json = WriteSample();
        try
        {
            ImportIntoSongTests.Sta(() =>
            {
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                var r = VocalAiResult.Load(json);
                vm.ImportVocalNotes(r.ToVocalNotes(VoiceId.Harmony3), r.ToVocalPhrases(VoiceId.Harmony3), VoiceId.Harmony3, replace: true);

                var notes = vm.NotesOf(VoiceId.Harmony3);
                var phrases = vm.PhrasesOf(VoiceId.Harmony3);
                Assert.Equal(4, notes.Count);
                Assert.Equal(2, phrases.Count);                       // one per lyric line, not gap-generated
                Assert.All(notes, n => Assert.Contains(phrases, p => p.StartMs <= n.StartMs + 1 && p.EndMs >= n.EndMs - 1));
                Assert.True(vm.IsDirty);
                vm.UndoCommand.Execute(null);
                Assert.Empty(vm.NotesOf(VoiceId.Harmony3));
                return 0;
            });
        }
        finally
        {
            File.Delete(work); File.Delete(json);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }

    private const string ParenJson = """
    {
      "version": 1, "lang": "es", "source": "vocals",
      "stats": { "notes": 2, "phrases": 1, "review": 0, "paren_notes": 2 },
      "notes": [
        { "start": 10.00, "end": 10.40, "midi": 60, "text": "Yo",  "line": 0, "word": 0, "conf": 0.9, "score": -1.0, "review": "" },
        { "start": 10.40, "end": 10.80, "midi": 62, "text": "voy", "line": 0, "word": 1, "conf": 0.9, "score": -1.0, "review": "" },
        { "start": 14.00, "end": 14.40, "midi": 64, "text": "Sí",  "line": 2, "word": 0, "conf": 0.9, "score": -1.0, "review": "" }
      ],
      "phrases": [
        { "start": 9.95, "end": 10.85, "line": 0, "text": "Yo voy (oh oh)" },
        { "start": 13.95, "end": 14.45, "line": 2, "text": "Sí" }
      ],
      "harmonies": [
        { "detected": true, "coverage": 0.2, "median_midi": 66, "model": "karaoke", "paren_notes": 2,
          "stats": { "notes": 3, "with_text": 2, "extra": 1 },
          "notes": [
            { "start": 10.40, "end": 10.80, "midi": 66, "text": "",   "line": -1, "word": -1, "conf": 0.7, "score": 0, "review": "sin letra" },
            { "start": 11.00, "end": 11.30, "midi": 67, "text": "oh", "line": 0, "word": 2, "conf": 0.8, "score": -1.0, "review": "", "paren": true },
            { "start": 11.30, "end": 11.60, "midi": 65, "text": "oh", "line": 0, "word": 3, "conf": 0.8, "score": -1.0, "review": "", "paren": true }
          ],
          "phrases": [
            { "start": 9.95, "end": 10.85, "line": 0, "text": "Yo voy (oh oh)" },
            { "start": 10.95, "end": 11.65, "line": 0, "text": "Yo voy (oh oh)", "paren": true }
          ] }
      ],
      "singers": { "two_singers": true, "inter_similarity": 0.30, "model": "ecapa", "lines": { "0": 1, "2": 2 }, "confidence": { "0": 0.9, "2": 0.8 }, "counts": [1, 1] }
    }
    """;

    [Fact]
    public void Words_in_parentheses_never_stay_in_the_lead_and_go_to_V2_or_V3()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        var json = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(json, ParenJson);
        try
        {
            ImportIntoSongTests.Sta(() =>
            {
                var r = VocalAiResult.Load(json);
                Assert.Equal(2, r.ParenCount);
                Assert.All(r.Notes, n => Assert.False(n.Paren));            // the lead never carries them
                Assert.Equal(["oh", "oh"], r.ParenNotes(VoiceId.Harmony2).Select(n => n.Text));
                Assert.Single(r.Harmonies[0].AutoNotes(VoiceId.Harmony2));
                Assert.Single(r.ParenPhrases(VoiceId.Harmony3));

                // 1) one lead singer, 2 voices requested: automatic backing + "(oh oh)" together in V2
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                var ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Voices = 2, SplitSingers = false };
                ai.UseResult(r);
                Assert.Equal(VoiceId.Harmony2, ai.ParenTarget);
                Assert.Contains("V2 ← coros (1) + letra entre paréntesis (2)", ai.ImportPlan);
                ai.ImportResult();
                Assert.DoesNotContain(vm.NotesOf(VoiceId.Main), n => n.Text == "oh");
                Assert.Equal(2, vm.NotesOf(VoiceId.Harmony2).Count(n => n.Text == "oh"));
                Assert.Equal(3, vm.NotesOf(VoiceId.Harmony2).Count);
                Assert.Empty(vm.NotesOf(VoiceId.Harmony3));
                Assert.Equal(vm.NotesOf(VoiceId.Main).Count, vm.NotesOf(VoiceId.Harmony1).Count);   // HARM1 copy

                // 2) a duet: V1 / V2 are the singers, so the parentheses go to V3
                vm = new MainViewModel();
                vm.LoadMidiFile(work);
                ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Voices = 2, SplitSingers = true };
                ai.UseResult(VocalAiResult.Load(json));
                Assert.Equal(VoiceId.Harmony3, ai.ParenTarget);
                Assert.Contains("V3 ←", ai.ImportPlan);
                Assert.Contains("letra entre paréntesis (2)", ai.ImportPlan);
                ai.ImportResult();
                Assert.Equal(2, vm.NotesOf(VoiceId.Harmony1).Count);
                // V2 = B's line + the backing note heard while A sings "voy" (B joining in)
                Assert.Equal(2, vm.NotesOf(VoiceId.Harmony2).Count);
                Assert.Contains(vm.NotesOf(VoiceId.Harmony2), n => n.Text == "" && Math.Abs(n.StartMs - 10_400) < 30);
                Assert.Equal(2, vm.NotesOf(VoiceId.Harmony3).Count(n => n.Text == "oh"));
                // V1 phrases cover the V3 notes (the game scores V2 / V3 inside HARM1 phrases)
                Assert.All(vm.NotesOf(VoiceId.Harmony3), n => Assert.Contains(vm.PhrasesOf(VoiceId.Harmony1), p => p.StartMs <= n.StartMs + 1 && p.EndMs >= n.EndMs - 1));

                // 3) lead only requested while V2 is already in use: V2 is kept, the parentheses go to V3
                vm = new MainViewModel();
                vm.LoadMidiFile(work);
                vm.ImportVocalNotes([new VocalNote { StartMs = 5000, EndMs = 5200, MidiPitch = 60, Text = "ya", Voice = VoiceId.Harmony2 }], VoiceId.Harmony2, replace: true);
                ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Voices = 1, SplitSingers = false };
                var r3 = VocalAiResult.Load(json);
                r3.Harmonies[0].Notes.RemoveAll(n => !n.Paren);          // lead only: no automatic backing line
                ai.UseResult(r3);
                Assert.Equal(VoiceId.Harmony3, ai.ParenTarget);
                ai.ImportResult();
                Assert.Equal("ya", Assert.Single(vm.NotesOf(VoiceId.Harmony2)).Text);
                Assert.Equal(2, vm.NotesOf(VoiceId.Harmony3).Count);

                // 4) the user forces V2 in the duet: merged with singer B's notes
                vm = new MainViewModel();
                vm.LoadMidiFile(work);
                ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Voices = 2, SplitSingers = true, ParenVoice = 2 };
                ai.UseResult(VocalAiResult.Load(json));
                Assert.Equal(VoiceId.Harmony2, ai.ParenTarget);
                ai.ImportResult();
                // "Sí" + the two (oh) + the backing note heard while A sings (B joining in); nothing left for V3
                Assert.Equal(4, vm.NotesOf(VoiceId.Harmony2).Count);
                Assert.Empty(vm.NotesOf(VoiceId.Harmony3));
                return 0;
            });
        }
        finally
        {
            File.Delete(work); File.Delete(json);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }

    /// <summary>Songs from links without «Armonías (experimental)»: a duet with coros ends as one lead voice and nothing else.</summary>
    [Fact]
    public void Lead_only_writes_no_harmonies_whatever_the_lyrics_and_the_result_have()
    {
        Assert.False(new BatchOptions { Destination = "" }.Harmonies);
        var dir = Path.Combine(Path.GetTempPath(), "mle_lead_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mid = Path.Combine(dir, "notes.mid");
        var json = Path.Combine(dir, "r.json");
        File.WriteAllText(json, ParenJson);
        SongProject.BuildEmptyMidi(120, 480, 60_000, "test").Write(mid);
        try
        {
            ImportIntoSongTests.Sta(() =>
            {
                var vm = new MainViewModel();
                Assert.True(vm.LoadMidiFile(mid, remember: false));
                var ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { LyricsText = "V1: voy (oh oh)\nV2: ya\nV1+V2: fin" };
                ai.SetSongVoices(duet: false, harmonies: false);
                Assert.Equal("voy (oh oh)\nya\nfin", ai.LyricsText);
                Assert.True(ai.IsArrSolo);
                var r = VocalAiResult.Load(json);
                ai.UseResult(r);
                ai.ImportResult();
                Assert.Equal(r.Notes.Count, vm.NotesOf(VoiceId.Main).Count);
                Assert.All(new[] { VoiceId.Harmony1, VoiceId.Harmony2, VoiceId.Harmony3 }, v => Assert.Empty(vm.NotesOf(v)));
                vm.ExportMidiTo(mid);

                // marked as a duet: the lead keeps every line and each singer has theirs; no coros, nothing without words
                vm = new MainViewModel();
                Assert.True(vm.LoadMidiFile(mid, remember: false));
                ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { LyricsText = "V1: voy (oh oh)\nV2: ya" };
                ai.SetSongVoices(duet: true, harmonies: false);
                Assert.Equal("V1: voy (oh oh)\nV2: ya", ai.LyricsText);
                Assert.True(ai.IsArrDuetAlt);
                r = VocalAiResult.Load(json);
                ai.UseResult(r);
                ai.ImportResult();
                Assert.Equal(r.Notes.Count, vm.NotesOf(VoiceId.Main).Count);
                Assert.Equal(r.Notes.Count, vm.NotesOf(VoiceId.Harmony1).Count + vm.NotesOf(VoiceId.Harmony2).Count);
                Assert.NotEmpty(vm.NotesOf(VoiceId.Harmony2));
                Assert.All(vm.NotesOf(VoiceId.Harmony2), n => Assert.NotEqual("", n.Text));
                Assert.Empty(vm.NotesOf(VoiceId.Harmony3));

                // the box starts as detected and the user has the last word
                var song = new UrlSong { Info = new UrlSongInfo { Duet = true } };
                Assert.True(song.Duet);
                song.Duet = false;
                Assert.False(song.Duet);
                return 0;
            });
            var back = new MidiLyricService();
            back.Load(mid);
            Assert.All(back.GetAllVoiceVocalNotes(), n => Assert.Equal(VoiceId.Main, n.Voice));
            Assert.All(back.GetPhrases(), p => Assert.Equal(VoiceId.Main, p.Voice));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Importing_only_the_backing_or_only_a_span_keeps_the_rest()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        var json = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(json, ParenJson);
        try
        {
            ImportIntoSongTests.Sta(() =>
            {
                // 1) only the coros: the lead the user already edited stays as it is
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                vm.ImportVocalNotes([new VocalNote { StartMs = 5000, EndMs = 5300, MidiPitch = 60, Text = "mío", Voice = VoiceId.Main }], VoiceId.Main, replace: true);
                var ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Voices = 2, SplitSingers = false };
                ai.UseResult(VocalAiResult.Load(json));
                Assert.Equal(6, ai.PreviewNotes.Count);                       // 3 lead + 3 V2 (the V1 copy is not drawn twice)
                ai.Scope = ImportScope.Backing;
                Assert.All(ai.PreviewNotes, n => Assert.Equal(VoiceId.Harmony2, n.Voice));
                Assert.Contains("se conservan V0", ai.ImportPlan);
                ai.ImportResult();
                Assert.Equal("mío", Assert.Single(vm.NotesOf(VoiceId.Main)).Text);
                Assert.Equal(3, vm.NotesOf(VoiceId.Harmony2).Count);

                // 2) only a span: notes starting inside it are replaced, the rest of each voice is kept
                vm = new MainViewModel();
                vm.LoadMidiFile(work);
                var before = vm.NotesOf(VoiceId.Main).Select(n => (n.StartMs, n.Text)).ToList();
                ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Voices = 2, SplitSingers = false };
                ai.UseResult(VocalAiResult.Load(json));
                ai.SelectionStartMs = 13_500;
                ai.SelectionEndMs = 15_000;
                Assert.True(ai.OnlySelection);                                 // dragging a span selects «only this part»
                Assert.Contains("V0 ← principal (1)", ai.ImportPlan);                 // only the note inside the span counts
                ai.ImportResult();
                var after = vm.NotesOf(VoiceId.Main);
                Assert.Equal(before.Where(b => b.StartMs < 13_500 || b.StartMs >= 15_000),
                             after.Where(n => n.StartMs < 13_500 || n.StartMs >= 15_000).Select(n => (n.StartMs, n.Text)));
                Assert.Equal("Sí", Assert.Single(after, n => n.StartMs >= 13_500 && n.StartMs < 15_000).Text);
                return 0;
            });
        }
        finally
        {
            File.Delete(work); File.Delete(json);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }

    [Fact]
    public void Marked_words_go_to_the_second_singer_in_a_duet_and_to_V2_otherwise()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        var json = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".json");
        // line 0 = singer A with a [both] word; the second voice sings "{ooh}" over it; "(oh)" is a coro
        File.WriteAllText(json, ParenJson
            .Replace("\"text\": \"voy\", \"line\": 0, \"word\": 1, \"conf\": 0.9, \"score\": -1.0, \"review\": \"\" }",
                     "\"text\": \"voy\", \"line\": 0, \"word\": 1, \"conf\": 0.9, \"score\": -1.0, \"review\": \"\", \"part\": \"both\" }")
            .Replace("{ \"start\": 10.40, \"end\": 10.80, \"midi\": 66, \"text\": \"\",   \"line\": -1, \"word\": -1, \"conf\": 0.7, \"score\": 0, \"review\": \"sin letra\" },",
                     "{ \"start\": 10.40, \"end\": 10.80, \"midi\": 66, \"text\": \"voy\", \"line\": 0, \"word\": 1, \"conf\": 0.7, \"score\": 0, \"review\": \"\", \"part\": \"both\" }," +
                     "{ \"start\": 12.00, \"end\": 12.40, \"midi\": 70, \"text\": \"ooh\", \"line\": 0, \"word\": 4, \"conf\": 0.7, \"score\": 0, \"review\": \"\", \"part\": \"over\" }," +
                     "{ \"start\": 13.00, \"end\": 13.30, \"midi\": 62, \"text\": \"\", \"line\": -1, \"word\": -1, \"conf\": 0.7, \"score\": 0, \"review\": \"sin letra\", \"part\": \"auto\" },"));
        try
        {
            ImportIntoSongTests.Sta(() =>
            {
                var r = VocalAiResult.Load(json);
                Assert.Equal(2, r.ParenCount);
                Assert.Contains(r.Notes, n => n.IsBoth);
                Assert.Single(r.Harmonies[0].AutoNotes(VoiceId.Harmony2));                 // only the "auto" note
                Assert.Equal(2, r.Harmonies[0].SecondVoiceWritten(VoiceId.Harmony2).Count); // both + over
                // singer B gets the [both] word too
                Assert.Contains(r.SingerNotes(2, VoiceId.Harmony2), n => n.Text == "voy");
                Assert.Contains(r.SingerNotes(1, VoiceId.Harmony1), n => n.Text == "voy");

                // duet: V1 = A (+both), V2 = B + [both] with its own pitch + {over} + what the backing sings
                // while A sings (B joining in); V3 = (coros) only
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                var ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Arrangement = VocalArrangement.DuetAlt };
                ai.UseResult(r);
                Assert.True(ai.SplitSingers);
                ai.ImportResult();
                var v2 = vm.NotesOf(VoiceId.Harmony2);
                Assert.Contains(v2, n => n.Text == "ooh");
                Assert.Contains(v2, n => n.Text == "voy" && n.MidiPitch == 66);
                Assert.Contains(v2, n => n.Text == "Sí");
                var v3 = vm.NotesOf(VoiceId.Harmony3);
                Assert.Equal(2, v3.Count(n => n.Text == "oh"));
                // the detected note at 13.0 s has nobody on lead around it: coros → V3
                Assert.Contains(v3, n => n.Text == "" && Math.Abs(n.StartMs - 13_000) < 30);
                Assert.DoesNotContain(v2, n => n.Text == "");
                Assert.DoesNotContain(v3, n => n.Text == "ooh");
                // a note tagged as singer 2 lands in V2 whatever its line's singer; −1 = the other one
                Assert.Equal(2, r.SingerOfNote(new VocalAiNote { Line = 0, Singer = 2 }));
                Assert.Equal(2, r.SingerOfNote(new VocalAiNote { Line = 0, Singer = -1 }));
                Assert.Equal(1, r.SingerOfNote(new VocalAiNote { Line = 2, Singer = -1 }));
                Assert.Equal(1, r.SingerAt(10.1)); Assert.Equal(2, r.SingerAt(14.1)); Assert.Equal(0, r.SingerAt(12.5));

                // harmonised duet: everything written or detected for the second voice → V2, nothing in V3
                vm = new MainViewModel();
                vm.LoadMidiFile(work);
                ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Arrangement = VocalArrangement.DuetHarm };
                Assert.Equal(2, ai.Voices);
                Assert.False(ai.SplitSingers);
                ai.UseResult(VocalAiResult.Load(json));
                ai.ImportResult();
                v2 = vm.NotesOf(VoiceId.Harmony2);
                Assert.Contains(v2, n => n.Text == "ooh");
                Assert.Contains(v2, n => n.Text == "oh");
                Assert.Contains(v2, n => n.Text == "voy" && n.MidiPitch == 66);
                Assert.Empty(vm.NotesOf(VoiceId.Harmony3));
                Assert.Equal(3, ai.Voices == 2 ? 3 : 0);   // trio would switch to three voices
                ai.Arrangement = VocalArrangement.Trio;
                Assert.Equal(3, ai.Voices);

                // one singer + coros: V1 = the lead (with the [both] word at its own pitch), V2 = the coros:
                // [both] with the coros' pitch, {over}, (…) and the detected notes; nothing in V3
                vm = new MainViewModel();
                vm.LoadMidiFile(work);
                ai = new VocalAiViewModel(vm, VoiceId.Main, checkEnvironment: false) { Arrangement = VocalArrangement.Coros };
                Assert.Equal(2, ai.Voices);
                Assert.False(ai.SplitSingers);
                ai.UseResult(VocalAiResult.Load(json));
                ai.ImportResult();
                var v1 = vm.NotesOf(VoiceId.Harmony1);
                Assert.Contains(v1, n => n.Text == "voy" && n.MidiPitch != 66);
                Assert.DoesNotContain(v1, n => n.Text == "ooh");
                v2 = vm.NotesOf(VoiceId.Harmony2);
                Assert.Contains(v2, n => n.Text == "ooh");
                Assert.Contains(v2, n => n.Text == "voy" && n.MidiPitch == 66);
                Assert.Equal(2, v2.Count(n => n.Text == "oh"));
                Assert.Contains(v2, n => n.Text == "");
                Assert.Empty(vm.NotesOf(VoiceId.Harmony3));
                return 0;
            });
        }
        finally
        {
            File.Delete(work); File.Delete(json);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }

    [Fact]
    public void Chart_lyrics_in_parentheses_are_flagged_for_the_pipeline()
    {
        var chart = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".chart");
        File.WriteAllText(chart, """
            [Song]
            {
              Resolution = 192
            }
            [SyncTrack]
            {
              0 = TS 4
              0 = B 120000
            }
            [Events]
            {
              0 = E "phrase_start"
              0 = E "lyric Yo"
              192 = E "lyric voy"
              384 = E "lyric (oh"
              576 = E "lyric oh)"
              768 = E "phrase_end"
            }
            """);
        try
        {
            var cf = ChartFile.Load(chart);
            var json = VocalAiRunner.ChartTimedAlignment(cf, "es");
            Assert.NotNull(json);
            using var doc = System.Text.Json.JsonDocument.Parse(json!);
            var words = doc.RootElement.GetProperty("lines")[0].GetProperty("words").EnumerateArray().ToList();
            Assert.Equal(4, words.Count);
            Assert.Equal(["Yo", "voy", "oh", "oh"], words.Select(w => w.GetProperty("text").GetString()));
            Assert.Equal([false, false, true, true], words.Select(w => w.GetProperty("paren").GetBoolean()));
        }
        finally { File.Delete(chart); }
    }

    [Fact]
    public void Harmony_notes_outside_V1_phrases_get_covered_by_V1_phrases()
    {
        // YARG scores HARM2 / HARM3 inside HARM1's phrases: a duet layout (V1 = singer A, V2 = singer B)
        // needs V1 phrases over singer B's lines too, or the game never shows them.
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        var json = WriteSample();
        try
        {
            ImportIntoSongTests.Sta(() =>
            {
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                var r = VocalAiResult.Load(json);
                // V1 = line 0 only (its own phrase), V2 = line 1 (16.06 s), far from V1's phrase
                vm.ImportVocalNotes(r.SingerNotes(1, VoiceId.Harmony1), r.SingerPhrases(1, VoiceId.Harmony1), VoiceId.Harmony1, replace: true);
                vm.ImportVocalNotes(r.SingerNotes(2, VoiceId.Harmony2), r.SingerPhrases(2, VoiceId.Harmony2), VoiceId.Harmony2, replace: true);
                var v2 = vm.NotesOf(VoiceId.Harmony2);
                Assert.Single(v2);
                Assert.DoesNotContain(vm.PhrasesOf(VoiceId.Harmony1), p => p.StartMs <= v2[0].StartMs + 1 && p.EndMs >= v2[0].EndMs - 1);

                Assert.True(vm.EnsureHarmonyPhraseCoverage());
                Assert.Contains(vm.PhrasesOf(VoiceId.Harmony1), p => p.StartMs <= v2[0].StartMs + 1 && p.EndMs >= v2[0].EndMs - 1);
                Assert.False(vm.EnsureHarmonyPhraseCoverage());   // idempotent
                return 0;
            });
        }
        finally
        {
            File.Delete(work); File.Delete(json);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }

    [Fact]
    public void Work_dir_is_the_song_data_folder_outside_the_song()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var work = VocalAiRunner.WorkDirFor(Path.Combine(dir, "notes.mid"));
            Assert.Equal(SongData.DirFor(dir), work);
            Assert.True(Directory.Exists(work));
            Assert.Empty(Directory.GetDirectories(dir));            // YARG would warn about a subfolder
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Silent_stems_are_skipped_when_picking_the_audio()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var silent = Path.Combine(dir, "vocals.wav");
            var loud = Path.Combine(dir, "song.wav");
            WriteWav(silent, 0.0f);
            WriteWav(loud, 0.3f);
            Assert.True(VocalAiRunner.IsSilent(silent));
            Assert.False(VocalAiRunner.IsSilent(loud));
            var pick = VocalAiRunner.PickAudio([silent, loud]);
            Assert.NotNull(pick);
            Assert.Equal(loud, pick.Value.Path);
            Assert.False(pick.Value.IsVocals);
            var pick2 = VocalAiRunner.PickAudio([loud, Path.Combine(dir, "guitar.wav")]);
            Assert.Equal(loud, pick2!.Value.Path);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void WriteWav(string path, float amplitude)
    {
        using var w = new NAudio.Wave.WaveFileWriter(path, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 1));
        var buf = new float[44100 * 3];
        for (int i = 0; i < buf.Length; i++) buf[i] = amplitude * MathF.Sin(i * 0.05f);
        w.WriteSamples(buf, 0, buf.Length);
    }

    /// <summary>Runs the real pipeline when the venv exists and MLE_VOCALAI_TEST=1 (slow, needs the GPU models).</summary>
    [Fact]
    public async Task Pipeline_runs_end_to_end_when_enabled()
    {
        if (Environment.GetEnvironmentVariable("MLE_VOCALAI_TEST") != "1") return;
        var song = Environment.GetEnvironmentVariable("MLE_VOCALAI_SONG");
        if (song is null || !File.Exists(Path.Combine(song, "vocals.ogg"))) return;
        Assert.True(VocalAiEnvironment.HasTools, "tools\vocalai missing next to the test binaries: " + VocalAiEnvironment.ToolsDir);
        Assert.True(VocalAiEnvironment.IsInstalled, "the AI environment is not installed");
        var work = Path.Combine(Path.GetTempPath(), "mle_ai_" + Guid.NewGuid().ToString("N"));
        try
        {
            var stages = new List<string>();
            var result = await VocalAiRunner.RunAsync(new VocalAiRequest
            {
                AudioPath = Path.Combine(song, "vocals.ogg"), IsVocals = true, Lang = "en", WorkDir = work,
                LyricsText = File.ReadAllText(Path.Combine(song, "lyrics.txt")),
            }, new Progress<VocalAiProgress>(p => stages.Add(p.Stage)), new Progress<string>(_ => { }), CancellationToken.None);
            Assert.True(result.Notes.Count > 50);
            Assert.NotEmpty(result.Phrases);
            Assert.Contains("pitch", stages);
            Assert.Contains("align", stages);
        }
        finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
    }
}
