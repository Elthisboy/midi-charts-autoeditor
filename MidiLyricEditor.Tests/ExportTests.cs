using System.IO;
using MidiLyricEditor.Services;
using Xunit;

namespace MidiLyricEditor.Tests;

public class ExportTests
{
    [Fact]
    public void Song_ini_round_trips_and_edits_in_place()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_ini_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var p = Path.Combine(dir, "song.ini");
            File.WriteAllText(p, "﻿[song]\r\nname = Diente Blanco\r\nartist = 31 Minutos\r\ndiff_vocals = -1\r\ncharter = Lipidogo\r\nweird_key = keep me\r\n");
            var ini = SongIni.Load(p);
            Assert.Equal("Diente Blanco", ini.Get("name"));
            Assert.Equal(-1, ini.GetInt("diff_vocals", 9));
            Assert.Equal("keep me", ini.Get("WEIRD_KEY"));
            ini.Set("Charter", "Yo");
            ini.Set("diff_vocals", "3");
            ini.Set("loading_phrase", "hola");
            var text = ini.ToText();
            Assert.StartsWith("[song]", text);
            Assert.Contains("charter = Yo", text);          // original key spelling kept, value replaced
            Assert.Contains("weird_key = keep me", text);
            Assert.EndsWith("loading_phrase = hola\r\n", text);      // new keys go last
            Assert.True(text.IndexOf("name =", StringComparison.Ordinal) < text.IndexOf("charter =", StringComparison.Ordinal));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Export_copies_the_right_files_and_never_touches_the_source()
    {
        var root = Path.Combine(Path.GetTempPath(), "mle_exp_" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(root, "src");
        Directory.CreateDirectory(Path.Combine(src, ".mle"));
        try
        {
            foreach (var f in new[] { "notes.mid", "notes.mid.bak", "notes.chart", "song.ogg", "vocals.ogg", "album.png", "readme.txt", "song.ini" })
                File.WriteAllText(Path.Combine(src, f), "x");
            File.WriteAllText(Path.Combine(src, ".mle", "vocalai.json"), "{}");
            var before = Directory.GetFiles(src, "*", SearchOption.AllDirectories).OrderBy(x => x).ToArray();

            var ini = new SongIni();
            ini.Set("name", "Test");
            var dest = Path.Combine(root, "out");
            var report = SongExporter.Export(src, new ExportOptions
            {
                DestinationFolder = dest, Ini = ini, CopyAudio = true, CopyImagesAndVideo = true, CopyOtherFiles = false, IncludeChart = false,
            }, path => File.WriteAllText(path, "MIDI"));

            var files = Directory.GetFiles(dest).Select(Path.GetFileName).OrderBy(x => x).ToList();
            Assert.Equal(["album.png", "notes.mid", "song.ini", "song.ogg", "vocals.ogg"], files);
            Assert.Equal("MIDI", File.ReadAllText(Path.Combine(dest, "notes.mid")));
            Assert.Contains("name = Test", File.ReadAllText(Path.Combine(dest, "song.ini")));
            Assert.Contains("notes.chart", report.Skipped);
            Assert.Contains("readme.txt", report.Skipped);
            Assert.DoesNotContain(".mle", string.Join(",", files));
            Assert.Equal(before, Directory.GetFiles(src, "*", SearchOption.AllDirectories).OrderBy(x => x).ToArray());

            Assert.Throws<InvalidOperationException>(() => SongExporter.Export(src, new ExportOptions { DestinationFolder = src, Ini = ini }, _ => { }));
            Assert.Equal("31 Minutos - Diente Blanco", SongExporter.SuggestFolderName("31 Minutos", "Diente Blanco"));
            Assert.Equal("A-B", SongExporter.SuggestFolderName("", "A/B"));
            Assert.Equal("Santana - One - Two", SongExporter.SuggestFolderName("Santana", "One / Two"));
            Assert.Equal("X - Qué - 'Sí'", SongExporter.SuggestFolderName("X", "Qué?: \"Sí\""));
        }
        finally { Directory.Delete(root, true); }
    }
}
