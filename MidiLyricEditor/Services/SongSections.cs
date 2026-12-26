using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace MidiLyricEditor.Services;

/// <summary>One practice section of the song: where it starts and what it is called.</summary>
public sealed record SongSection(double StartMs, string Name)
{
    /// <summary>What the chart kind of the name is (verso / coro / solo…), for colouring and icons.</summary>
    public string Kind => SongSections.KindOf(Name);
}

/// <summary>
/// The practice sections of a chart: the <c>[section …]</c> markers of the EVENTS track, which YARG and
/// Clone Hero show as the song's parts (and which the player can jump between in practice mode).
///
/// Rock Band charts write them as <c>[prc_verse]</c> and some converters as <c>[section verse_1]</c>;
/// both are read, and what is written is always <c>[section Name]</c>, which every game understands.
/// </summary>
public static class SongSections
{
    public const string TrackName = "EVENTS";
    private static readonly Regex SectionText = new(@"^\[\s*(?:section|prc)[\s_]+(.+?)\s*\]$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Marker text → the name shown to the user (<c>[section verse_1]</c> → «verse 1»).</summary>
    public static string? NameFrom(string text)
    {
        var m = SectionText.Match(text.Trim());
        if (!m.Success) return null;
        var name = m.Groups[1].Value.Replace('_', ' ').Trim();
        return name.Length == 0 ? null : name;
    }

    /// <summary>A name that survives a round trip through the marker: no brackets, no newlines.</summary>
    public static string Clean(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name.Trim())
            if (c is not ('[' or ']' or '\r' or '\n' or '\t')) sb.Append(c);
        var text = sb.ToString().Trim();
        return text.Length > 64 ? text[..64].Trim() : text;
    }

    public static string KindOf(string name)
    {
        var n = name.Trim().ToLowerInvariant();
        if (n.StartsWith("intro")) return "intro";
        if (n.StartsWith("outro") || n.StartsWith("final")) return "outro";
        if (n.StartsWith("pre") && (n.Contains("coro") || n.Contains("chorus"))) return "prechorus";
        if (n.StartsWith("coro") || n.Contains("chorus")) return "chorus";
        if (n.StartsWith("verso") || n.Contains("verse")) return "verse";
        if (n.Contains("solo")) return "solo";
        if (n.StartsWith("puente") || n.Contains("bridge") || n.Contains("break")) return "bridge";
        return "part";
    }

    private static TrackChunk? EventsTrack(MidiFile file) =>
        file.GetTrackChunks().FirstOrDefault(t => t.Events.OfType<SequenceTrackNameEvent>()
                                                  .Any(n => n.Text.Equals(TrackName, StringComparison.OrdinalIgnoreCase)))
        ?? file.GetTrackChunks().FirstOrDefault(t => t.Events.OfType<BaseTextEvent>()
                                                     .Any(e => e.Text.Contains("[end]") || NameFrom(e.Text) is not null));

    /// <summary>The sections the file already has, in time order.</summary>
    public static List<SongSection> Read(MidiFile file)
    {
        var outp = new List<SongSection>();
        var track = EventsTrack(file);
        if (track is null) return outp;
        var map = file.GetTempoMap();
        long abs = 0;
        foreach (var evt in track.Events)
        {
            abs += evt.DeltaTime;
            if (evt is BaseTextEvent text && NameFrom(text.Text) is { } name)
                outp.Add(new SongSection(MidiTime.TicksToMs(map, abs), name));
        }
        return outp.OrderBy(s => s.StartMs).ToList();
    }

    /// <summary>
    /// Replaces every section marker of the file with <paramref name="sections"/> (an empty list just
    /// removes them). Everything else in EVENTS — <c>[end]</c>, <c>[music_start]</c>, karaoke lyrics —
    /// is kept exactly where it was.
    /// </summary>
    public static int Write(MidiFile file, IReadOnlyList<SongSection> sections)
    {
        var track = EventsTrack(file);
        if (track is null)
        {
            track = new TrackChunk(new SequenceTrackNameEvent(TrackName));
            file.Chunks.Add(track);
        }
        var map = file.GetTempoMap();
        var kept = new List<(long Tick, MidiEvent Event, int Prio)>();
        long abs = 0;
        foreach (var evt in track.Events)
        {
            abs += evt.DeltaTime;
            if (evt is EndOfTrackEvent) continue;
            if (evt is BaseTextEvent text && NameFrom(text.Text) is not null) continue;   // rewritten below
            kept.Add((abs, evt, evt is SequenceTrackNameEvent ? -2 : 0));
        }
        int written = 0;
        foreach (var s in sections.OrderBy(s => s.StartMs))
        {
            var name = Clean(s.Name);
            if (name.Length == 0) continue;
            kept.Add((Math.Max(0, MidiTime.MsToTicks(map, Math.Max(0, s.StartMs))), new TextEvent($"[section {name}]"), -1));
            written++;
        }
        var sorted = kept.Select((x, i) => (x.Tick, x.Event, x.Prio, Index: i))
                         .OrderBy(x => x.Tick).ThenBy(x => x.Prio).ThenBy(x => x.Index).ToList();
        track.Events.Clear();
        long prev = 0;
        foreach (var (tick, evt, _, _) in sorted)
        {
            evt.DeltaTime = Math.Max(0, tick - prev);
            track.Events.Add(evt);
            prev = Math.Max(prev, tick);
        }
        return written;
    }

    /// <summary>«verso 1 (c. 9)» — what the lists and the piano roll show.</summary>
    public static string Label(SongSection s, TempoGrid? grid) =>
        grid is null ? s.Name : $"{s.Name} ({grid.Label(s.StartMs)})";
}
