using System.IO;
using System.Text.Json;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// The parts of the song: reading and writing the <c>[section …]</c> markers of the chart, and the
/// context the engine needs to find them (bars from the time signatures, singing from the vocal track).
/// </summary>
public class SectionTests
{
    /// <summary>120 bpm, 4/4 (a bar = 2 s) with an EVENTS track carrying the given texts (ms → tick).</summary>
    private static MidiFile ChartWith(params (double Ms, string Text)[] texts)
    {
        const int tpb = 480;
        var file = SongProject.BuildEmptyMidi(120, tpb, 60_000, "test");
        var events = file.GetTrackChunks().First(t => t.Events.OfType<SequenceTrackNameEvent>()
                                                      .Any(n => n.Text == "EVENTS"));
        var kept = new List<(long Tick, MidiEvent Event)>();
        long abs = 0;
        foreach (var evt in events.Events)
        {
            abs += evt.DeltaTime;
            if (evt is not EndOfTrackEvent) kept.Add((abs, evt));
        }
        foreach (var (ms, text) in texts)
            kept.Add(((long)Math.Round(ms / 500.0 * tpb), new TextEvent(text)));
        events.Events.Clear();
        long prev = 0;
        foreach (var (tick, evt) in kept.OrderBy(x => x.Tick))
        {
            evt.DeltaTime = Math.Max(0, tick - prev);
            events.Events.Add(evt);
            prev = Math.Max(prev, tick);
        }
        return file;
    }

    [Fact]
    public void TheSectionsOfAChartAreReadInEveryStyleGamesWriteThem()
    {
        var file = ChartWith(
            (2000, "[section Intro]"),
            (6000, "[section verse_1]"),       // the Rock Band converters' style
            (10_000, "[prc_chorus]"),          // Rock Band's own
            (12_000, "[lyric hello]"),         // not a section
            (14_000, "[end]"));
        var sections = SongSections.Read(file);
        Assert.Equal(3, sections.Count);
        Assert.Equal(["Intro", "verse 1", "chorus"], sections.Select(s => s.Name));
        Assert.Equal(2000, sections[0].StartMs, 1);
        Assert.Equal(10_000, sections[2].StartMs, 1);
    }

    [Fact]
    public void WritingSectionsReplacesTheOldOnesAndKeepsEverythingElse()
    {
        var file = ChartWith((2000, "[section Vieja]"), (4000, "[lyric hola]"), (30_000, "[end]"));
        int written = SongSections.Write(file, [new SongSection(8000, "coro 1"), new SongSection(1000, "intro")]);
        Assert.Equal(2, written);

        var sections = SongSections.Read(file);
        Assert.Equal(["intro", "coro 1"], sections.Select(s => s.Name));
        Assert.Equal(1000, sections[0].StartMs, 1);
        Assert.Equal(8000, sections[1].StartMs, 1);

        var texts = file.GetTrackChunks()
                        .SelectMany(t => t.Events.OfType<BaseTextEvent>())
                        .Select(e => e.Text).ToList();
        Assert.Contains("[lyric hola]", texts);
        Assert.Contains("[end]", texts);
        Assert.DoesNotContain("[section Vieja]", texts);
    }

    [Fact]
    public void AnEmptyListLeavesTheChartWithoutSections()
    {
        var file = ChartWith((2000, "[section Intro]"), (30_000, "[end]"));
        Assert.Equal(0, SongSections.Write(file, []));
        Assert.Empty(SongSections.Read(file));
        Assert.Contains("[end]", file.GetTrackChunks().SelectMany(t => t.Events.OfType<BaseTextEvent>()).Select(e => e.Text));
    }

    [Fact]
    public void AChartWithoutAnEventsTrackGetsOne()
    {
        var file = new MidiFile(new TrackChunk(new SetTempoEvent(500_000)));
        Assert.Equal(1, SongSections.Write(file, [new SongSection(0, "intro")]));
        Assert.Single(SongSections.Read(file));
        Assert.Contains(file.GetTrackChunks(), t => t.Events.OfType<SequenceTrackNameEvent>().Any(n => n.Text == "EVENTS"));
    }

    [Fact]
    public void ANameWithBracketsCannotBreakTheMarker()
    {
        var file = ChartWith((30_000, "[end]"));
        SongSections.Write(file, [new SongSection(1000, "co[ro]\n1"), new SongSection(2000, "   ")]);
        var sections = SongSections.Read(file);
        Assert.Single(sections);                      // the blank name is not written
        Assert.Equal("coro1", sections[0].Name);
    }

    [Fact]
    public void TheKindOfAPartIsRecognisedInSpanishAndInEnglish()
    {
        Assert.Equal("chorus", SongSections.KindOf("coro 2"));
        Assert.Equal("chorus", SongSections.KindOf("Chorus 1"));
        Assert.Equal("prechorus", SongSections.KindOf("pre-coro 1"));
        Assert.Equal("prechorus", SongSections.KindOf("Pre-Chorus 3"));
        Assert.Equal("verse", SongSections.KindOf("verso 3"));
        Assert.Equal("solo", SongSections.KindOf("gtr solo 1a"));
        Assert.Equal("intro", SongSections.KindOf("Intro"));
        Assert.Equal("outro", SongSections.KindOf("outro"));
        Assert.Equal("bridge", SongSections.KindOf("puente"));
        Assert.Equal("part", SongSections.KindOf("parte B"));
    }

    [Fact]
    public void SectionsSurviveARoundTripThroughTheFile()
    {
        var file = ChartWith((60_000, "[end]"));
        var wanted = new List<SongSection>
        {
            new(0, "intro"), new(8000, "verso 1"), new(16_000, "pre-coro 1"), new(20_000, "coro 1"),
        };
        SongSections.Write(file, wanted);
        var path = Path.Combine(Path.GetTempPath(), "mle_sections_" + Guid.NewGuid().ToString("N") + ".mid");
        try
        {
            file.Write(path);
            var back = SongSections.Read(MidiFile.Read(path));
            Assert.Equal(wanted.Select(s => s.Name), back.Select(s => s.Name));
            for (int i = 0; i < wanted.Count; i++)
                Assert.Equal(wanted[i].StartMs, back[i].StartMs, 2);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ── what the engine is told ───────────────────────────────────────

    [Fact]
    public void TheTimeSignaturesGoToTheEngineSoItCountsBarsRight()
    {
        const int tpb = 480;
        var meta = new TrackChunk(new SequenceTrackNameEvent("test"), new TimeSignatureEvent(4, 4), new SetTempoEvent(500_000));
        meta.Events.Add(new TimeSignatureEvent(6, 8) { DeltaTime = 4 * tpb * 8 });     // bar 9
        var file = new MidiFile(meta) { TimeDivision = new TicksPerQuarterNoteTimeDivision(tpb) };
        var rows = ChartAiRunner.SignatureRows(file.GetTempoMap());
        Assert.Equal(2, rows.Count);
        Assert.Equal((0L, 4, 4), rows[0]);
        Assert.Equal((4L * tpb * 8, 6, 8), rows[1]);
    }

    [Fact]
    public async Task TheContextFileCarriesTheBarsAndWhatIsSung()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_ctx_" + Guid.NewGuid().ToString("N"));
        try
        {
            var req = new ChartAiRequest
            {
                WorkDir = dir,
                Tempo = [(0L, 120.0, 0.0)],
                Signatures = [(0L, 3, 4)],
                VocalSpans = [(1000.0, 1500.0), (2000.0, 2600.0)],
            };
            var path = await ChartAiRunner.WriteContextAsync(req, CancellationToken.None);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var sig = doc.RootElement.GetProperty("signatures")[0];
            Assert.Equal(3, sig.GetProperty("numerator").GetInt32());
            Assert.Equal(4, sig.GetProperty("denominator").GetInt32());
            var vocals = doc.RootElement.GetProperty("vocals");
            Assert.Equal(2, vocals.GetArrayLength());
            Assert.Equal(1000.0, vocals[0][0].GetDouble());
            Assert.Equal(2600.0, vocals[1][1].GetDouble());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TheMapTheEngineSendsBackBecomesSectionsOfTheChart()
    {
        const string json = """
        {
          "version": 4, "bpm": 120.0, "device": "cpu",
          "sections": [
            { "start_bar": 0, "end_bar": 8, "start_ms": 0.0, "end_ms": 16000.0, "cls": 2, "kind": "intro", "name": "intro", "conf": 1.0, "vocal": 0.0 },
            { "start_bar": 8, "end_bar": 24, "start_ms": 16000.0, "end_ms": 48000.0, "cls": 0, "kind": "verse", "name": "verso 1", "conf": 0.8, "vocal": 0.9 }
          ],
          "guitar": { "expert": [ { "t": 1000.0, "len": 0.0, "lane": 0, "vel": 100 } ], "hard": [], "medium": [], "easy": [] }
        }
        """;
        var path = Path.Combine(Path.GetTempPath(), "mle_chartai_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, json);
            var result = ChartAiResult.Load(path);
            Assert.Equal(2, result.Sections.Count);
            Assert.Equal("verso 1", result.Sections[1].Name);
            Assert.Equal("verse", result.Sections[1].Kind);

            var file = ChartWith((60_000, "[end]"));
            int written = SongSections.Write(file, result.Sections.Select(s => s.ToSection()).ToList());
            Assert.Equal(2, written);
            var back = SongSections.Read(file);
            Assert.Equal(["intro", "verso 1"], back.Select(s => s.Name));
            Assert.Equal(16_000, back[1].StartMs, 1);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
