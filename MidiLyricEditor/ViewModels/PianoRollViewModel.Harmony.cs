using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>Harmonies by music theory: steps of the scale in the key of the song (detected from V0).</summary>
public partial class PianoRollViewModel
{
    private ICommand? _harmonyThirdUpKey, _harmonyThirdDownKey, _harmonySixthDownKey, _harmonyFifthUpKey, _harmonyFourthDownKey,
                      _harmonyTrio, _degreeUp, _degreeDown;

    public ICommand HarmonyThirdUpKeyCommand => _harmonyThirdUpKey ??= new RelayCommand(() => HarmonizeInKey(+2));
    public ICommand HarmonyThirdDownKeyCommand => _harmonyThirdDownKey ??= new RelayCommand(() => HarmonizeInKey(-2));
    public ICommand HarmonySixthDownKeyCommand => _harmonySixthDownKey ??= new RelayCommand(() => HarmonizeInKey(-5));
    public ICommand HarmonyFifthUpKeyCommand => _harmonyFifthUpKey ??= new RelayCommand(() => HarmonizeInKey(+4));
    public ICommand HarmonyFourthDownKeyCommand => _harmonyFourthDownKey ??= new RelayCommand(() => HarmonizeInKey(-3));
    public ICommand HarmonyTrioCommand => _harmonyTrio ??= new RelayCommand(HarmonizeTrio);
    public ICommand DegreeUpCommand => _degreeUp ??= new RelayCommand(() => TransposeSelectedDegrees(+1), AnySelected);
    public ICommand DegreeDownCommand => _degreeDown ??= new RelayCommand(() => TransposeSelectedDegrees(-1), AnySelected);

    private List<TheoryNote> LeadTheory() =>
        Notes.Where(n => n.Voice == VoiceId.Main && !IsTalkyLyric(n.Lyric))
             .OrderBy(n => n.StartMs).Select(n => new TheoryNote(n.StartMs, n.DurationMs, n.Pitch)).ToList();

    private static bool IsTalkyLyric(string? l) => l is not null && (l.TrimEnd().EndsWith('#') || l.TrimEnd().EndsWith('^'));

    /// <summary>The key(s) of the song from V0 — with a key change, one span per key.</summary>
    public List<KeySpan> SongKeys()
    {
        var lead = LeadTheory();
        if (lead.Count == 0)
            lead = Notes.OrderBy(n => n.StartMs).Select(n => new TheoryNote(n.StartMs, n.DurationMs, n.Pitch)).ToList();
        return lead.Count == 0 ? [new(0, new MusicKey(0, false), 0)] : HarmonyTheory.DetectKeys(lead);
    }

    /// <summary>«Tonalidad: La menor» (and where it changes), for the Armonías menu.</summary>
    public string KeyInfo
    {
        get
        {
            if (!Notes.Any()) return L.T("Tonalidad: (sin notas)");
            var keys = SongKeys();
            return L.X("Tonalidad (de V0): {0}{1}", keys[0].Key.Name, string.Concat(keys.Skip(1).Select(k => L.F($" → {k.Key.Name} en {TimeSpan.FromMilliseconds(k.StartMs):m\\:ss}"))));
        }
    }

    /// <summary>
    /// Fills the voice being edited with V0 moved <paramref name="steps"/> steps of the scale (2 = a third
    /// up, −2 = a third down, −5 = a sixth down…): a major or minor third as the key asks. With V0 notes
    /// selected, only that stretch is replaced; otherwise the whole voice.
    /// </summary>
    public void HarmonizeInKey(int steps)
    {
        var target = EditVoice;
        if (target == VoiceId.Main) { SetAction(L.T("Elige primero la armonía que quieres rellenar (V1, V2 o V3).")); return; }
        var made = FillFromLead(target, steps, out var scope, out var keys);
        if (made < 0) return;
        BulkNotesChanged?.Invoke();
        SetAction(L.X("{0} = V0 a una {1} en {2}{3}: {4}{5}. Afínala con «Voz real» si tienes la pista.", VoiceConfig.GetShortLabel(target), IntervalName(steps), keys[0].Key.Name, keys.Count > 1 ? L.T(" (con cambio de tonalidad)") : "", Count(made), scope));
    }

    /// <summary>Three voices: V2 a third above V0 and V3 a third below, in the key (a full chord around the melody).</summary>
    public void HarmonizeTrio()
    {
        int a = FillFromLead(VoiceId.Harmony2, +2, out var scope, out var keys, pushUndo: true);
        if (a < 0) return;
        int b = FillFromLead(VoiceId.Harmony3, -2, out _, out _, pushUndo: false);
        BulkNotesChanged?.Invoke();
        SetAction(L.F($"Trío en {keys[0].Key.Name}: V2 a una 3.ª arriba ({Count(a)}), V3 a una 3.ª abajo ({Count(b)}){scope}."));
    }

    private int FillFromLead(VoiceId target, int steps, out string scope, out List<KeySpan> keys, bool pushUndo = true)
    {
        scope = "";
        keys = SongKeys();
        var lead = Notes.Where(n => n.Voice == VoiceId.Main).OrderBy(n => n.StartMs).ToList();
        var picked = lead.Where(n => n.IsSelected).ToList();
        bool partial = picked.Count > 0;
        var src = partial ? picked : lead;
        if (src.Count == 0) { SetAction(L.T("V0 no tiene notas de las que partir.")); return -1; }

        if (pushUndo) PushUndo();
        double from = src[0].StartMs, to = src.Max(n => n.EndMs);
        foreach (var old in Notes.Where(n => n.Voice == target && (!partial || (n.EndMs > from && n.StartMs < to))).ToList())
            Notes.Remove(old);
        var theory = src.Select(n => new TheoryNote(n.StartMs, n.DurationMs, n.Pitch)).ToList();
        var pitches = HarmonyTheory.Harmonize(theory, steps, keys);
        for (int i = 0; i < src.Count; i++)
        {
            var n = src[i];
            Notes.Add(new PianoRollNote
            {
                Voice = target,
                StartMs = n.StartMs,
                DurationMs = n.DurationMs,
                // a spoken syllable keeps its pitch: it has none to harmonise
                Pitch = IsTalkyLyric(n.Lyric) ? n.Pitch : pitches[i],
                Lyric = n.Lyric,
            });
        }
        if (partial) scope = L.F($" (solo lo seleccionado: {TimeSpan.FromMilliseconds(from):m\\:ss}–{TimeSpan.FromMilliseconds(to):m\\:ss})");
        return src.Count;
    }

    public static string IntervalName(int steps) => Math.Abs(steps) switch
    {
        0 => L.T("unísono"),
        1 => "2.ª", 2 => "3.ª", 3 => "4.ª", 4 => "5.ª", 5 => "6.ª", 6 => "7.ª", 7 => "8.ª",
        _ => $"{Math.Abs(steps) + 1}.ª",
    } + (steps > 0 ? L.T(" arriba") : steps < 0 ? L.T(" abajo") : "");

    /// <summary>
    /// Copies the selected notes (with their words) into another voice, replacing what that voice had in
    /// the same stretch — a phrase of V1 into V2 to harmonise it after, say. The copies stay selected.
    /// </summary>
    public void CopySelectedToVoice(VoiceId voice)
    {
        var sel = Notes.Where(n => n.IsSelected && n.Voice != voice).OrderBy(n => n.StartMs).ToList();
        if (sel.Count == 0) return;
        PushUndo();
        double from = sel[0].StartMs, to = sel.Max(n => n.EndMs);
        foreach (var old in Notes.Where(n => n.Voice == voice && n.EndMs > from && n.StartMs < to).ToList()) Notes.Remove(old);
        foreach (var n in Notes) n.IsSelected = false;
        foreach (var n in sel)
            Notes.Add(new PianoRollNote { Voice = voice, StartMs = n.StartMs, DurationMs = n.DurationMs, Pitch = n.Pitch, Lyric = n.Lyric, IsSelected = true });
        if (!_isDualVoice && voice != _activeVoice) { if (voice == VoiceId.Main) ActiveVoice = VoiceId.Main; else IsDualVoice = true; }
        BulkNotesChanged?.Invoke();
        RaiseSelectionCommands();
        SetAction(L.F($"{Count(sel.Count)} copiadas a {VoiceConfig.GetShortLabel(voice)} (siguen seleccionadas: Alt+↑/↓ para moverlas por grados)"));
    }

    /// <summary>Moves the selected notes one step of the scale (Alt+↑ / Alt+↓): they stay in the key.</summary>
    public void TransposeSelectedDegrees(int steps, bool pushUndo = true)
    {
        var sel = Notes.Where(n => n.IsSelected).ToList();
        if (sel.Count == 0) return;
        var keys = SongKeys();
        var moved = sel.Select(n => HarmonyTheory.ShiftByDegrees(n.Pitch, steps, HarmonyTheory.KeyAt(keys, n.StartMs))).ToList();
        if (moved.Any(p => p < 36 || p > 84)) { SetAction(L.T("No se puede: la voz solo llega de C2 a C6")); return; }
        if (pushUndo) PushUndo();
        for (int i = 0; i < sel.Count; i++) sel[i].Pitch = moved[i];
        SetAction(L.F($"{Count(sel.Count)} {(steps > 0 ? L.T("subidas") : L.T("bajadas"))} un grado en {HarmonyTheory.KeyAt(keys, sel[0].StartMs).Name}"));
    }
}
