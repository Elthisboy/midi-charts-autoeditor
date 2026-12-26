using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

public class SyllabifierTests
{
    [Theory]
    [InlineData("hola", "ho-|la")]
    [InlineData("mundo", "mun-|do")]
    [InlineData("corazón", "co-|ra-|zón")]
    [InlineData("guitarra", "gui-|ta-|rra")]
    [InlineData("ahora", "a-|ho-|ra")]
    [InlineData("país", "pa-|ís")]
    [InlineData("ciudad", "ciu-|dad")]
    [InlineData("instante", "ins-|tan-|te")]
    [InlineData("construir", "cons-|truir")]
    [InlineData("hoy", "hoy")]
    [InlineData("queso", "que-|so")]
    [InlineData("playa", "pla-|ya")]
    [InlineData("pingüino", "pin-|güi-|no")]
    [InlineData("acción", "ac-|ción")]
    [InlineData("perro", "pe-|rro")]
    [InlineData("cantando", "can-|tan-|do")]
    [InlineData("tú", "tú")]
    [InlineData("río", "rí-|o")]
    public void Spanish_words_split_by_the_rules(string word, string expected)
    {
        Assert.Equal(expected, string.Join("|", Syllabifier.Split(word)));
    }

    [Fact]
    public void Manual_hyphens_and_tokens_are_respected()
    {
        Assert.Equal("beau-|ti-|ful", string.Join("|", Syllabifier.Split("beau-ti-ful")));
        Assert.Equal("ho-|la|+|mun-|do", string.Join("|", Syllabifier.Split("hola + mundo")));
        Assert.Equal("¿Qué|ha-|ces?", string.Join("|", Syllabifier.Split("¿Qué haces?")));
        Assert.Equal("hola mundo", Syllabifier.Join(["ho-", "la", "mun-", "do"]));
        Assert.Equal("hola mundo", Syllabifier.Join(["ho-", "la", "+", "mun-", "do"]));
    }
}

public class LyricMapperTests
{
    private static List<VocalNote> Notes(params (double s, double e)[] spans) =>
        spans.Select(x => new VocalNote { StartMs = x.s, EndMs = x.e, MidiPitch = 60, Text = "x" }).ToList();

    [Fact]
    public void More_syllables_split_the_longest_notes()
    {
        var notes = Notes((0, 400), (400, 800), (800, 1600), (1600, 1800));
        var fit = LyricMapper.Fit(notes, ["a", "b", "c", "d", "e", "f"], VoiceId.Main);
        Assert.Equal(6, fit.Notes.Count);
        Assert.Equal(2, fit.Split);
        Assert.Equal(["a", "b", "c", "d", "e", "f"], fit.Notes.Select(n => n.Text).ToArray());
        Assert.True(fit.Notes.All(n => n.EndMs - n.StartMs >= LyricMapper.MinNoteMs));
        Assert.Equal(0, fit.Notes[0].StartMs);
        Assert.Equal(1800, fit.Notes[^1].EndMs);
    }

    [Fact]
    public void Fewer_syllables_merge_the_shortest_notes()
    {
        var notes = Notes((0, 400), (400, 500), (500, 900), (900, 1000));
        var fit = LyricMapper.Fit(notes, ["ho-", "la"], VoiceId.Main);
        Assert.Equal(2, fit.Notes.Count);
        Assert.Equal(2, fit.Merged);
        Assert.Equal(0, fit.Notes[0].StartMs);
        Assert.Equal(1000, fit.Notes[^1].EndMs);
    }

    [Fact]
    public void No_notes_creates_them_evenly_in_the_range()
    {
        var fit = LyricMapper.Fit([], ["a", "b", "c", "d"], VoiceId.Harmony2, 1000, 3000);
        Assert.Equal(4, fit.Notes.Count);
        Assert.All(fit.Notes, n => Assert.Equal(VoiceId.Harmony2, n.Voice));
        Assert.Equal(1000, fit.Notes[0].StartMs);
        Assert.True(fit.Notes[^1].EndMs <= 3000);
    }
}

public class TranslationWorkflowTests
{
    private static T Sta<T>(Func<T> f)
    {
        T result = default!; Exception? err = null;
        var th = new Thread(() => { try { result = f(); } catch (Exception e) { err = e; } });
        th.SetApartmentState(ApartmentState.STA); th.Start(); th.Join();
        if (err != null) throw new Exception(err.ToString(), err);
        return result;
    }

    [Fact]
    public void Translate_a_phrase_and_add_harmony_then_reload()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault(p =>
        {
            var s = new MidiLyricService(); s.Load(p);
            return s.GetAllVoiceVocalNotes().Count(n => n.Voice == VoiceId.Main) > 20 && s.GetPhrases().Count > 3;
        });
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_tr_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        try
        {
            var (phraseStart, expectedSyllables) = Sta(() =>
            {
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                var groups = vm.GetPhraseGroups(VoiceId.Main);
                Assert.True(groups.Count > 3);
                var g = groups[1];
                int before = vm.Notes.Count;

                string summary = vm.ApplyPhraseText(g, "yo canto en español ahora", autoSpanish: true);
                var syl = Syllabifier.Split("yo canto en español ahora");
                var after = vm.GetPhraseGroups(VoiceId.Main)[1];
                Assert.Equal(syl, after.Notes.Select(n => n.Text).ToList());
                Assert.Equal(before - g.Notes.Count + syl.Count, vm.Notes.Count);
                Assert.True(vm.IsDirty);
                Assert.Contains("sílabas", summary);

                // Harmony 3 from lead, then its own translation
                vm.CopyVoice(VoiceId.Main, VoiceId.Harmony3);
                Assert.Equal(vm.NotesOf(VoiceId.Main).Count, vm.NotesOf(VoiceId.Harmony3).Count);
                var h3 = vm.GetPhraseGroups(VoiceId.Harmony3)[1];
                vm.ApplyPhraseText(h3, "una segunda voz", true);

                vm.SaveTo(null);
                return (after.StartMs, syl);
            });

            var reload = new MidiLyricService();
            reload.Load(work);
            var main = reload.GetAllVoiceVocalNotes().Where(n => n.Voice == VoiceId.Main && n.StartMs >= phraseStart - 1).OrderBy(n => n.StartMs).Take(expectedSyllables.Count).ToList();
            Assert.Equal(expectedSyllables, main.Select(n => n.Text).ToList());
            var h3 = reload.GetAllVoiceVocalNotes().Where(n => n.Voice == VoiceId.Harmony3).ToList();
            Assert.NotEmpty(h3);
            var h3Phrases = reload.GetPhrases().Where(p => p.Voice == VoiceId.Harmony3).ToList();
            Assert.NotEmpty(h3Phrases);
            Assert.All(h3, n => Assert.Contains(h3Phrases, p => n.StartMs >= p.StartMs - 2 && n.EndMs <= p.EndMs + 2));
        }
        finally
        {
            File.Delete(work);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }

    [Fact]
    public void Deleting_a_harmony_drops_its_track_on_save_unless_undone()
    {
        // a library song that ships HARM3
        string? mid = null;
        foreach (var o in RoundTripTests.SampleSongs())
        {
            var svc = new MidiLyricService();
            svc.Load((string)o[0]);
            if (svc.GetAllVoiceVocalNotes().Any(n => n.Voice == VoiceId.Harmony3)) { mid = (string)o[0]; break; }
        }
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_del_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        try
        {
            static bool HasHarm3(string path) =>
                Melanchall.DryWetMidi.Core.MidiFile.Read(path).Chunks.OfType<Melanchall.DryWetMidi.Core.TrackChunk>()
                    .Any(c => c.Events.OfType<Melanchall.DryWetMidi.Core.SequenceTrackNameEvent>().Any(e => e.Text.Trim() == "HARM3"));
            Assert.True(HasHarm3(work));

            // deleted, then undone: the track stays
            Sta(() =>
            {
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                vm.ClearVoice(VoiceId.Harmony3);
                Assert.Contains(VoiceId.Harmony3, vm.DeletedVoices);
                vm.UndoCommand.Execute(null);
                Assert.NotEmpty(vm.NotesOf(VoiceId.Harmony3));
                vm.SaveTo(null);
                return 0;
            });
            Assert.True(HasHarm3(work));

            // deleted for real: the track is gone from the file
            Sta(() =>
            {
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                vm.ClearVoice(VoiceId.Harmony3);
                vm.SaveTo(null);
                Assert.Empty(vm.DeletedVoices);          // consumed by the save
                return 0;
            });
            Assert.False(HasHarm3(work));
            var reload = new MidiLyricService();
            reload.Load(work);
            Assert.DoesNotContain(reload.GetAllVoiceVocalNotes(), n => n.Voice == VoiceId.Harmony3);
        }
        finally
        {
            File.Delete(work);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }

    [Fact]
    public void New_harmony_notes_get_lyrics_and_phrases_on_save()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_tap_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        try
        {
            Sta(() =>
            {
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                vm.ClearVoice(VoiceId.Harmony2);
                vm.TapText = "hola mundo";
                Assert.Equal(4, Syllabifier.Count(vm.TapText));

                // Model side of four taps (no audio in tests): notes + automatic phrase coverage on save
                var fit = LyricMapper.Fit([], Syllabifier.Split(vm.TapText), VoiceId.Harmony2, 5000, 7000);
                vm.PushUndo("tap");
                vm.Notes.AddRange(fit.Notes);
                vm.NotifyNotesChanged();
                vm.SaveTo(null);
                return 0;
            });
            var reload = new MidiLyricService();
            reload.Load(work);
            var h2 = reload.GetAllVoiceVocalNotes().Where(n => n.Voice == VoiceId.Harmony2).OrderBy(n => n.StartMs).ToList();
            Assert.Equal(["ho-", "la", "mun-", "do"], h2.Select(n => n.Text).ToArray());
            Assert.Contains(reload.GetPhrases(), p => p.Voice == VoiceId.Harmony2 && p.StartMs <= 5000 && p.EndMs >= 6900);
        }
        finally
        {
            File.Delete(work);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }
}

public class PhraseCoverageTests
{
    [Fact]
    public void Touching_phrases_are_not_merged_and_extension_stays_bounded()
    {
        var phrases = new List<VocalPhrase>
        {
            new() { Voice = VoiceId.Main, StartMs = 1000, EndMs = 2000 },
            new() { Voice = VoiceId.Main, StartMs = 2000, EndMs = 3000 },
            new() { Voice = VoiceId.Main, StartMs = 5000, EndMs = 6000 },
        };
        var notes = new List<VocalNote>
        {
            new() { Voice = VoiceId.Main, StartMs = 1100, EndMs = 1500 },
            new() { Voice = VoiceId.Main, StartMs = 2900, EndMs = 3200 },   // sticks out of phrase 2
            new() { Voice = VoiceId.Main, StartMs = 9000, EndMs = 9300 },   // far away → new phrase
        };
        Assert.True(VocalPhrase.EnsureCoverage(phrases, notes, VoiceId.Main));
        var sorted = phrases.OrderBy(p => p.StartMs).ToList();
        Assert.Equal(4, sorted.Count);
        Assert.Equal(1000, sorted[0].StartMs); Assert.Equal(2000, sorted[0].EndMs);
        Assert.Equal(2000, sorted[1].StartMs); Assert.True(sorted[1].EndMs >= 3200 && sorted[1].EndMs <= 5000);
        Assert.Equal(5000, sorted[2].StartMs);
        Assert.True(sorted[3].StartMs <= 9000 && sorted[3].EndMs >= 9300);
        Assert.False(VocalPhrase.EnsureCoverage(phrases, notes, VoiceId.Main));   // idempotent
    }
}
