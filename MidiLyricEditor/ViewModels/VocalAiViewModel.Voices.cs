using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>A piece of a lyrics line as it will be sung: its colour is the voice, the background a second voice singing it too.</summary>
public sealed record VoiceRun(string Text, Brush Foreground, Brush Background, FontStyle Style, string Tip);

/// <summary>One line of the «who sings what» mirror next to the lyrics.</summary>
public sealed record VoiceLine(int SourceLine, string Who, Brush WhoBrush, IReadOnlyList<VoiceRun> Runs);

public sealed record VoiceLegendItem(string Label, Brush Brush);

/// <summary>The lyrics shown line by line in the colour of the voice that will sing each word, from the marks.</summary>
public sealed partial class VocalAiViewModel
{
    public ObservableCollection<VoiceLine> VoiceLines { get; } = [];
    public ObservableCollection<VoiceLegendItem> VoiceLegend { get; } = [];
    public bool HasVoiceLines => VoiceLines.Count > 0;
    public bool NoVoiceLines => VoiceLines.Count == 0;

    private bool _showVoices = true;
    public bool ShowVoices { get => _showVoices; set { _showVoices = value; OnPropertyChanged(); } }

    /// <summary>The lines carry «V1:» / «V2:» / «V1+V2:» (or the arrangement says so): two singers taking turns.</summary>
    private bool DuetLyrics(List<LyricLine> lines) =>
        _arrangement == VocalArrangement.DuetAlt
        || (_arrangement == VocalArrangement.Auto && lines.Any(l => l.Singer == 2));

    private static Brush B(VoiceId v, byte a = 255)
    {
        var c = VoiceConfig.GetColor(v);
        var b = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    private static readonly Brush[] Singers = [B(VoiceId.Harmony1), B(VoiceId.Harmony2), B(VoiceId.Main)];
    /// <summary>The colour of a line sung by A (1), B (2) or both (3).</summary>
    internal static Brush SingerColour(int singer) => Singers[Math.Clamp(singer, 1, 3) - 1];

    private static readonly Brush None = Brushes.Transparent;
    private static readonly Brush Grey = Freeze(new SolidColorBrush(Color.FromRgb(120, 118, 112)));

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    private void RebuildVoiceLines()
    {
        VoiceLines.Clear();
        VoiceLegend.Clear();
        if (_useChartTiming)
        {
            OnPropertyChanged(nameof(HasVoiceLines)); OnPropertyChanged(nameof(NoVoiceLines));
            return;
        }
        var lines = LyricsVoices.Parse(_lyricsText);
        bool duet = DuetLyrics(lines);
        var paren = duet ? VoiceId.Harmony2 : ParenTarget;
        var used = new HashSet<string>();

        var raw = _lyricsText.Replace("\r\n", "\n").Split('\n');
        foreach (var l in lines)
        {
            if (l.SourceLine < raw.Length && LyricsCheck.IsHeader(raw[l.SourceLine].Trim()))
            {
                // «[Coro]», «[Verse 1: Ana]»: not lyrics — «Arreglar letra» takes it away (and reads the singers)
                VoiceLines.Add(new(l.SourceLine, "", None,
                    [new(raw[l.SourceLine].Trim(), Grey, None, FontStyles.Italic, L.T("Encabezado: se cantaría como letra. «Arreglar letra» lo quita (y si nombra cantantes, hace el dueto)."))]));
                continue;
            }
            // who sings the plain words of this line
            VoiceId self = duet ? (l.Singer == 2 ? VoiceId.Harmony2 : l.Singer == 3 ? VoiceId.Harmony3 : VoiceId.Harmony1) : VoiceId.Main;
            VoiceId other = duet ? (self == VoiceId.Harmony2 ? VoiceId.Harmony1 : VoiceId.Harmony2) : VoiceId.Harmony2;
            string selfName = duet ? (self == VoiceId.Harmony1 ? "A (V1)" : self == VoiceId.Harmony2 ? "B (V2)" : "V3") : L.T("principal (V0)");
            string otherName = duet ? (other == VoiceId.Harmony1 ? "A (V1)" : "B (V2)") : "V2";

            var runs = new List<VoiceRun>();
            foreach (var group in Group(l.Words))
            {
                var text = string.Join(" ", group.Words);
                VoiceRun run = group.Part switch
                {
                    LyricPart.Backing when duet => new(text, B(other), None, FontStyles.Normal, L.F($"( ) lo canta {otherName}")),
                    LyricPart.Backing => new(text, B(paren), None, FontStyles.Normal, L.F($"( ) coros → {VoiceConfig.GetShortLabel(paren)}, nunca la principal")),
                    LyricPart.Both => new(text, B(self), B(other, 70), FontStyles.Normal, L.F($"[ ] a la vez: {selfName} y {otherName}, cada uno con su nota")),
                    LyricPart.Over => new(text, B(other), B(other, 35), FontStyles.Italic, L.F($"{{ }} {otherName} canta esto encima de {selfName}")),
                    LyricPart.Over3 => new(text, B(VoiceId.Harmony3), B(VoiceId.Harmony3, 35), FontStyles.Italic, L.T("{3: } la tercera voz (V3) encima")),
                    _ => new(text, B(self), None, FontStyles.Normal, L.F($"lo canta {selfName}")),
                };
                runs.Add(run);
                used.Add(group.Part switch
                {
                    LyricPart.Backing => duet ? "other" : "paren",
                    LyricPart.Both => "both",
                    LyricPart.Over => "over",
                    LyricPart.Over3 => "over3",
                    _ => duet ? (self == VoiceId.Harmony2 ? "B" : "A") : "lead",
                });
            }
            string who = !duet ? "" : l.BothLine ? "A+B" : self == VoiceId.Harmony2 ? "B" : self == VoiceId.Harmony3 ? "V3" : "A";
            Brush whoBrush = !duet ? None : l.BothLine ? B(VoiceId.Main) : B(self);
            VoiceLines.Add(new(l.SourceLine, who, whoBrush, runs));
        }

        if (duet)
        {
            VoiceLegend.Add(new("A = V1", B(VoiceId.Harmony1)));
            VoiceLegend.Add(new("B = V2", B(VoiceId.Harmony2)));
        }
        else
        {
            VoiceLegend.Add(new(L.T("principal (V0)"), B(VoiceId.Main)));
            if (used.Contains("paren")) VoiceLegend.Add(new(L.F($"( ) coros → {VoiceConfig.GetShortLabel(paren)}"), B(paren)));
        }
        if (used.Contains("both")) VoiceLegend.Add(new(L.T("[ ] los dos"), B(duet ? VoiceId.Harmony1 : VoiceId.Main)));
        if (used.Contains("over")) VoiceLegend.Add(new(L.T("{ } encima"), B(VoiceId.Harmony2)));
        if (used.Contains("over3")) VoiceLegend.Add(new("{3: } V3", B(VoiceId.Harmony3)));
        OnPropertyChanged(nameof(HasVoiceLines)); OnPropertyChanged(nameof(NoVoiceLines));
    }

    private static IEnumerable<(LyricPart Part, List<string> Words)> Group(IReadOnlyList<LyricWord> words)
    {
        (LyricPart Part, List<string> Words)? cur = null;
        foreach (var w in words)
        {
            if (cur is { } c && c.Part == w.Part) { c.Words.Add(w.Text); continue; }
            if (cur is { } done) yield return done;
            cur = (w.Part, new List<string> { w.Text });
        }
        if (cur is { } last) yield return last;
    }

    /// <summary>What applying the fixer did about the singers of a lyrics site: a duet when it found two.</summary>
    private void AfterWebSingers(LyricsFixResult r)
    {
        if (r.Singers.Count < 2) return;
        var a = r.Singers.First(s => s.Voice == 1).Name;
        var b = r.Singers.First(s => s.Voice == 2).Name;
        if (_arrangement is VocalArrangement.Auto or VocalArrangement.Solo or VocalArrangement.Coros)
            Arrangement = VocalArrangement.DuetAlt;
        AppendLog(L.X("Dueto según los encabezados de la letra: A (V1) = {0}, B (V2) = {1}{2}", a, b, r.Singers.Count > 2 ? L.F($"; {string.Join(", ", r.Singers.Skip(2).Select(s => s.Name))} sin voz propia (márcalo con {{3: }} si hace falta).") : "."));
    }
}
