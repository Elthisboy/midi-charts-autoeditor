using System.IO;
using System.Text.Json;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// The learned Hard / Medium / Easy (LearnedReducer): the editor must feed the model exactly what
/// tools/train/reducer.py fed it, and get the same chart back. The fixture holds an invented chart
/// (reducer.py fixture) with the features and the result the Python side computed.
/// </summary>
public class LearnedReducerTests
{
    private sealed record Case(string Song, string Part, int Tpb, long[][] Tempos, long[][] Sigs, JsonElement[][] Notes,
                               float[][] Features, long[] Frac, long[] Bib, Dictionary<string, JsonElement[][]> Expected);

    private static List<Case> Cases()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "learned_reducer.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return doc.RootElement.GetProperty("cases").Deserialize<List<Case>>(opts)!;
    }

    private static TempoGrid GridOf(Case c)
    {
        using var mgr = new TempoMapManager(new TicksPerQuarterNoteTimeDivision((short)c.Tpb));
        foreach (var t in c.Tempos) mgr.SetTempo(t[0], new Tempo(t[1]));
        foreach (var s in c.Sigs) mgr.SetTimeSignature(s[0], new TimeSignature((int)s[1], (int)s[2]));
        return TempoGrid.FromTempoMap(mgr.TempoMap, 3_600_000);
    }

    private static InstrumentType Inst(string part) => part switch
    {
        "guitar" => InstrumentType.Guitar, "bass" => InstrumentType.Bass, "drums" => InstrumentType.Drums, _ => InstrumentType.Keys,
    };

    private static List<InstrumentNote> Expert(Case c) => c.Notes.Select(n => new InstrumentNote
    {
        StartMs = n[0].GetDouble(), DurationMs = n[1].GetDouble() - n[0].GetDouble(), Lane = n[2].GetInt32(),
        IsHopo = n[3].GetBoolean(), IsTom = n[4].GetBoolean(),
    }).ToList();

    [Fact]
    public void The_model_ships_with_the_editor()
    {
        Assert.True(LearnedReducer.Available, LearnedReducer.LoadError);
    }

    [Fact]
    public void Features_match_the_training_side()
    {
        foreach (var c in Cases())
        {
            var grid = GridOf(c);
            var track = new InstrumentTrack(Inst(c.Part));
            var onsets = DifficultyReducer.ModelInputs(Expert(c), grid);
            Assert.Equal(c.Features.Length, onsets.Count);
            var (x, frac, bib) = LearnedReducer.Features(onsets, grid);
            int nf = c.Features[0].Length, bad = 0;
            double worst = 0;
            for (int i = 0; i < onsets.Count; i++)
            {
                for (int k = 0; k < nf; k++)
                {
                    double d = Math.Abs(x[i * nf + k] - c.Features[i][k]);
                    worst = Math.Max(worst, d);
                    if (d > 1e-3) bad++;
                }
                if (frac[i] != c.Frac[i] || bib[i] != c.Bib[i]) bad++;
            }
            Assert.True(bad <= onsets.Count / 200, $"{c.Song} ({c.Part}): {bad} valores distintos, peor {worst}");
        }
    }

    [Fact]
    public void The_editor_reduces_like_the_training_side()
    {
        foreach (var c in Cases())
        {
            var grid = GridOf(c);
            var track = new InstrumentTrack(Inst(c.Part));
            foreach (var n in Expert(c)) track.NotesByDifficulty[Difficulty.Expert].Add(n);
            DifficultyReducer.Apply(track, grid, null, true, out bool used);
            Assert.True(used, LearnedReducer.LoadError);
            foreach (var (name, d) in new[] { ("hard", Difficulty.Hard), ("medium", Difficulty.Medium), ("easy", Difficulty.Easy) })
            {
                var want = c.Expected[name].Select(r => (Math.Round(r[0].GetDouble()), string.Join(",", r[1].EnumerateArray().Select(l => l.GetInt32()))))
                                           .ToHashSet();
                var got = track.NotesByDifficulty[d].GroupBy(n => Math.Round(n.StartMs))
                               .Select(g => (g.Key, string.Join(",", g.Select(n => n.Lane).OrderBy(l => l)))).ToHashSet();
                int same = got.Count(want.Contains);
                double agree = 2.0 * same / Math.Max(1, got.Count + want.Count);
                Assert.True(agree >= 0.99, $"{c.Song} ({c.Part}) {name}: {agree:P1} igual ({got.Count} vs {want.Count})");
            }
        }
    }
}
