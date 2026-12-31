using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// Vocal authoring features of the main window:
///   • phrases (generate / keep covered)
///   • the phrase-by-phrase lyric editor used to translate a song
///   • tap recording (hold a key on each syllable while the song plays)
/// </summary>
public partial class MainViewModel
{
    // ── Phrases ───────────────────────────────────────────────────────

    /// <summary>Phrases of one voice, sorted.</summary>
    public List<VocalPhrase> PhrasesOf(VoiceId voice) =>
        Phrases.Where(p => p.Voice == voice).OrderBy(p => p.StartMs).ToList();

    /// <summary>Notes of one voice, sorted.</summary>
    public List<VocalNote> NotesOf(VoiceId voice) =>
        Notes.Where(n => n.Voice == voice).OrderBy(n => n.StartMs).ToList();

    /// <summary>
    /// Before saving: every note of a voice whose notes were edited must sit inside a
    /// phrase, otherwise the game hides it. Untouched voices are left exactly as loaded.
    /// </summary>
    private void EnsurePhraseCoverage()
    {
        bool harmonyEdited = false;
        foreach (var voice in VoiceIds.All)
        {
            var notes = NotesOf(voice);
            if (notes.Count == 0) continue;
            bool edited = notes.Any(n => n.SourceTick < 0 || Math.Abs(n.StartMs - n.SourceStartMs) > 0.001
                                          || Math.Abs(n.EndMs - n.SourceEndMs) > 0.001);
            if (!edited) continue;
            if (voice != VoiceId.Main) harmonyEdited = true;
            if (VocalPhrase.EnsureCoverage(Phrases, notes, voice))
                OnPropertyChanged(nameof(Phrases));
        }
        if (harmonyEdited && EnsureHarmonyPhraseCoverage())
            OnPropertyChanged(nameof(Phrases));
    }

    /// <summary>
    /// YARG / Rock Band take the scoring phrases of HARM2 and HARM3 from HARM1 (their own phrase
    /// markers only decide which lyrics are shown), so a V2 / V3 note outside every V1 phrase
    /// never appears in the game. Grows or adds V1 phrases until they cover all harmony notes.
    /// </summary>
    public bool EnsureHarmonyPhraseCoverage()
    {
        var others = Notes.Where(n => n.Voice is VoiceId.Harmony2 or VoiceId.Harmony3).ToList();
        if (others.Count == 0) return false;
        return VocalPhrase.EnsureCoverage(Phrases, NotesOf(VoiceId.Harmony1).Concat(others), VoiceId.Harmony1);
    }

    /// <summary>Replaces the active voice's phrases with gap-based ones.</summary>
    public void RegeneratePhrases(VoiceId voice)
    {
        var notes = NotesOf(voice);
        if (notes.Count == 0) { Notify(L.T("Esta voz no tiene notas."), ToastKind.Info); return; }
        PushUndo(L.T("Regenerar frases"));
        Phrases.RemoveAll(p => p.Voice == voice);
        Phrases.AddRange(VocalPhrase.Generate(notes, voice));
        OnPropertyChanged(nameof(Phrases));
        NotifyNotesChanged();
        Notify(L.F($"{PhrasesOf(voice).Count} frases generadas para {VoiceConfig.GetShortLabel(voice)}."), ToastKind.Success);
    }

    // ── Phrase groups for the lyric editor ────────────────────────────

    /// <summary>A phrase as the lyric editor sees it: its notes and a time range.</summary>
    public sealed record PhraseGroup(int Index, VoiceId Voice, double StartMs, double EndMs, List<VocalNote> Notes, VocalPhrase? Phrase)
    {
        public string Text => Syllabifier.Join(Notes.Select(n => n.Text));
    }

    /// <summary>
    /// Groups the notes of a voice into phrases: by the file's phrase markers when the voice
    /// has them, otherwise by gaps between notes. Notes outside every marker are grouped by gap.
    /// </summary>
    public List<PhraseGroup> GetPhraseGroups(VoiceId voice)
    {
        var notes = NotesOf(voice);
        var phrases = PhrasesOf(voice);
        var groups = new List<PhraseGroup>();

        if (phrases.Count > 0)
        {
            var used = new HashSet<VocalNote>();
            foreach (var p in phrases)
            {
                var inside = notes.Where(n => !used.Contains(n) && n.StartMs >= p.StartMs - 1 && n.StartMs < p.EndMs + 1).ToList();
                foreach (var n in inside) used.Add(n);
                groups.Add(new PhraseGroup(0, voice, p.StartMs, p.EndMs, inside, p));
            }
            var stray = notes.Where(n => !used.Contains(n)).ToList();
            foreach (var g in VocalPhrase.Generate(stray, voice))
                groups.Add(new PhraseGroup(0, voice, g.StartMs, g.EndMs,
                    stray.Where(n => n.StartMs >= g.StartMs - 1 && n.StartMs <= g.EndMs + 1).ToList(), null));
        }
        else
        {
            foreach (var g in VocalPhrase.Generate(notes, voice))
                groups.Add(new PhraseGroup(0, voice, g.StartMs, g.EndMs,
                    notes.Where(n => n.StartMs >= g.StartMs - 1 && n.StartMs <= g.EndMs + 1).ToList(), null));
        }

        return groups.OrderBy(g => g.StartMs).Select((g, i) => g with { Index = i }).ToList();
    }

    /// <summary>
    /// Applies new text to one phrase: syllabifies it, fits the syllables onto the phrase's
    /// notes (splitting / merging as needed) and swaps the notes in the model.
    /// Returns a human-readable summary for the UI.
    /// </summary>
    public string ApplyPhraseText(PhraseGroup group, string text, bool autoSpanish)
        => ApplyPhraseText(group, text, autoSpanish ? SyllableLanguage.Spanish : SyllableLanguage.Manual);

    public string ApplyPhraseText(PhraseGroup group, string text, SyllableLanguage lang)
    {
        var syllables = Syllabifier.Split(text, lang);

        // The group may be stale (notes edited elsewhere since it was built): fall back to
        // whatever notes of the voice currently sit in the phrase's time range.
        var current = group.Notes.Where(Notes.Contains).ToList();
        if (current.Count != group.Notes.Count)
            current = NotesOf(group.Voice).Where(n => n.StartMs >= group.StartMs - 1 && n.StartMs < group.EndMs + 1).ToList();

        var fit = LyricMapper.Fit(current, syllables, group.Voice, group.StartMs, group.EndMs,
                                  BuildTempoGrid(), 16);

        PushUndo(L.T("Editar frase"));
        foreach (var n in current) Notes.Remove(n);
        Notes.AddRange(fit.Notes);
        Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        VocalPhrase.EnsureCoverage(Phrases, fit.Notes, group.Voice);
        OnPropertyChanged(nameof(Phrases));
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();

        var parts = new List<string> { L.F($"{syllables.Count} sílabas") };
        if (fit.Split > 0)  parts.Add(L.F($"{fit.Split} notas divididas"));
        if (fit.Merged > 0) parts.Add(L.F($"{fit.Merged} notas unidas"));
        return string.Join(" · ", parts);
    }

    /// <summary>Copies all notes of <paramref name="from"/> into <paramref name="to"/> (replacing).</summary>
    public void CopyVoice(VoiceId from, VoiceId to)
    {
        if (from == to) return;
        PushUndo(L.F($"Copiar {VoiceConfig.GetShortLabel(from)} → {VoiceConfig.GetShortLabel(to)}"));
        Notes.RemoveAll(n => n.Voice == to);
        Phrases.RemoveAll(p => p.Voice == to);
        Notes.AddRange(VoiceManager.DuplicateVoice(Notes, from, to));
        foreach (var p in PhrasesOf(from))
        {
            var c = p.Clone(); c.Voice = to; c.SourceStartTick = -1; c.SourceEndTick = -1;
            c.SourceStartMs = double.NaN; c.SourceEndMs = double.NaN;
            Phrases.Add(c);
        }
        Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        OnPropertyChanged(nameof(Phrases));
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();
        Notify(L.F($"{VoiceConfig.GetShortLabel(from)} copiada a {VoiceConfig.GetShortLabel(to)}."), ToastKind.Success);
    }

    /// <summary>
    /// Removes every note and phrase of a voice. A harmony also loses its HARM track when the
    /// file is saved (as long as it is still empty then — undo brings everything back).
    /// </summary>
    public void ClearVoice(VoiceId voice)
    {
        if (!Notes.Any(n => n.Voice == voice) && !Phrases.Any(p => p.Voice == voice)) return;
        PushUndo(L.F($"Eliminar {VoiceConfig.GetShortLabel(voice)}"));
        Notes.RemoveAll(n => n.Voice == voice);
        Phrases.RemoveAll(p => p.Voice == voice);
        if (voice != VoiceId.Main) _deletedVoices.Add(voice);
        OnPropertyChanged(nameof(Phrases));
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();
        Notify(voice == VoiceId.Main
            ? L.T("V0 vaciada (la pista PART VOCALS se conserva).")
            : L.F($"{VoiceConfig.GetShortLabel(voice)} eliminada: al guardar desaparece su pista {VoiceConfig.GetPrimaryTrackName(voice)} del archivo."), ToastKind.Info);
    }

    /// <summary>Harmonies deleted since the file was loaded: their tracks are dropped on save.</summary>
    private readonly HashSet<VoiceId> _deletedVoices = [];
    public IReadOnlySet<VoiceId> DeletedVoices => _deletedVoices;

    private double _stopAtMs = -1;

    /// <summary>Plays from just before <paramref name="startMs"/> and pauses after <paramref name="endMs"/>.</summary>
    public void PlayRange(double startMs, double endMs)
    {
        if (!_audio.IsLoaded) return;
        SeekToMs(Math.Max(0, startMs - 300));
        if (!_audio.IsPlaying) PlayPause();
        _stopAtMs = endMs + 250;   // set after PlayPause, which clears any previous range
    }

    /// <summary>Guide tones for notes that are not in the project yet (the AI window's preview); null = silent.</summary>
    public void SetGuideNotes(IEnumerable<SynthNote>? notes, float volume = 0.45f)
    {
        _audio.SetSynthNotes(notes ?? []);
        _audio.SynthVolume = notes is null ? 0f : volume;
    }

    /// <summary>Pauses the song if it is playing.</summary>
    public void PausePlayback()
    {
        _stopAtMs = -1;
        if (_audio.IsPlaying) PlayPause();
    }

    /// <summary>
    /// Replaces only the notes of <paramref name="voice"/> that start inside [<paramref name="startMs"/>,
    /// <paramref name="endMs"/>) with <paramref name="notes"/>; the rest of the voice stays as it is.
    /// The phrases are kept and grow to cover the new notes (the given ones are used when the voice has none).
    /// </summary>
    public void ImportVocalNotesInRange(IReadOnlyList<VocalNote> notes, IReadOnlyList<VocalPhrase>? phrases, VoiceId voice,
                                        double startMs, double endMs)
    {
        var inside = notes.Where(n => n.StartMs >= startMs && n.StartMs < endMs).ToList();
        bool removes = Notes.Any(n => n.Voice == voice && n.StartMs >= startMs && n.StartMs < endMs);
        if (inside.Count == 0 && !removes) return;
        PushUndo(L.F($"Importar voz {VoiceConfig.GetShortLabel(voice)} ({TimeSpan.FromMilliseconds(startMs):m\\:ss}–{TimeSpan.FromMilliseconds(endMs):m\\:ss})"));
        Notes.RemoveAll(n => n.Voice == voice && n.StartMs >= startMs && n.StartMs < endMs);
        // a kept note that ran into the span ends where the new part begins
        foreach (var n in Notes.Where(n => n.Voice == voice && n.StartMs < startMs && n.EndMs > startMs)) n.EndMs = Math.Max(n.StartMs + 20, startMs);
        if (inside.Count > 0)
        {
            double lastEnd = inside.Max(n => n.EndMs);
            var next = Notes.Where(n => n.Voice == voice && n.StartMs >= endMs).Select(n => n.StartMs).DefaultIfEmpty(double.MaxValue).Min();
            if (lastEnd > next) inside[^1].EndMs = Math.Max(inside[^1].StartMs + 20, next);
        }
        foreach (var n in inside) n.Voice = voice;
        Notes.AddRange(inside);
        Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        if (!Phrases.Any(p => p.Voice == voice))
        {
            var mine = phrases?.Where(p => p.EndMs > startMs && p.StartMs < endMs).ToList() ?? [];
            foreach (var p in mine) p.Voice = voice;
            if (mine.Count > 0) Phrases.AddRange(mine);
            else Phrases.AddRange(VocalPhrase.Generate(NotesOf(voice), voice));
        }
        VocalPhrase.EnsureCoverage(Phrases, NotesOf(voice), voice);
        OnPropertyChanged(nameof(Phrases));
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();
        if (voice != VoiceId.Main && !VoiceManager.IsHarmonyMode) VoiceManager.Mode = VoiceMode.Harmony;
        Notify(L.F($"{inside.Count} notas importadas en {VoiceConfig.GetShortLabel(voice)} entre {TimeSpan.FromMilliseconds(startMs):m\\:ss} y {TimeSpan.FromMilliseconds(endMs):m\\:ss}."), ToastKind.Success);
    }

    /// <summary>Called from the playback tick: pauses when a ranged playback reaches its end.</summary>
    private void CheckRangeStop(double currentMs)
    {
        if (_stopAtMs < 0 || currentMs < _stopAtMs) return;
        _stopAtMs = -1;
        if (_audio.IsPlaying) PlayPause();
    }

    // ── Tap recording ─────────────────────────────────────────────────

    private bool _isTapMode;
    private string _tapText = "";
    private List<string> _tapQueue = [];
    private int _tapIndex;
    private double _tapStartMs = -1;
    private VocalNote? _tapNote;

    public event Action? OpenPhraseEditorRequested;
    public ICommand OpenPhraseEditorCommand => _openPhraseEditorCommand ??= new RelayCommand(
        () => OpenPhraseEditorRequested?.Invoke(), () => _service.IsLoaded);
    private RelayCommand? _openPhraseEditorCommand;

    public ICommand ToggleTapModeCommand => _toggleTapModeCommand ??= new RelayCommand(() => IsTapMode = !IsTapMode);
    private RelayCommand? _toggleTapModeCommand;

    public ICommand RegeneratePhrasesCommand => _regeneratePhrasesCommand ??= new RelayCommand(
        () => RegeneratePhrases(EditVoice), () => _service.IsLoaded);
    private RelayCommand? _regeneratePhrasesCommand;

    // ── grid context menu: act on the selected syllables ──────────────

    /// <summary>Moves the selected notes to another voice (their phrases grow there; undo brings them back).</summary>
    public void MoveNotesToVoice(IReadOnlyList<VocalNote> notes, VoiceId voice)
    {
        var moving = notes.Where(n => n.Voice != voice && Notes.Contains(n)).ToList();
        if (moving.Count == 0) { Notify(L.F($"Las notas ya están en {VoiceConfig.GetShortLabel(voice)}."), ToastKind.Info); return; }
        PushUndo(L.F($"Mover {moving.Count} notas a {VoiceConfig.GetShortLabel(voice)}"));
        foreach (var n in moving) n.Voice = voice;
        AfterVoiceEdit(voice, L.F($"{moving.Count} notas movidas a {VoiceConfig.GetShortLabel(voice)}."));
    }

    /// <summary>Copies the selected notes into another voice (same times, text and pitch).</summary>
    public void CopyNotesToVoice(IReadOnlyList<VocalNote> notes, VoiceId voice)
    {
        var src = notes.Where(Notes.Contains).ToList();
        if (src.Count == 0) return;
        PushUndo(L.F($"Copiar {src.Count} notas a {VoiceConfig.GetShortLabel(voice)}"));
        var existing = NotesOf(voice);
        int added = 0;
        foreach (var n in src)
        {
            // a note of that voice at the same instant is replaced
            foreach (var dup in existing.Where(e => Math.Abs(e.StartMs - n.StartMs) < 1).ToList()) { Notes.Remove(dup); existing.Remove(dup); }
            var c = n.Clone();
            c.Voice = voice; c.SourceTick = -1; c.SourceEndTick = -1; c.SourceStartMs = double.NaN; c.SourceEndMs = double.NaN;
            Notes.Add(c); added++;
        }
        Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        AfterVoiceEdit(voice, L.F($"{added} notas copiadas a {VoiceConfig.GetShortLabel(voice)}."));
    }

    /// <summary>Deletes several notes at once.</summary>
    public void RemoveNotes(IReadOnlyList<VocalNote> notes)
    {
        var doomed = notes.Where(Notes.Contains).ToList();
        if (doomed.Count == 0) return;
        PushUndo(L.F($"Eliminar {doomed.Count} notas"));
        foreach (var n in doomed) Notes.Remove(n);
        OnPropertyChanged(nameof(Phrases));
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();
        Notify(L.F($"{doomed.Count} notas eliminadas."), ToastKind.Info);
    }

    private void AfterVoiceEdit(VoiceId voice, string message)
    {
        VocalPhrase.EnsureCoverage(Phrases, NotesOf(voice), voice);
        if (voice != VoiceId.Main) EnsureHarmonyPhraseCoverage();
        OnPropertyChanged(nameof(Phrases));
        RebuildEvents();
        NotifyNotesChanged();
        RefreshVoiceCommands();
        if (voice != VoiceId.Main && !VoiceManager.IsHarmonyMode) VoiceManager.Mode = VoiceMode.Harmony;
        Notify(message, ToastKind.Success);
    }

    /// <summary>Menu action: make V1's phrases cover every V2 / V3 note (what the game needs to show them).</summary>
    /// <summary>«Revisar las voces»: opened by the host.</summary>
    public event Action? VocalCheckRequested;

    public ICommand VocalCheckCommand => _vocalCheckCommand ??= new RelayCommand(
        () => VocalCheckRequested?.Invoke(), () => _service.IsLoaded);
    private RelayCommand? _vocalCheckCommand;

    /// <summary>
    /// Applies every fix the vocal check can make on its own, in one undo step: notes the game cannot
    /// score get longer, overlapping notes are cut, loose notes end up inside a phrase, empty phrases
    /// go away and V1's phrases grow to cover V2 / V3. Returns what it did, in Spanish.
    /// </summary>
    public string FixVocalIssues()
    {
        PushUndo(L.T("Arreglar la revisión de voces"));
        int grown = 0, cut = 0, emptyGone = 0;
        bool coverage = false;
        foreach (var voice in new[] { VoiceId.Main, VoiceId.Harmony1, VoiceId.Harmony2, VoiceId.Harmony3 })
        {
            var mine = Notes.Where(n => n.Voice == voice).OrderBy(n => n.StartMs).ToList();
            for (int i = 1; i < mine.Count; i++)
                if (mine[i].StartMs < mine[i - 1].EndMs - 1)
                {
                    mine[i - 1].EndMs = Math.Max(mine[i - 1].StartMs + 30, mine[i].StartMs);
                    cut++;
                }
            for (int i = 0; i < mine.Count; i++)
            {
                var n = mine[i];
                if (n.EndMs - n.StartMs >= VocalCheck.MinNoteMs) continue;
                double limit = i + 1 < mine.Count ? mine[i + 1].StartMs : n.StartMs + VocalCheck.MinNoteMs;
                double end = Math.Min(n.StartMs + VocalCheck.MinNoteMs, limit);
                if (end > n.EndMs + 0.5) { n.EndMs = end; grown++; }
            }
            if (mine.Count > 0 && VocalPhrase.EnsureCoverage(Phrases, mine, voice)) coverage = true;
            emptyGone += Phrases.RemoveAll(p => p.Voice == voice &&
                !Notes.Any(n => n.Voice == voice && n.StartMs >= p.StartMs - 1 && n.StartMs <= p.EndMs + 1));
        }
        bool harmony = EnsureHarmonyPhraseCoverage();

        if (grown == 0 && cut == 0 && emptyGone == 0 && !coverage && !harmony)
        {
            DiscardUndoIfUnchanged();
            return L.T("No había nada que arreglar automáticamente.");
        }
        OnPropertyChanged(nameof(Phrases));
        RebuildEvents();
        NotifyNotesChanged();
        var parts = new List<string>();
        if (grown > 0) parts.Add(L.F($"{grown} nota{(grown == 1 ? "" : "s")} alargada{(grown == 1 ? "" : "s")} a {VocalCheck.MinNoteMs:0} ms"));
        if (cut > 0) parts.Add(L.F($"{cut} solape{(cut == 1 ? "" : "s")} cortado{(cut == 1 ? "" : "s")}"));
        if (coverage) parts.Add(L.T("notas sueltas metidas en una frase"));
        if (emptyGone > 0) parts.Add(L.F($"{emptyGone} frase{(emptyGone == 1 ? "" : "s")} vacía{(emptyGone == 1 ? "" : "s")} borrada{(emptyGone == 1 ? "" : "s")}"));
        if (harmony) parts.Add(L.T("frases de V1 ajustadas para V2 y V3"));
        var msg = L.X("Arreglado: {0}. Ctrl+Z lo deshace.", string.Join(" · ", parts));
        Notify(msg, ToastKind.Success);
        return msg;
    }

    public ICommand FixHarmonyPhrasesCommand => _fixHarmonyPhrasesCommand ??= new RelayCommand(() =>
    {
        int before = PhrasesOf(VoiceId.Harmony1).Count;
        PushUndo(L.T("Frases de V1 para las armonías"));
        if (!EnsureHarmonyPhraseCoverage())
        {
            DiscardUndoIfUnchanged();
            Notify(L.T("Las frases de V1 ya cubren todas las notas de V2 y V3."), ToastKind.Info);
            return;
        }
        OnPropertyChanged(nameof(Phrases));
        RebuildEvents();
        NotifyNotesChanged();
        Notify(L.F($"Frases de V1 ajustadas ({before} → {PhrasesOf(VoiceId.Harmony1).Count}): ahora el juego mostrará las notas de V2 y V3."), ToastKind.Success);
    }, () => _service.IsLoaded);
    private RelayCommand? _fixHarmonyPhrasesCommand;

    /// <summary>When on, holding T while the song plays creates a note per press.</summary>
    public bool IsTapMode
    {
        get => _isTapMode;
        set
        {
            _isTapMode = value;
            OnPropertyChanged();
            if (value) StatusText = L.T("Grabación: mantén pulsada T en cada sílaba mientras suena la canción (Espacio = reproducir).");
        }
    }

    /// <summary>Lyrics to assign to the taps, in order (syllabified automatically).</summary>
    public string TapText
    {
        get => _tapText;
        set
        {
            _tapText = value ?? "";
            _tapQueue = Syllabifier.Split(_tapText, autoSpanish: true);
            _tapIndex = 0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TapNextLabel));
            OnPropertyChanged(nameof(TapProgressLabel));
        }
    }

    public string TapNextLabel =>
        _tapQueue.Count == 0 ? L.T("(sin letra: las notas se crean vacías)")
        : _tapIndex < _tapQueue.Count ? string.Join(" ", _tapQueue.Skip(_tapIndex).Take(6)) + (_tapQueue.Count - _tapIndex > 6 ? " …" : "")
        : L.T("(letra completa)");

    public string TapProgressLabel => _tapQueue.Count == 0 ? "" : $"{Math.Min(_tapIndex, _tapQueue.Count)}/{_tapQueue.Count}";

    /// <summary>Restart the syllable queue from the beginning.</summary>
    public void ResetTapQueue()
    {
        _tapIndex = 0;
        OnPropertyChanged(nameof(TapNextLabel));
        OnPropertyChanged(nameof(TapProgressLabel));
    }

    /// <summary>Key down: start a note at the current audio time.</summary>
    public void BeginTap()
    {
        if (!_audio.IsLoaded || _tapNote is not null) return;
        double ms = _audio.CurrentTime.TotalMilliseconds;
        var voice = EditVoice;
        var prev = Notes.Where(n => n.Voice == voice && n.StartMs <= ms).MaxBy(n => n.StartMs);

        PushUndo(L.T("Grabar nota"));
        _tapStartMs = ms;
        _tapNote = new VocalNote
        {
            Voice = voice, StartMs = ms, EndMs = ms + 80,
            MidiPitch = prev?.MidiPitch ?? 60,
            Text = _tapIndex < _tapQueue.Count ? _tapQueue[_tapIndex] : "",
        };
        if (_tapIndex < _tapQueue.Count) _tapIndex++;

        // Don't overlap the previous note of this voice
        if (prev is not null && prev.EndMs > ms) prev.EndMs = Math.Max(prev.StartMs + LyricMapper.MinNoteMs, ms - 10);

        Notes.Add(_tapNote);
        Notes.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        RebuildEvents();
        SelectedEvent = Events.FirstOrDefault(e => ReferenceEquals(e.Note, _tapNote));
        NotifyNotesChanged();
        OnPropertyChanged(nameof(TapNextLabel));
        OnPropertyChanged(nameof(TapProgressLabel));
    }

    /// <summary>Key up: finish the note at the current audio time.</summary>
    public void EndTap()
    {
        if (_tapNote is null) return;
        double ms = _audio.CurrentTime.TotalMilliseconds;
        _tapNote.EndMs = Math.Max(_tapNote.StartMs + LyricMapper.MinNoteMs, ms);
        var next = Notes.Where(n => n.Voice == _tapNote.Voice && n.StartMs > _tapNote.StartMs).MinBy(n => n.StartMs);
        if (next is not null && _tapNote.EndMs > next.StartMs) _tapNote.EndMs = Math.Max(_tapNote.StartMs + LyricMapper.MinNoteMs, next.StartMs - 10);
        _tapNote = null;
        Events.FirstOrDefault(e => ReferenceEquals(e.Note, SelectedEvent?.Note))?.RefreshAll();
        NotifyNotesChanged();
    }
}
