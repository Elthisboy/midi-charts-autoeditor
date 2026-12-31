using System.IO;
using System.Text.Json;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

public class VocalCheckTests
{
    private static VocalNote N(double start, double end, int pitch = 60, string text = "la", VoiceId voice = VoiceId.Main)
        => new() { StartMs = start, EndMs = end, MidiPitch = pitch, Text = text, Voice = voice };

    private static VocalPhrase P(double start, double end, VoiceId voice = VoiceId.Main)
        => new() { StartMs = start, EndMs = end, Voice = voice };

    [Fact]
    public void The_check_finds_what_the_game_would_not_accept()
    {
        var notes = new List<VocalNote>
        {
            N(1000, 1400),                       // fine
            N(1500, 1540),                       // too short
            N(2000, 2600), N(2400, 2800),        // overlapping each other
            N(9000, 9400),                       // outside every phrase
            N(1000, 1400, 20, "bajo"),           // out of the singable range
            N(1200, 1300, 60, ""),               // no lyric
        };
        var phrases = new List<VocalPhrase> { P(900, 3000) };

        var issues = VocalCheck.Run(notes, phrases, []);
        Assert.Contains(issues, i => i.Kind == "short");
        Assert.Contains(issues, i => i.Kind == "overlap");
        Assert.Contains(issues, i => i.Kind == "outside" && i.AtMs == 9000);
        Assert.Contains(issues, i => i.Kind == "range");
        Assert.Contains(issues, i => i.Kind == "nolyric");
        Assert.All(issues, i => Assert.False(string.IsNullOrWhiteSpace(i.Message)));

        // a clean chart has nothing to say
        var clean = VocalCheck.Run([N(1000, 1400)], [P(900, 1500)], []);
        Assert.Empty(clean);
    }

    [Fact]
    public void An_octave_nobody_sings_is_pointed_out()
    {
        // one low melody with a syllable, half a syllable and the start of another written an octave up
        List<VocalNote> notes =
        [
            N(0, 400, 59, "la"), N(450, 700, 72, "no-"), N(750, 1300, 59, "ra"), N(1340, 1900, 71, "+"),
            N(1950, 2010, 71, "pe"), N(2050, 2200, 59, "+"), N(2300, 2700, 60, "fa"),
        ];
        var found = VocalCheck.Run(notes, [P(0, 3000)], []).Where(i => i.Kind == "octave").ToList();
        Assert.Equal([450.0, 750, 1950], found.Select(i => i.AtMs));
        Assert.All(found, i => Assert.True(i is { Level: CheckLevel.Warning, CanFix: false }));
        Assert.Contains("dentro de la sílaba", found[1].Message);

        // a leap that stays up, one down, a sixth and back, and an octave after a rest are melodies like any other
        List<VocalNote> sung =
        [
            N(0, 400, 55), N(450, 900, 67), N(950, 1400, 67), N(1450, 1900, 69), N(1950, 2400, 67), N(2450, 2900, 67), N(2950, 3400, 55),
            N(3450, 3900, 64), N(3950, 4400, 55), N(6000, 6400, 67), N(8000, 8400, 55), N(8440, 8900, 60, "+"),
        ];
        Assert.DoesNotContain(VocalCheck.Run(sung, [P(0, 9000)], []), i => i.Kind == "octave");
    }

    [Fact]
    public void Harmonies_must_live_inside_the_phrases_of_v1()
    {
        var notes = new List<VocalNote>
        {
            N(1000, 1400, 60, "la", VoiceId.Harmony1),
            N(1000, 1400, 64, "la", VoiceId.Harmony2),   // covered
            N(5000, 5400, 64, "la", VoiceId.Harmony2),   // outside V1's phrase
        };
        var phrases = new List<VocalPhrase> { P(900, 1500, VoiceId.Harmony1), P(4900, 5500, VoiceId.Harmony2) };

        var issues = VocalCheck.Run(notes, phrases, []);
        Assert.Contains(issues, i => i.Kind == "harmphrase" && i.AtMs == 5000);
        Assert.DoesNotContain(issues, i => i.Kind == "harmphrase" && i.AtMs == 1000);

        // harmonies with no HARM1 at all are reported too
        var orphan = VocalCheck.Run([N(1000, 1400, 64, "la", VoiceId.Harmony2)], [P(900, 1500, VoiceId.Harmony2)], []);
        Assert.Contains(orphan, i => i.Kind == "noharm1");
    }
}

public class PitchTrackTests
{
    /// <summary>Writes a cache like the engine's: 10 ms per reading, A4 (440 Hz) between 1 s and 2 s.</summary>
    private static string WriteCache(string dir)
    {
        int n = 300;
        var hz = new double[n];
        var conf = new double[n];
        var db = new double[n];
        for (int i = 0; i < n; i++)
        {
            bool sung = i >= 100 && i < 200;
            hz[i] = sung ? 440 : 0;
            conf[i] = sung ? 0.9 : 0.1;
            db[i] = sung ? -12 : -90;
        }
        var path = Path.Combine(dir, "f0_lead.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            version = 1, hop_ms = 10, n, model = "full", peak_db = -10.0, hz, conf, db,
        }));
        return path;
    }

    [Fact]
    public void The_curve_reads_the_engine_cache_and_answers_about_a_note()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_pitch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var track = PitchTrack.Load(WriteCache(dir), "Voz principal");
            Assert.NotNull(track);
            Assert.False(track!.IsEmpty);

            // A4 = MIDI 69 while it sings, nothing before or after
            Assert.Equal(69, track.MedianOf(1000, 2000), 1);
            Assert.True(double.IsNaN(track.MedianOf(2100, 2900)));
            Assert.True(track.VoicedShare(1000, 2000) > 0.95);
            Assert.True(track.VoicedShare(2100, 2900) < 0.05);

            // and it can say where the sung run starts and ends (to snap a note onto it)
            var run = track.RunAround(1500);
            Assert.NotNull(run);
            Assert.InRange(run!.Value.StartMs, 950, 1050);
            Assert.InRange(run.Value.EndMs, 1950, 2100);
        }
        finally { Directory.Delete(dir, true); }
    }
}
