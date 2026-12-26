namespace MidiLyricEditor.Models;

/// <summary>
/// A vocal phrase (MIDI note 105, or 106 for the second "tug of war" player).
/// The game only displays lyrics that lie inside a phrase, and scores per phrase.
/// Times are in milliseconds; source ticks let unedited phrases round-trip exactly.
/// </summary>
public class VocalPhrase
{
    public VoiceId Voice { get; set; } = VoiceId.Main;
    public double StartMs { get; set; }
    public double EndMs { get; set; }

    /// <summary>105 = normal phrase, 106 = player-2 phrase. New phrases are 105.</summary>
    public int Pitch { get; set; } = 105;

    /// <summary>Note-on velocity as found in the file (kept for exact round trips).</summary>
    public int Velocity { get; set; } = 100;

    public long SourceStartTick { get; set; } = -1;
    public long SourceEndTick { get; set; } = -1;
    public double SourceStartMs { get; set; } = double.NaN;
    public double SourceEndMs { get; set; } = double.NaN;

    public bool Contains(double ms) => ms >= StartMs && ms <= EndMs;

    public VocalPhrase Clone() => new()
    {
        Voice = Voice, StartMs = StartMs, EndMs = EndMs, Pitch = Pitch, Velocity = Velocity,
        SourceStartTick = SourceStartTick, SourceEndTick = SourceEndTick,
        SourceStartMs = SourceStartMs, SourceEndMs = SourceEndMs,
    };

    /// <summary>Gap between notes above which a new phrase starts when generating automatically.</summary>
    public const double AutoGapMs = 1500.0;
    public const double PadMs = 50.0;

    /// <summary>Builds phrases for one voice from its notes (gap-based).</summary>
    public static List<VocalPhrase> Generate(IEnumerable<VocalNote> voiceNotes, VoiceId voice)
    {
        var ordered = voiceNotes.OrderBy(n => n.StartMs).ToList();
        var result = new List<VocalPhrase>();
        if (ordered.Count == 0) return result;

        double start = ordered[0].StartMs, end = ordered[0].EndMs;
        for (int i = 1; i < ordered.Count; i++)
        {
            var n = ordered[i];
            if (n.StartMs - end > AutoGapMs)
            {
                result.Add(new VocalPhrase { Voice = voice, StartMs = Math.Max(0, start - PadMs), EndMs = end + PadMs });
                start = n.StartMs;
            }
            end = Math.Max(end, n.EndMs);
        }
        result.Add(new VocalPhrase { Voice = voice, StartMs = Math.Max(0, start - PadMs), EndMs = end + PadMs });
        return result;
    }

    /// <summary>
    /// Makes sure every note of the voice lies inside a phrase: extends the nearest phrase
    /// (never into a neighbouring phrase) when the note is close to it, otherwise creates a
    /// new phrase. Phrases that merely touch are left alone. Returns true if changed.
    /// </summary>
    public static bool EnsureCoverage(List<VocalPhrase> phrases, IEnumerable<VocalNote> voiceNotes, VoiceId voice)
    {
        bool changed = false;
        var mine = phrases.Where(p => p.Voice == voice).OrderBy(p => p.StartMs).ToList();

        foreach (var n in voiceNotes.OrderBy(n => n.StartMs))
        {
            if (mine.Any(p => n.StartMs >= p.StartMs - 1 && n.EndMs <= p.EndMs + 1)) continue;

            // Pick the phrase to grow: one that overlaps the note, else the nearest within AutoGapMs.
            var target = mine.FirstOrDefault(p => n.StartMs < p.EndMs && n.EndMs > p.StartMs)
                      ?? mine.Where(p => Math.Min(Math.Abs(p.StartMs - n.EndMs), Math.Abs(n.StartMs - p.EndMs)) <= AutoGapMs)
                             .MinBy(p => Math.Min(Math.Abs(p.StartMs - n.EndMs), Math.Abs(n.StartMs - p.EndMs)));

            if (target is null)
            {
                var p = new VocalPhrase { Voice = voice, StartMs = Math.Max(0, n.StartMs - PadMs), EndMs = n.EndMs + PadMs };
                // keep the new phrase clear of its neighbours
                var prev = mine.LastOrDefault(q => q.EndMs <= n.StartMs);
                var next = mine.FirstOrDefault(q => q.StartMs >= n.EndMs);
                if (prev is not null) p.StartMs = Math.Max(p.StartMs, prev.EndMs);
                if (next is not null) p.EndMs   = Math.Min(p.EndMs, next.StartMs);
                phrases.Add(p);
                mine.Add(p);
                mine.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
                changed = true;
                continue;
            }

            int i = mine.IndexOf(target);
            double lo = i > 0 ? mine[i - 1].EndMs : 0;
            double hi = i + 1 < mine.Count ? mine[i + 1].StartMs : double.MaxValue;
            double newStart = Math.Min(target.StartMs, Math.Max(lo, n.StartMs - PadMs));
            double newEnd   = Math.Max(target.EndMs, Math.Min(hi, n.EndMs + PadMs));
            // Must at least reach the note itself, even if that touches a neighbour.
            newStart = Math.Min(newStart, n.StartMs);
            newEnd   = Math.Max(newEnd, n.EndMs);
            if (newStart != target.StartMs || newEnd != target.EndMs)
            {
                target.StartMs = Math.Max(0, newStart);
                target.EndMs = newEnd;
                changed = true;
            }
        }

        // Merge only phrases that really overlap (touching phrases are normal in charts).
        var sorted = phrases.Where(p => p.Voice == voice).OrderBy(p => p.StartMs).ToList();
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].StartMs < sorted[i - 1].EndMs - 0.5)
            {
                sorted[i - 1].EndMs = Math.Max(sorted[i - 1].EndMs, sorted[i].EndMs);
                phrases.Remove(sorted[i]);
                sorted.RemoveAt(i);
                i--;
                changed = true;
            }
        }
        return changed;
    }
}
