using System.Globalization;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>The program in Spanish and in English. Changes the language of the whole process: it runs with nothing else.</summary>
[CollectionDefinition("Language", DisableParallelization = true)]
public class LanguageCollection;

[Collection("Language")]
public class LanguageTests
{
    private static string Source([System.Runtime.CompilerServices.CallerFilePath] string here = "")
        => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(here)!)!, "MidiLyricEditor");

    private static IEnumerable<string> Files(string pattern) => Directory.EnumerateFiles(Source(), pattern, SearchOption.AllDirectories)
        .Where(f => !Regex.IsMatch(f, @"[\\/](obj|bin)[\\/]") && Path.GetFileName(f) != "L.cs");

    private static void InEnglish(Action a)
    {
        L.Use(L.English);
        try { a(); } finally { L.Use(L.Spanish); }
    }

    /// <summary>1.22.0 sent «backing» instead of «coros» in English and the engine stopped.</summary>
    [Fact]
    public void WhatTheEngineIsToldDoesNotChangeWithTheLanguage() => InEnglish(() =>
    {
        var py = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Source())!, "tools", "vocalai", "vocalai.py"));
        var choices = Regex.Match(py, @"""--arrangement"".*?choices=\[(.*?)\]", RegexOptions.Singleline).Groups[1].Value;
        foreach (var a in Enum.GetValues<VocalArrangement>())
        {
            Assert.Contains($"\"{a.Flag()}\"", choices);
            Assert.Equal(a, VocalAiOptions.ParseArrangement(a.Flag()));
        }
    });

    [Fact]
    public void OneIsSingularInEnglish() => InEnglish(() =>
    {
        Assert.Equal("1 song found · 1 ticked", L.F($"{1} canciones encontradas · {1} marcadas"));
        Assert.Equal("11 songs found · 1 ticked", L.F($"{11} canciones encontradas · {1} marcadas"));
        Assert.Equal("Downloaded", L.Engine("Descargada"));
        Assert.Equal("Harmonies from our own model — V2: 146 notes", L.Engine("Armonías del modelo propio — V2: 146 notas"));
    });

    [Theory]
    [InlineData(null, "es-CL", "es")]
    [InlineData("auto", "es-ES", "es")]
    [InlineData("auto", "ca-ES", "es")]
    [InlineData("auto", "en-US", "en")]
    [InlineData("auto", "pt-BR", "en")]
    [InlineData("es", "en-US", "es")]
    [InlineData("en", "es-MX", "en")]
    [InlineData("otra cosa", "de-DE", "en")]
    public void TheComputersLanguageDecidesUnlessTheUserChose(string? setting, string system, string expected)
        => Assert.Equal(expected, L.Resolve(setting, CultureInfo.GetCultureInfo(system)));

    [Fact]
    public void SpanishIsWhatIsWrittenInTheCode()
    {
        Assert.Equal("Guardar", L.T("Guardar"));
        Assert.Equal("Quedan 3", L.F($"Quedan {3}"));
    }

    [Fact]
    public void EnglishAndWhatHasNoTranslation() => InEnglish(() =>
    {
        Assert.Equal("Save", L.T("Guardar"));
        Assert.Equal("Voices merged → 7 notes in V0.", L.F($"Voces fusionadas → {7} notas en V0."));
        Assert.Equal("Esto no está traducido 4", L.F($"Esto no está traducido {4}"));
    });

    /// <summary>Same values in both: a missing one would lose a number, an extra one would crash.</summary>
    [Fact]
    public void TranslationsKeepTheirValues()
    {
        static HashSet<string> Holes(string s) => Regex.Matches(s, @"(?<!\{)\{(\d+)[^{}]*\}").Select(m => m.Value).ToHashSet();
        foreach (var (es, en) in L.Table.Concat(L.EngineTable))
        {
            Assert.False(string.IsNullOrWhiteSpace(en), es);
            var (a, b) = (Holes(es), Holes(en));
            if (es.Contains("{3: texto}")) continue;           // the marks of the lyrics, not a value
            Assert.True(b.IsSubsetOf(a), es);
            // Spanish agrees its plurals in more words: only those may be left out
            foreach (var h in a.Except(b)) Assert.Matches(@"\w" + Regex.Escape(h), es);
            Assert.Equal(es.StartsWith(' '), en.StartsWith(' '));
            Assert.Equal(es.EndsWith(' '), en.EndsWith(' '));
        }
    }

    [Fact]
    public void EveryTextOfTheWindowsIsTranslated()
    {
        var missing = new List<string>();
        int seen = 0;
        foreach (var file in Files("*.xaml"))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"\{l:T '((?:[^'\\]|\\.)*)'\}"))
            {
                seen++;
                var key = WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1"));
                if (key.StartsWith("{}")) key = key[2..];           // XAML's escape for a text that starts with a brace
                if (!L.Table.ContainsKey(key)) missing.Add(Path.GetFileName(file) + ": " + key);
            }
        Assert.True(seen > 900);
        Assert.Empty(missing);
    }

    [Fact]
    public void EveryPlainTextOfTheCodeIsTranslated()
    {
        var missing = new List<string>();
        int seen = 0;
        foreach (var file in Files("*.cs"))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), "L\\.[TX]\\(\"((?:[^\"\\\\]|\\\\.)*)\"(?=[,)])"))
            {
                seen++;
                var key = Regex.Unescape(m.Groups[1].Value);
                if (!L.Table.ContainsKey(key)) missing.Add(Path.GetFileName(file) + ": " + key);
            }
        Assert.True(seen > 700);
        Assert.Empty(missing);
    }

    [Fact]
    public void WhatTheEngineSaysIsTranslatedByItsShape() => InEnglish(() =>
    {
        Assert.Equal("Separating drums and bass… 2/4", L.Engine("Separando batería y bajo… 2/4"));
        Assert.Equal("Drums: 812 notes in Expert", L.Engine("Batería: 812 notas en Expert"));
        Assert.Equal("Song map: intro, verse 1, chorus 1", L.Engine("Mapa de la canción: intro, verso 1, coro 1"));
        Assert.Equal("Searching for “Ana - Uno” on YouTube…", L.Engine("Buscando «Ana - Uno» en YouTube…"));
        Assert.Equal("CUDA out of memory", L.Engine("CUDA out of memory"));
        Assert.Equal("Pitch detected", new VocalAiProgress("pitch", 100, "Tono detectado").Message);
    });

    [Fact]
    public void TheEnginesHintsStayInSpanishAndBothNamesAreUnderstood() => InEnglish(() =>
    {
        Assert.Equal("Eb3", VocalHints.NoteName(51));
        Assert.StartsWith("// rango: Mib3-Do4", VocalHints.Lines("Eb3-C4", null, null));
        Assert.Equal((43, 67), VocalHints.ParseRange("Barítono"));
        Assert.Equal((43, 67), VocalHints.ParseRange("Baritone"));
    });

    [Fact]
    public void TheHelpOfThePublicEditionLeavesMuScriptorOut()
    {
        if (!Edition.IsPublic) return;
        InEnglish(() => Assert.DoesNotContain("MuScriptor", Edition.Help(L.Table.Values.Single(v => v.StartsWith("Shortcuts — main window")))));
    }
}

[Collection("AppSettings")]
public class LanguageSettingTests
{
    [Fact]
    public void TheChoiceIsKeptWhenTheWindowsSaveTheirs()
    {
        var file = Path.Combine(Path.GetTempPath(), "mle-idioma-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            AppSettings.UseFile(file);
            Assert.Equal(L.Auto, AppSettings.Language);
            AppSettings.Language = "en";
            File.WriteAllText(file, JsonSerializer.Serialize(AppSettings.Merge(new() { ["Volume"] = 0.5 })));
            AppSettings.UseFile(file);
            Assert.Equal("en", AppSettings.Language);
            AppSettings.Language = null;
            Assert.Equal(L.Auto, AppSettings.Language);
        }
        finally { AppSettings.UseFile(null); File.Delete(file); }
    }
}
