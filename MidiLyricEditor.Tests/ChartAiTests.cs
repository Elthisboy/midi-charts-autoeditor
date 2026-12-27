using System.IO;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using Xunit;

namespace MidiLyricEditor.Tests;

[Collection("AppSettings")]   // these tests point the app settings at their own file: never at the same time
public class ChartAiTests
{
    /// <summary>A note the generator wants strummed keeps its mark in the .mid (without it the game plays a HOPO).</summary>
    [Fact]
    public void Forced_strums_reach_the_file_and_come_back()
    {
        const string json = """
        {"guitar":{"expert":[
          {"t":0,"len":0,"lane":0,"hopo":false,"strum":false,"exact":true},
          {"t":125,"len":0,"lane":1,"hopo":false,"strum":true,"exact":true},
          {"t":250,"len":0,"lane":2,"hopo":true,"strum":false,"exact":true}]}}
        """;
        var result = System.Text.Json.JsonSerializer.Deserialize<ChartAiResult>(json)!;
        var track = new InstrumentTrack(InstrumentType.Guitar);
        foreach (var n in ChartAiImporter.Build(result, InstrumentType.Guitar, null)[Difficulty.Expert]) track.NotesByDifficulty[Difficulty.Expert].Add(n);
        var file = SongProject.BuildEmptyMidi(120, 480, 4000, "test");
        InstrumentMidiParser.ApplyTracks(file, [track]);

        List<int> Marks(int note) => file.GetTrackChunks().SelectMany(c => c.GetNotes()).Where(n => n.NoteNumber == note).Select(n => (int)n.Time).ToList();
        Assert.Equal([120], Marks(102));
        Assert.Equal([240], Marks(101));

        var again = new InstrumentTrack(InstrumentType.Guitar);
        InstrumentMidiParser.PopulateTracks(file, [again]);
        var notes = again.NotesByDifficulty[Difficulty.Expert];
        Assert.Equal([false, true, false], notes.Select(n => n.IsStrum));
        Assert.Equal([false, false, true], notes.Select(n => n.IsHopo));

        // made a HOPO by hand: the strum mark goes away
        notes[1].IsHopo = true;
        InstrumentMidiParser.ApplyTracks(file, [again]);
        Assert.Empty(Marks(102));
        Assert.Equal([120, 240], Marks(101));
    }

    private const string SampleJson = """
    {
      "version": 1, "bpm": 120.0, "device": "cuda",
      "drums": {
        "expert": [
          { "t": 1000.0, "len": 62.5, "lane": 0, "vel": 100, "tom": false },
          { "t": 1012.0, "len": 62.5, "lane": 2, "vel": 100, "tom": true },
          { "t": 1500.0, "len": 62.5, "lane": 2, "vel": 100, "tom": false },
          { "t": 1500.0, "len": 62.5, "lane": 2, "vel": 100, "tom": false },
          { "t": 1790.0, "len": 62.5, "lane": 4, "vel": 100, "tom": true }
        ],
        "hard": [ { "t": 1000.0, "len": 62.5, "lane": 0, "vel": 100, "tom": false } ],
        "medium": [], "easy": []
      },
      "bass": {
        "expert": [
          { "t": 1000.0, "len": 900.0, "lane": 1, "vel": 100, "hopo": false, "strum": false },
          { "t": 2000.0, "len": 40.0, "lane": 3, "vel": 100, "hopo": true, "strum": false }
        ],
        "hard": [], "medium": [], "easy": []
      },
      "guitar": {
        "expert": [
          { "t": 1000.0, "len": 0.0, "lane": 0, "vel": 100, "hopo": false, "strum": false },
          { "t": 1000.0, "len": 0.0, "lane": 1, "vel": 100, "hopo": false, "strum": false },
          { "t": 1500.0, "len": 600.0, "lane": 2, "vel": 100, "hopo": false, "strum": false }
        ],
        "hard": [ { "t": 1000.0, "len": 0.0, "lane": 0, "vel": 100, "hopo": false, "strum": false } ],
        "medium": [], "easy": []
      },
      "keys": null
    }
    """;

    private static ChartAiResult LoadSample()
    {
        var path = Path.Combine(Path.GetTempPath(), "mle_chartai_" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, SampleJson);
        try { return ChartAiResult.Load(path); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Generated_notes_snap_to_the_grid_and_keep_tom_and_hopo_flags()
    {
        var r = LoadSample();
        var grid = TempoGrid.Fixed(120, 4, 60_000);        // 1/32 = 62.5 ms, 1/24 = 83.3 ms

        var drums = ChartAiImporter.Build(r, InstrumentType.Drums, grid)[Difficulty.Expert];
        Assert.Equal(4, drums.Count);                        // the duplicate at 1500 collapses
        Assert.Equal(1000, drums[0].StartMs, 3);
        Assert.Equal(1000, drums[1].StartMs, 3);             // 1012 → nearest 1/32
        Assert.True(drums[1].IsTom);
        Assert.False(drums[2].IsTom);
        Assert.Equal(1812.5, drums[3].StartMs, 3);           // 1790 → 1812.5 (within 35 ms)
        Assert.All(drums, n => Assert.Equal(0, n.DurationMs));
        Assert.Single(ChartAiImporter.Build(r, InstrumentType.Drums, grid)[Difficulty.Hard]);
        Assert.Empty(ChartAiImporter.Build(r, InstrumentType.Drums, grid)[Difficulty.Easy]);

        var bass = ChartAiImporter.Build(r, InstrumentType.Bass, grid)[Difficulty.Expert];
        Assert.Equal(2, bass.Count);
        Assert.Equal(1000, bass[0].StartMs, 3);
        Assert.Equal(916.667, bass[0].DurationMs, 2);        // 1900 → 1916.67 (nearest line: the 1/24 grid)
        Assert.Equal(0, bass[1].DurationMs, 3);              // a 40 ms tail (< 1/16) is not a sustain
        Assert.True(bass[1].IsHopo);
        Assert.Equal(3, bass[1].Lane);

        // at 60 BPM (1/32 = 125 ms) a point 60 ms from every grid line is left where it is
        Assert.Equal(1060, ChartAiImporter.Snap(1060, TempoGrid.Fixed(60, 4, 60_000)), 3);
    }

    [Fact]
    public void Tom_markers_are_written_and_read_back_for_pro_drums()
    {
        var midi = new MidiFile(new TrackChunk(new SetTempoEvent(500_000)));
        midi.TimeDivision = new TicksPerQuarterNoteTimeDivision(480);
        var drums = new InstrumentTrack(InstrumentType.Drums);
        drums.NotesByDifficulty[Difficulty.Expert].Add(new InstrumentNote { StartMs = 1000, Lane = 2, IsTom = true });
        drums.NotesByDifficulty[Difficulty.Expert].Add(new InstrumentNote { StartMs = 1000, Lane = 0 });
        drums.NotesByDifficulty[Difficulty.Expert].Add(new InstrumentNote { StartMs = 1500, Lane = 2 });
        drums.NotesByDifficulty[Difficulty.Expert].Add(new InstrumentNote { StartMs = 2000, Lane = 4, IsTom = true });
        drums.NotesByDifficulty[Difficulty.Hard].Add(new InstrumentNote { StartMs = 2000, Lane = 4, IsTom = true });
        InstrumentMidiParser.ApplyTracks(midi, [drums]);

        var chunk = midi.GetTrackChunks().First(c => c.Events.OfType<SequenceTrackNameEvent>().Any(e => e.Text == "PART DRUMS"));
        var markers = chunk.GetNotes().Where(n => (int)n.NoteNumber >= 110 && (int)n.NoteNumber <= 112).ToList();
        Assert.Equal(2, markers.Count);                                   // one per (lane, tick): 110 @ 1000, 112 @ 2000 shared by both difficulties
        Assert.Contains(markers, m => (int)m.NoteNumber == 110 && m.Time == 960);
        Assert.Contains(markers, m => (int)m.NoteNumber == 112 && m.Time == 1920);

        var back = new InstrumentTrack(InstrumentType.Drums);
        InstrumentMidiParser.PopulateTracks(midi, [back]);
        var x = back.NotesByDifficulty[Difficulty.Expert].OrderBy(n => n.StartMs).ThenBy(n => n.Lane).ToList();
        Assert.Equal(4, x.Count);
        Assert.False(x[0].IsTom);                                          // kick
        Assert.True(x[1].IsTom);                                           // yellow tom at 1000
        Assert.False(x[2].IsTom);                                          // yellow cymbal at 1500
        Assert.True(x[3].IsTom);                                           // green tom
        Assert.True(back.NotesByDifficulty[Difficulty.Hard].Single().IsTom);
        Assert.All(x, n => Assert.Equal(n.IsTom, n.SourceTom));

        // flipping a tom back to a cymbal rewrites the markers
        x[1].IsTom = false;
        InstrumentMidiParser.ApplyTracks(midi, [back]);
        markers = chunk.GetNotes().Where(n => (int)n.NoteNumber >= 110 && (int)n.NoteNumber <= 112).ToList();
        Assert.Single(markers);
        Assert.Equal(112, (int)markers[0].NoteNumber);
    }

    [Fact]
    public void Bass_engine_choices_normalize_and_map_to_muscriptor_sizes()
    {
        if (Edition.IsPublic) return;       // MuScriptor
        Assert.Equal(BassEngines.Fusion, BassEngines.Normalize(null));
        Assert.Equal(BassEngines.Fusion, BassEngines.Normalize("algo raro"));
        Assert.Equal(BassEngines.CharterMsLarge, BassEngines.Normalize(BassEngines.CharterMsLarge));
        Assert.Equal(BassEngines.CharterMsLarge, BassEngines.Normalize("muscriptor-large"));     // v1.10 choice → its colours on the charter
        Assert.Equal(BassEngines.Ours, BassEngines.Normalize(BassEngines.Ours));
        Assert.False(BassEngines.IsMuScriptor(BassEngines.Charter));
        Assert.True(BassEngines.IsMuScriptor(BassEngines.CharterMsMedium));
        Assert.Equal("medium", BassEngines.Size(BassEngines.CharterMsMedium));
        Assert.Equal("large", BassEngines.Size(BassEngines.CharterMsLarge));
        Assert.Equal("https://huggingface.co/MuScriptor/muscriptor-large", BassEngines.LicenceUrl("large"));
        Assert.All(BassEngines.Options, o => Assert.Equal(o.Key, BassEngines.Normalize(o.Key)));   // every option survives a reload
        Assert.All(GuitarEngines.Options, o => Assert.Equal(o.Key, GuitarEngines.Normalize(o.Key)));
        Assert.All(DrumEngines.Options, o => Assert.Equal(o.Key, DrumEngines.Normalize(o.Key)));
        Assert.Equal(GuitarEngines.Fretformer3, GuitarEngines.Normalize(null));
        Assert.Equal(GuitarEngines.Fretformer3, GuitarEngines.Normalize("fretformer"));          // Fretformer 2 + arcade (before v1.16)
        Assert.Equal(DrumEngines.Fusion, DrumEngines.Normalize(null));
        Assert.True(DrumEngines.UsesFretformer(null) && BassEngines.UsesFretformer(null) && !BassEngines.UsesFretformer(BassEngines.Charter));
        Assert.Equal(BassEngines.Fretformer3, BassEngines.Normalize(BassEngines.Fretformer3));
        Assert.True(DrumEngines.UsesFretformer(DrumEngines.Fretformer3));
        Assert.False(DrumEngines.UsesFretformer(DrumEngines.Charter));
    }

    [Fact]
    public void Engine_choices_become_chartai_arguments_for_the_parts_generated()
    {
        if (Edition.IsPublic) return;       // MuScriptor
        string A(ChartAiRequest r) => ChartAiRunner.EngineArgs(r);
        var all = new ChartAiRequest { WorkDir = "x", Drums = true, Bass = true, Guitar = true };
        Assert.Equal(" --drums-engine fusion --guitar-engine fretformer3 --bass-engine fusion", A(all));
        Assert.Equal(" --drums-engine strum --guitar-engine charter --bass-engine fretformer3",
                     A(new ChartAiRequest { WorkDir = "x", Drums = true, Bass = true, Guitar = true, DrumEngine = DrumEngines.Strum,
                                            GuitarEngine = GuitarEngines.Charter, BassEngine = BassEngines.Fretformer3 }));
        Assert.Equal(" --drums-engine charter --guitar-engine ours",
                     A(new ChartAiRequest { WorkDir = "x", Drums = true, Bass = true, Guitar = true, DrumEngine = DrumEngines.Charter,
                                            GuitarEngine = GuitarEngines.Ours, BassEngine = BassEngines.Ours }));
        Assert.Equal(" --bass-engine charter --bass-colour muscriptor --bass-model large",
                     A(new ChartAiRequest { WorkDir = "x", Drums = false, Bass = true, BassEngine = BassEngines.CharterMsLarge }));
        Assert.Equal("", A(new ChartAiRequest { WorkDir = "x", Drums = false, Bass = false, Keys = true }));
    }

    [Fact]
    public void The_bass_engine_is_remembered_between_sessions()
    {
        if (Edition.IsPublic) return;       // MuScriptor
        var file = Path.Combine(Path.GetTempPath(), "mle_settings_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            AppSettings.UseFile(file);
            Assert.Equal(BassEngines.Fusion, AppSettings.BassEngine);
            Assert.Equal(DrumEngines.Fusion, AppSettings.DrumEngine);
            Assert.Equal(GuitarEngines.Fretformer3, AppSettings.GuitarEngine);
            AppSettings.BassEngine = BassEngines.CharterMsLarge;
            AppSettings.DrumEngine = DrumEngines.Strum;
            AppSettings.UseFile(file);
            Assert.Equal(BassEngines.CharterMsLarge, AppSettings.BassEngine);
            Assert.Equal(DrumEngines.Strum, AppSettings.DrumEngine);
            Assert.Equal(BassEngines.CharterMsLarge, AppSettings.Merge([])["BassEngine"]);
            File.WriteAllText(file, "{\"BassEngine\":\"otra-cosa\"}");
            AppSettings.UseFile(file);
            Assert.Equal(BassEngines.Fusion, AppSettings.BassEngine);                // unknown → the default
            // settings from before v1.12: the old defaults move to the charter, a MuScriptor bass keeps MuScriptor
            File.WriteAllText(file, "{\"BassEngine\":\"ours\",\"UseFretformer\":true}");
            AppSettings.UseFile(file);
            Assert.Equal(BassEngines.Fusion, AppSettings.BassEngine);
            Assert.Equal(GuitarEngines.Fretformer3, AppSettings.GuitarEngine);
            // settings from v1.12–1.15: guitar / drums left on the own model (the default then) move to
            // the current defaults; STRUM and «Propio» stay what was chosen
            File.WriteAllText(file, "{\"EnginesVersion\":2,\"GuitarEngine\":\"charter\",\"DrumEngine\":\"charter\",\"BassEngine\":\"charter\"}");
            AppSettings.UseFile(file);
            Assert.Equal(GuitarEngines.Fretformer3, AppSettings.GuitarEngine);
            Assert.Equal(DrumEngines.Fusion, AppSettings.DrumEngine);
            Assert.Equal(BassEngines.Fusion, AppSettings.BassEngine);
            File.WriteAllText(file, "{\"EnginesVersion\":2,\"GuitarEngine\":\"ours\",\"DrumEngine\":\"strum\"}");
            AppSettings.UseFile(file);
            Assert.Equal(GuitarEngines.Ours, AppSettings.GuitarEngine);
            Assert.Equal(DrumEngines.Strum, AppSettings.DrumEngine);
            // v1.16–1.20 left on their defaults (bass: own model, drums: Fretformer 3) move to both together, once
            File.WriteAllText(file, "{\"EnginesVersion\":3,\"DrumEngine\":\"fretformer3\",\"BassEngine\":\"charter\"}");
            AppSettings.UseFile(file);
            Assert.Equal((BassEngines.Fusion, DrumEngines.Fusion), (AppSettings.BassEngine, AppSettings.DrumEngine));
            AppSettings.BassEngine = BassEngines.Charter;
            AppSettings.DrumEngine = DrumEngines.Fretformer3;
            AppSettings.UseFile(file);
            Assert.Equal((BassEngines.Charter, DrumEngines.Fretformer3), (AppSettings.BassEngine, AppSettings.DrumEngine));
            // from v1.16 on the own model is a real choice
            AppSettings.GuitarEngine = GuitarEngines.Charter;
            AppSettings.DrumEngine = DrumEngines.Charter;
            AppSettings.UseFile(file);
            Assert.Equal(GuitarEngines.Charter, AppSettings.GuitarEngine);
            Assert.Equal(DrumEngines.Charter, AppSettings.DrumEngine);
            File.WriteAllText(file, "{\"BassEngine\":\"muscriptor-medium\"}");
            AppSettings.UseFile(file);
            Assert.Equal(BassEngines.CharterMsMedium, AppSettings.BassEngine);
            // after v1.12 «ours» is a real choice
            AppSettings.BassEngine = BassEngines.Ours;
            AppSettings.UseFile(file);
            Assert.Equal(BassEngines.Ours, AppSettings.BassEngine);
        }
        finally
        {
            AppSettings.UseFile(TestSetup.SettingsFile);   // back to the tests' own file, never the user's
            File.Delete(file);
        }
    }

    [Fact]
    public void Stems_are_picked_by_clone_hero_names()
    {
        var paths = new[] { @"C:\s\song.ogg", @"C:\s\drums_1.ogg", @"C:\s\drums_2.ogg", @"C:\s\rhythm.ogg", @"C:\s\guitar.ogg", @"C:\s\keys.ogg" };
        // files do not exist → IsSilent is false → names decide
        Assert.Equal(2, ChartAiRunner.StemsFor(InstrumentType.Drums, paths).Count);
        Assert.Single(ChartAiRunner.StemsFor(InstrumentType.Bass, paths));          // rhythm.ogg stands in for bass.ogg
        Assert.Single(ChartAiRunner.StemsFor(InstrumentType.Guitar, paths));
        Assert.Single(ChartAiRunner.StemsFor(InstrumentType.Keys, paths));
        Assert.Empty(ChartAiRunner.StemsFor(InstrumentType.Drums, [@"C:\s\song.ogg"]));
        Assert.Empty(ChartAiRunner.StemsFor(InstrumentType.Keys, [@"C:\s\song.ogg", @"C:\s\guitar.ogg"]));
    }

    [Fact]
    public void Guitar_and_keys_parts_are_read_and_imported_like_bass()
    {
        var r = LoadSample();
        Assert.NotNull(r.Guitar);
        Assert.Null(r.Keys);
        Assert.Same(r.Guitar, r.For(InstrumentType.Guitar));
        Assert.Equal(3, r.Count(InstrumentType.Guitar, Difficulty.Expert));
        Assert.Equal(1, r.Count(InstrumentType.Guitar, Difficulty.Hard));
        Assert.Equal(0, r.Count(InstrumentType.Keys, Difficulty.Expert));

        var notes = ChartAiImporter.Build(r, InstrumentType.Guitar, null);
        var x = notes[Difficulty.Expert];
        Assert.Equal(3, x.Count);
        Assert.Equal([0, 1], x.Where(n => n.StartMs == 1000).Select(n => n.Lane).OrderBy(l => l));   // a chord: two lanes on one tick
        Assert.Equal(600, x.Single(n => n.Lane == 2).DurationMs, 1);                                   // sustain kept (no grid → ≥ 120 ms)
        Assert.All(x, n => Assert.False(n.IsTom));
        Assert.Empty(ChartAiImporter.Build(r, InstrumentType.Keys, null)[Difficulty.Expert]);
    }
}
