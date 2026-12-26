using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Fits a list of syllables onto the notes of a phrase — the core of "translate the
/// lyrics": when the new language has more syllables the longest notes are split,
/// when it has fewer the shortest notes are merged into their neighbours, and the
/// syllables are then assigned one per note in time order.
/// </summary>
public static class LyricMapper
{
    public const double MinNoteMs = 60.0;

    /// <summary>
    /// Result of fitting syllables onto notes. <see cref="Notes"/> replaces the original
    /// phrase notes (same voice, sorted). Counts tell the UI what happened.
    /// </summary>
    public sealed record FitResult(List<VocalNote> Notes, int Split, int Merged);

    /// <summary>
    /// Returns a new list of notes carrying <paramref name="syllables"/>. The input notes are
    /// not mutated (callers replace them in the model inside one undo step).
    /// With zero notes and a time range, notes are created evenly inside the range.
    /// </summary>
    public static FitResult Fit(IReadOnlyList<VocalNote> phraseNotes, IReadOnlyList<string> syllables,
        VoiceId voice, double? rangeStartMs = null, double? rangeEndMs = null, TempoGrid? grid = null, int snapDivision = 16)
    {
        var notes = phraseNotes.OrderBy(n => n.StartMs).Select(n => n.Clone()).ToList();
        int split = 0, merged = 0;

        if (syllables.Count == 0)
        {
            foreach (var n in notes) n.Text = "";
            return new FitResult(notes, 0, 0);
        }

        // No notes yet: lay the syllables out evenly in the given range (new vocals).
        if (notes.Count == 0)
        {
            double s = rangeStartMs ?? 0, e = rangeEndMs ?? s + syllables.Count * 400.0;
            double slot = Math.Max(MinNoteMs, (e - s) / syllables.Count);
            for (int i = 0; i < syllables.Count; i++)
            {
                double ns = s + i * slot;
                double ne = ns + slot * 0.85;
                notes.Add(new VocalNote { Voice = voice, StartMs = ns, EndMs = ne, MidiPitch = 60, Text = syllables[i] });
            }
            return new FitResult(notes, 0, 0);
        }

        // Too few notes → split the longest ones until the counts match.
        while (notes.Count < syllables.Count)
        {
            int idx = -1; double best = -1;
            for (int i = 0; i < notes.Count; i++)
            {
                double d = notes[i].EndMs - notes[i].StartMs;
                if (d > best) { best = d; idx = i; }
            }
            if (idx < 0 || best < MinNoteMs * 2)
            {
                // Nothing left to split: append short notes after the last one.
                var last = notes[^1];
                double len = Math.Max(MinNoteMs, Math.Min(250, last.EndMs - last.StartMs));
                notes.Add(new VocalNote { Voice = voice, StartMs = last.EndMs, EndMs = last.EndMs + len, MidiPitch = last.MidiPitch });
                split++;
                continue;
            }
            var n = notes[idx];
            double mid = n.StartMs + (n.EndMs - n.StartMs) / 2.0;
            if (grid is not null)
            {
                double snapped = grid.Snap(mid, snapDivision);
                if (snapped - n.StartMs >= MinNoteMs && n.EndMs - snapped >= MinNoteMs) mid = snapped;
            }
            var second = n.Clone();
            second.SourceTick = -1; second.SourceEndTick = -1;
            second.SourceStartMs = double.NaN; second.SourceEndMs = double.NaN;
            second.StartMs = mid; second.EndMs = n.EndMs;
            n.EndMs = mid;
            notes.Insert(idx + 1, second);
            split++;
        }

        // Too many notes → merge the shortest into its previous neighbour (or next for the first).
        while (notes.Count > syllables.Count)
        {
            int idx = 0; double best = double.MaxValue;
            for (int i = 0; i < notes.Count; i++)
            {
                double d = notes[i].EndMs - notes[i].StartMs;
                if (d < best) { best = d; idx = i; }
            }
            if (idx > 0)
            {
                notes[idx - 1].EndMs = Math.Max(notes[idx - 1].EndMs, notes[idx].EndMs);
                notes.RemoveAt(idx);
            }
            else
            {
                notes[1].StartMs = notes[0].StartMs;
                notes[1].MidiPitch = notes[0].MidiPitch;
                notes.RemoveAt(0);
            }
            merged++;
        }

        for (int i = 0; i < notes.Count; i++) notes[i].Text = syllables[i];
        return new FitResult(notes, split, merged);
    }
}
