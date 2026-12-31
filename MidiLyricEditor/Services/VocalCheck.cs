using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

public enum CheckLevel { Error, Warning, Info }

/// <summary>One thing the game will not like, with where it is and whether the app can fix it alone.</summary>
public sealed class CheckIssue
{
    public CheckLevel Level { get; init; }
    /// <summary>Family of the problem, so the same fix can be applied to all of them at once.</summary>
    public string Kind { get; init; } = "";
    public string Message { get; init; } = "";
    public double AtMs { get; init; }
    public VoiceId Voice { get; init; } = VoiceId.Main;
    public bool CanFix { get; init; }

    public string Icon => Level switch { CheckLevel.Error => "⛔", CheckLevel.Warning => "⚠", _ => "ℹ" };
    public string TimeLabel => MidiLyricService.FormatMs(AtMs);
    public string VoiceLabel => VoiceConfig.GetShortLabel(Voice);
    public string FixLabel => CanFix ? L.T("se puede arreglar solo") : "";
}

/// <summary>
/// Reads a vocal chart the way YARG does and lists what would go wrong in game: notes the game
/// cannot score, lyrics it will not show, harmonies outside the HARM1 phrases… Everything here is
/// a rule of the games (YARG / Rock Band), not a matter of taste.
/// </summary>
public static class VocalCheck
{
    /// <summary>Under this length the game barely gives the note any scoring window.</summary>
    public const double MinNoteMs = 90;
    /// <summary>A phrase this long leaves the singer without a breath and the player without a score.</summary>
    public const double LongPhraseMs = 25_000;
    /// <summary>Most issues to report per rule, so a broken chart does not print ten thousand lines.</summary>
    private const int PerRuleCap = 40;

    public static List<CheckIssue> Run(IReadOnlyList<VocalNote> notes,
                                       IReadOnlyList<VocalPhrase> phrases,
                                       IReadOnlyList<VocalPhrase> overdrive)
    {
        var issues = new List<CheckIssue>();
        var voices = new[] { VoiceId.Main, VoiceId.Harmony1, VoiceId.Harmony2, VoiceId.Harmony3 };

        foreach (var voice in voices)
        {
            var mine = notes.Where(n => n.Voice == voice).OrderBy(n => n.StartMs).ToList();
            var myPhrases = phrases.Where(p => p.Voice == voice).OrderBy(p => p.StartMs).ToList();
            if (mine.Count == 0 && myPhrases.Count == 0) continue;

            // 1. notes the game cannot really score
            int shortCount = 0;
            foreach (var n in mine.Where(n => n.EndMs - n.StartMs < MinNoteMs))
            {
                if (++shortCount > PerRuleCap) break;
                issues.Add(new CheckIssue
                {
                    Level = CheckLevel.Warning, Kind = "short", Voice = voice, AtMs = n.StartMs, CanFix = true,
                    Message = L.F($"Nota de {n.EndMs - n.StartMs:0} ms («{Text(n)}»): el juego casi no la puede puntuar (mínimo cómodo: {MinNoteMs:0} ms)."),
                });
            }

            // 2. notes on top of each other in the same voice
            int overlaps = 0;
            for (int i = 1; i < mine.Count; i++)
            {
                if (mine[i].StartMs >= mine[i - 1].EndMs - 1) continue;
                if (++overlaps > PerRuleCap) break;
                issues.Add(new CheckIssue
                {
                    Level = CheckLevel.Error, Kind = "overlap", Voice = voice, AtMs = mine[i].StartMs, CanFix = true,
                    Message = L.F($"«{Text(mine[i - 1])}» y «{Text(mine[i])}» se solapan: una voz no puede cantar dos notas a la vez."),
                });
            }

            // 3. notes outside every phrase: the game does not show them
            int outside = 0;
            foreach (var n in mine)
            {
                if (myPhrases.Any(p => n.StartMs >= p.StartMs - 1 && n.StartMs <= p.EndMs + 1)) continue;
                if (++outside > PerRuleCap) break;
                issues.Add(new CheckIssue
                {
                    Level = CheckLevel.Error, Kind = "outside", Voice = voice, AtMs = n.StartMs, CanFix = true,
                    Message = L.F($"«{Text(n)}» está fuera de toda frase: el juego no la muestra ni la puntúa."),
                });
            }

            // 4. pitches the vocal staff cannot draw
            int range = 0;
            foreach (var n in mine.Where(n => n.MidiPitch is < 36 or > 84 && n.MidiPitch != 0))
            {
                if (++range > PerRuleCap) break;
                issues.Add(new CheckIssue
                {
                    Level = CheckLevel.Error, Kind = "range", Voice = voice, AtMs = n.StartMs, CanFix = false,
                    Message = L.F($"«{Text(n)}» está en {PitchName(n.MidiPitch)}, fuera del rango cantable (C2–C6)."),
                });
            }

            // 4b. an octave inside a syllable, or up and back within a few notes: nearly always the wrong octave
            int octaves = 0;
            foreach (var (at, text, slide) in OctaveJumps(mine))
            {
                if (++octaves > PerRuleCap) break;
                issues.Add(new CheckIssue
                {
                    Level = CheckLevel.Warning, Kind = "octave", Voice = voice, AtMs = at, CanFix = false,
                    Message = slide
                        ? L.F($"«{text}» salta una octava dentro de la sílaba: en el juego sale una rampa enorme. Casi siempre una de las dos notas está en la octava equivocada (súbela o bájala 12 semitonos).")
                        : L.F($"«{text}» sube una octava y vuelve a bajar enseguida: escucha si de verdad se canta así o si está una octava arriba."),
                });
            }

            // 5. lyrics: a note with no text that is not a continuation shows up empty in game
            int empty = 0;
            foreach (var n in mine.Where(n => string.IsNullOrWhiteSpace(n.Text)))
            {
                if (++empty > PerRuleCap) break;
                issues.Add(new CheckIssue
                {
                    Level = CheckLevel.Warning, Kind = "nolyric", Voice = voice, AtMs = n.StartMs, CanFix = false,
                    Message = L.T("Nota sin letra: en el juego saldrá vacía. Escríbele la sílaba o márcala como «+» (ligado)."),
                });
            }

            // 6. empty phrases and marathon phrases
            foreach (var p in myPhrases)
            {
                bool any = mine.Any(n => n.StartMs >= p.StartMs - 1 && n.StartMs <= p.EndMs + 1);
                if (!any)
                    issues.Add(new CheckIssue
                    {
                        Level = CheckLevel.Warning, Kind = "emptyphrase", Voice = voice, AtMs = p.StartMs, CanFix = true,
                        Message = L.T("Frase sin ninguna nota dentro: en el juego aparece un hueco que no se puede cantar."),
                    });
                else if (p.EndMs - p.StartMs > LongPhraseMs)
                    issues.Add(new CheckIssue
                    {
                        Level = CheckLevel.Info, Kind = "longphrase", Voice = voice, AtMs = p.StartMs, CanFix = false,
                        Message = L.F($"Frase de {(p.EndMs - p.StartMs) / 1000:0} s: conviene partirla donde el cantante respira (Shift+F)."),
                    });
            }

            // 7. phrases that overlap each other
            for (int i = 1; i < myPhrases.Count; i++)
                if (myPhrases[i].StartMs < myPhrases[i - 1].EndMs - 1)
                    issues.Add(new CheckIssue
                    {
                        Level = CheckLevel.Warning, Kind = "phraseoverlap", Voice = voice, AtMs = myPhrases[i].StartMs, CanFix = false,
                        Message = L.T("Dos frases se solapan: el juego se queda con una y la puntuación se descuadra."),
                    });
        }

        // 8. harmonies: HARM1 must exist and its phrases must cover HARM2 / HARM3
        var h1 = notes.Where(n => n.Voice == VoiceId.Harmony1).ToList();
        var harmNotes = notes.Where(n => n.Voice is VoiceId.Harmony2 or VoiceId.Harmony3).OrderBy(n => n.StartMs).ToList();
        var h1Phrases = phrases.Where(p => p.Voice == VoiceId.Harmony1).OrderBy(p => p.StartMs).ToList();
        if (harmNotes.Count > 0 && h1.Count == 0)
            issues.Add(new CheckIssue
            {
                Level = CheckLevel.Error, Kind = "noharm1", Voice = VoiceId.Harmony1, AtMs = harmNotes[0].StartMs, CanFix = false,
                Message = L.T("Hay notas en V2 / V3 pero V1 está vacía: el juego necesita HARM1 para mostrar las demás armonías (Voces → Duplicar V0 → V1)."),
            });
        else
        {
            int uncovered = 0;
            foreach (var n in harmNotes)
            {
                if (h1Phrases.Any(p => n.StartMs >= p.StartMs - 1 && n.StartMs <= p.EndMs + 1)) continue;
                if (++uncovered > PerRuleCap) break;
                issues.Add(new CheckIssue
                {
                    Level = CheckLevel.Error, Kind = "harmphrase", Voice = n.Voice, AtMs = n.StartMs, CanFix = true,
                    Message = L.F($"«{Text(n)}» cae fuera de las frases de V1: YARG puntúa V2 y V3 dentro de las frases de HARM1, así que no se verá."),
                });
            }
        }

        // 9. star power on the vocals must match whole phrases
        var mainPhrases = phrases.Where(p => p.Voice == VoiceId.Main).ToList();
        foreach (var od in overdrive)
        {
            bool matches = mainPhrases.Any(p => Math.Abs(p.StartMs - od.StartMs) < 60 && Math.Abs(p.EndMs - od.EndMs) < 60);
            if (!matches)
                issues.Add(new CheckIssue
                {
                    Level = CheckLevel.Warning, Kind = "overdrive", Voice = VoiceId.Main, AtMs = od.StartMs, CanFix = false,
                    Message = L.T("Un tramo de Star Power no coincide con una frase entera: en vocales el Star Power va por frases (Editores → Star Power automático)."),
                });
        }

        return issues.OrderBy(i => i.AtMs).ThenBy(i => i.Level).ToList();
    }

    /// <summary>Notes this close (ms) follow each other.</summary>
    private const double NearMs = 600;
    /// <summary>An octave, with a semitone of margin: «59 → 72» is one too.</summary>
    private static bool IsOctave(int semitones) => Math.Abs(semitones) is >= 11 and <= 13;

    /// <summary>
    /// The octave jumps an official chart hardly ever has (of 2651: a slide of an octave in 106, up and back within
    /// four notes in 59), in time order. The notes must be of one voice and sorted.
    /// </summary>
    internal static IEnumerable<(double AtMs, string Text, bool Slide)> OctaveJumps(IReadOnlyList<VocalNote> notes)
    {
        bool Follows(int i) => i > 0 && i < notes.Count && notes[i].StartMs - notes[i - 1].EndMs < NearMs
                               && notes[i].MidiPitch > 0 && notes[i - 1].MidiPitch > 0;
        for (int i = 1; i < notes.Count; i++)
        {
            int step = notes[i].MidiPitch - notes[i - 1].MidiPitch;
            if (!Follows(i) || !IsOctave(step)) continue;
            if (VocalSlides.IsSlide(notes[i].Text))
            {
                int s = i - 1;
                while (s > 0 && VocalSlides.IsSlide(notes[s].Text)) s--;
                yield return (notes[s].StartMs, Text(notes[s]), true);
                continue;
            }
            if (step < 0) continue;
            for (int j = i + 1; j <= i + 4 && Follows(j); j++)
            {
                int back = notes[j].MidiPitch - notes[j - 1].MidiPitch;
                if (back > 0 || !IsOctave(back)) continue;
                if (!VocalSlides.IsSlide(notes[j].Text)) yield return (notes[i].StartMs, Text(notes[i]), false);
                break;
            }
        }
    }

    private static string Text(VocalNote n) => string.IsNullOrWhiteSpace(n.Text) ? L.T("sin letra") : n.Text.Trim();

    private static string PitchName(int midi)
    {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        return names[((midi % 12) + 12) % 12] + (midi / 12 - 1);
    }
}
