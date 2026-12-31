using System.IO;
using System.Text.Json;

namespace MidiLyricEditor.Services.VocalAi;

/// <summary>
/// What the user chose in «Generar voz con IA» for one song, kept next to its generated files
/// (vocalai_options.json) so reopening the window starts where they left it.
/// </summary>
public sealed class VocalAiOptions
{
    public string Lang { get; set; } = "en";
    /// <summary>The user picked the language by hand: do not detect it from the lyrics again.</summary>
    public bool LangManual { get; set; }
    public string Arrangement { get; set; } = "auto";
    public int ParenVoice { get; set; }
    public bool CopyLeadToV1 { get; set; } = true;
    public bool SplitSingers { get; set; } = true;
    public bool UseChartTiming { get; set; } = true;
    public string Scope { get; set; } = "all";
    public bool GuideTones { get; set; } = true;
    /// <summary>Hints for the AI: the lead singer's range (a voice type or «Sol2-Do4»), V2 / V3 «arriba» / «abajo».</summary>
    public string HintRange { get; set; } = "";
    public string HintV2 { get; set; } = "";
    public string HintV3 { get; set; } = "";
    /// <summary>The A / B fixes of a duet (lyric line → singer), valid for the result written at <see cref="ResultTicks"/>.</summary>
    public Dictionary<string, int> Singers { get; set; } = [];
    /// <summary>The lines of the duet the user answered for, and whether A and B were exchanged (null: older version).</summary>
    public List<int> SingersConfirmed { get; set; } = [];
    public bool? SingersSwapped { get; set; }
    /// <summary>The split a karaoke or some lyrics with names left; empty without one.</summary>
    public Dictionary<string, int> SingersFromClues { get; set; } = [];
    public long ResultTicks { get; set; }

    public const string FileName = "vocalai_options.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static VocalAiOptions? Load(string? workDir)
    {
        if (workDir is null) return null;
        try
        {
            var path = Path.Combine(workDir, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<VocalAiOptions>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) { AppLog.Write("vocalai options: " + ex.Message); return null; }
    }

    public void Save(string? workDir)
    {
        if (workDir is null) return;
        try
        {
            Directory.CreateDirectory(workDir);
            File.WriteAllText(Path.Combine(workDir, FileName), JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) { AppLog.Write("vocalai options: " + ex.Message); }
    }

    public static VocalArrangement ParseArrangement(string? flag) => flag switch
    {
        "solo" => VocalArrangement.Solo, "coros" or "backing" => VocalArrangement.Coros, "duet-alt" => VocalArrangement.DuetAlt,
        "duet-harm" => VocalArrangement.DuetHarm, "trio" => VocalArrangement.Trio, _ => VocalArrangement.Auto,
    };
}
