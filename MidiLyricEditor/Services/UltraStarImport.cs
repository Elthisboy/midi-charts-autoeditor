using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>What to do with an UltraStar chart while turning it into vocal notes.</summary>
public sealed class UltraStarImportOptions
{
    public VoiceId Voice { get; set; } = VoiceId.Main;
    /// <summary>Duet singer to take (0 = every singer into the same voice).</summary>
    public int Player { get; set; }
    /// <summary>Milliseconds added to every note (the audio of the karaoke file is rarely the same rip).</summary>
    public double OffsetMs { get; set; }
    /// <summary>Semitones added to every note (karaoke charts are sometimes written an octave off).</summary>
    public int Transpose { get; set; }
    /// <summary>Move the whole chart by octaves until it fits the range the games score.</summary>
    public bool FitToRange { get; set; } = true;
    /// <summary>Freestyle and rap notes become spoken syllables ("#").</summary>
    public bool Spoken { get; set; } = true;
    /// <summary>Grow notes the game cannot score up to 90 ms, never past the next note.</summary>
    public bool GrowShort { get; set; } = true;
    /// <summary>Use the line breaks of the karaoke file as the phrases.</summary>
    public bool UseLines { get; set; } = true;
    /// <summary>Turn the golden notes into Star Power over the phrases that hold them.</summary>
    public bool GoldenAsOverdrive { get; set; }
}

/// <summary>The notes, phrases and Star Power an UltraStar file turns into, plus what happened.</summary>
public sealed class UltraStarImportResult
{
    public List<VocalNote> Notes { get; } = [];
    public List<VocalPhrase> Phrases { get; } = [];
    public List<VocalPhrase> Overdrive { get; } = [];
    public int Lines { get; set; }
    public int Continuations { get; set; }
    public int SpokenNotes { get; set; }
    public int GoldenLines { get; set; }
    public int ShortNotes { get; set; }
    public int Octaves { get; set; }

    public double FirstMs => Notes.Count == 0 ? 0 : Notes[0].StartMs;
    public double LastMs => Notes.Count == 0 ? 0 : Notes.Max(n => n.EndMs);
}

/// <summary>
/// Turns an UltraStar chart into vocal notes the way the games want them: one syllable per note
/// with "-" joining the pieces of a word, "+" where the karaoke file held a syllable over several
/// notes ("~"), "#" on the spoken ones, a phrase per lyric line and Star Power on the golden notes.
/// </summary>
public static class UltraStarImport
{
    /// <summary>Beats of zero length exist in the wild; give them something the editor can grab.</summary>
    private const double MinBeats = 0.25;

    /// <summary>
    /// A karaoke marks golden notes generously (they are just a scoring bonus there), while the
    /// games space Star Power out: one phrase every twenty-odd seconds. The ones in between are
    /// dropped instead of drowning the song in overdrive.
    /// </summary>
    private const double MinOverdriveGapMs = 20_000;

    /// <summary>
    /// What a whole karaoke file becomes: one voice for a normal song, and for a duet ("[MULTI]",
    /// two "P" singers) V0 with everything plus one harmony voice per singer, which is how YARG
    /// and Rock Band chart a duet.
    /// </summary>
    public static List<(UltraStarImportResult Result, VoiceId Voice)> BuildAll(UltraStarSong song, UltraStarImportOptions o)
    {
        if (!song.IsDuet)
            return [(Build(song, new UltraStarImportOptions
            {
                Voice = o.Voice, Player = 0, OffsetMs = o.OffsetMs, Transpose = o.Transpose, FitToRange = o.FitToRange,
                Spoken = o.Spoken, GrowShort = o.GrowShort, UseLines = o.UseLines, GoldenAsOverdrive = o.GoldenAsOverdrive,
            }), o.Voice)];

        var parts = new List<(UltraStarImportResult, VoiceId)>();
        var voices = new[] { VoiceId.Main, VoiceId.Harmony1, VoiceId.Harmony2, VoiceId.Harmony3 };
        // V0 = both singers together (the single-player chart), then one voice per singer
        var players = new List<int> { 0 };
        players.AddRange(song.Players.Take(3));
        for (int i = 0; i < players.Count && i < voices.Length; i++)
            parts.Add((Build(song, new UltraStarImportOptions
            {
                Voice = voices[i], Player = players[i], OffsetMs = o.OffsetMs, Transpose = o.Transpose,
                FitToRange = o.FitToRange, Spoken = o.Spoken, GrowShort = o.GrowShort, UseLines = o.UseLines,
                GoldenAsOverdrive = o.GoldenAsOverdrive && voices[i] == VoiceId.Main,
            }), voices[i]));
        return parts;
    }

    public static UltraStarImportResult Build(UltraStarSong song, UltraStarImportOptions o)
    {
        var result = new UltraStarImportResult();
        var lines = song.Lines.Where(l => o.Player == 0 || l.Player == o.Player).ToList();
        if (lines.Count == 0) return result;

        // ── notes, line by line (a line is what becomes a phrase) ─────
        var perLine = new List<List<VocalNote>>();
        foreach (var line in lines)
        {
            var made = new List<VocalNote>();
            var src = line.Notes;
            for (int i = 0; i < src.Count; i++)
            {
                var un = src[i];
                double start = song.BeatToMs(un.Beat) + o.OffsetMs;
                double end = song.BeatToMs(un.Beat + Math.Max(un.Length, MinBeats)) + o.OffsetMs;
                var note = new VocalNote
                {
                    StartMs = start,
                    EndMs = Math.Max(start + 10, end),
                    MidiPitch = un.Pitch + 60 + o.Transpose,
                    Voice = o.Voice,
                    Text = Syllable(src, i, o, result),
                };
                made.Add(note);
            }
            if (made.Count == 0) continue;
            perLine.Add(made);
            result.Notes.AddRange(made);
            if (line.HasGolden) result.GoldenLines++;
        }
        if (result.Notes.Count == 0) return result;
        result.Lines = perLine.Count;

        // Several singers in one voice (or a sloppy chart): notes never overlap in a voice.
        result.Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        for (int i = 0; i + 1 < result.Notes.Count; i++)
            if (result.Notes[i].EndMs > result.Notes[i + 1].StartMs)
                result.Notes[i].EndMs = Math.Max(result.Notes[i].StartMs + 10, result.Notes[i + 1].StartMs);

        // ── the whole chart into the range the games score ────────────
        if (o.FitToRange)
        {
            int low = result.Notes.Min(n => n.MidiPitch), high = result.Notes.Max(n => n.MidiPitch);
            int shift = 0;
            while (high + shift > MidiLyricService.VocalPitchMax && low + shift - 12 >= MidiLyricService.VocalPitchMin) shift -= 12;
            while (low + shift < MidiLyricService.VocalPitchMin && high + shift + 12 <= MidiLyricService.VocalPitchMax) shift += 12;
            if (shift != 0)
            {
                foreach (var n in result.Notes) n.MidiPitch += shift;
                result.Octaves = shift / 12;
            }
            // a chart wider than the range itself: the few notes left outside get pulled in
            foreach (var n in result.Notes)
                n.MidiPitch = Math.Clamp(n.MidiPitch, MidiLyricService.VocalPitchMin, MidiLyricService.VocalPitchMax);
        }
        else
            foreach (var n in result.Notes) n.MidiPitch = Math.Clamp(n.MidiPitch, 0, 127);

        // ── notes the game cannot score: grow them into the gap ───────
        result.ShortNotes = result.Notes.Count(n => n.DurationMs < VocalCheck.MinNoteMs);
        if (o.GrowShort)
        {
            for (int i = 0; i < result.Notes.Count; i++)
            {
                var n = result.Notes[i];
                if (n.DurationMs >= VocalCheck.MinNoteMs) continue;
                double room = i + 1 < result.Notes.Count ? result.Notes[i + 1].StartMs : n.StartMs + VocalCheck.MinNoteMs;
                n.EndMs = Math.Max(n.EndMs, Math.Min(n.StartMs + VocalCheck.MinNoteMs, room));
            }
        }

        // ── a held syllable that changes pitch slides, it does not jump ──
        VocalSlides.Ease(result.Notes);

        // ── one phrase per lyric line ─────────────────────────────────
        if (o.UseLines)
        {
            var built = new List<(VocalPhrase Phrase, double FirstNote)>();
            for (int i = 0; i < perLine.Count; i++)
            {
                var notes = perLine[i];
                double first = notes.Min(n => n.StartMs), last = notes.Max(n => n.EndMs);
                double end = last + VocalPhrase.PadMs;
                // never past the line break the karaoke file itself wrote
                double breakBeat = lines[i].BreakBeat;
                if (!double.IsNaN(breakBeat)) end = Math.Max(last, Math.Min(end, song.BeatToMs(breakBeat) + o.OffsetMs));
                built.Add((new VocalPhrase { Voice = o.Voice, StartMs = Math.Max(0, first - VocalPhrase.PadMs), EndMs = end }, first));
            }
            built.Sort((a, b) => a.Phrase.StartMs.CompareTo(b.Phrase.StartMs));

            // two lines that nearly touch: move the second phrase's start rather than cut a note off
            for (int i = 1; i < built.Count; i++)
            {
                var (prev, _) = built[i - 1];
                var (cur, firstNote) = built[i];
                if (prev.EndMs <= cur.StartMs) continue;
                if (prev.EndMs <= firstNote) cur.StartMs = prev.EndMs;
                else prev.EndMs = cur.StartMs;
            }
            result.Phrases.AddRange(built.Select(b => b.Phrase));
        }
        else
            result.Phrases.AddRange(VocalPhrase.Generate(result.Notes, o.Voice));

        // ── golden notes → Star Power over their phrases ──────────────
        if (o.GoldenAsOverdrive && o.Voice == VoiceId.Main && result.Phrases.Count > 0)
        {
            var spans = new List<VocalPhrase>();
            for (int i = 0; i < perLine.Count; i++)
            {
                if (!lines[i].HasGolden) continue;
                var p = result.Phrases.FirstOrDefault(q => q.StartMs <= perLine[i][0].StartMs && q.EndMs >= perLine[i][0].StartMs);
                if (p is null) continue;
                if (spans.Count > 0 && spans[^1].EndMs >= p.EndMs - 1) continue;              // two golden lines, one phrase
                if (spans.Count > 0 && Math.Abs(spans[^1].EndMs - p.StartMs) < 1) { spans[^1].EndMs = p.EndMs; continue; }   // the next line: same span
                if (spans.Count > 0 && p.StartMs - spans[^1].EndMs < MinOverdriveGapMs) continue;   // too soon after the last one
                spans.Add(new VocalPhrase { Voice = VoiceId.Main, Pitch = MidiLyricService.OverdrivePitch, StartMs = p.StartMs, EndMs = p.EndMs });
            }
            result.Overdrive.AddRange(spans);
        }
        return result;
    }

    /// <summary>
    /// The syllable of note <paramref name="i"/> in the syntax of the games: "+" for the pieces
    /// UltraStar writes as "~", "-" at the end of every piece of a word but the last, and "#" when
    /// the karaoke file says the note is spoken (freestyle or rap).
    /// </summary>
    private static string Syllable(List<UltraStarNote> line, int i, UltraStarImportOptions o, UltraStarImportResult result)
    {
        string core = Core(line[i].Text);
        if (IsHold(line[i].Text))
        {
            result.Continuations++;
            return "+";            // the karaoke file holds the same syllable over another note
        }

        // The next syllable with text decides whether this one ends the word.
        bool endsWord = true;
        for (int j = i + 1; j < line.Count; j++)
        {
            if (IsHold(line[j].Text)) continue;
            endsWord = StartsWord(line, j);
            break;
        }
        if (!endsWord && !core.EndsWith('-')) core += "-";
        if (o.Spoken && line[i].IsSpoken) { core += "#"; result.SpokenNotes++; }
        return core;
    }

    /// <summary>A note that only holds the previous syllable ("~", a lone comma, nothing at all).</summary>
    private static bool IsHold(string text) => !Core(text).Any(char.IsLetterOrDigit);

    /// <summary>A syllable starts a word when UltraStar wrote a space before it.</summary>
    private static bool StartsWord(List<UltraStarNote> line, int i)
        => i == 0 || line[i].Text.StartsWith(' ') || line[i].Text.StartsWith('\t')
           || (line[i - 1].Text.Length > 0 && char.IsWhiteSpace(line[i - 1].Text[^1]));

    /// <summary>The written syllable without the "~" of held notes and without the game's own marks.</summary>
    private static string Core(string text)
        => text.Replace("~", "").Replace("+", "").Replace("§", " ").Trim();
}
