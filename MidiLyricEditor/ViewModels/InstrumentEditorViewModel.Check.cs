using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// «Revisar el chart» and «Hard / Medium / Easy desde Expert»: they live in the instrument editor
/// because that is where the undo history of the instruments is, so Ctrl+Z takes any of them back.
/// </summary>
public partial class InstrumentEditorViewModel
{
    /// <summary>The window opens the check (Ctrl+Shift+R).</summary>
    public event Action? CheckRequested;

    /// <summary>The window asks before replacing hand-made difficulties, then calls <see cref="ReduceDifficulties"/>.</summary>
    public event Action<bool>? ReduceRequested;

    public ICommand CheckCommand => _checkCommand ??= new RelayCommand(() => CheckRequested?.Invoke(), AnyNotes);
    private RelayCommand? _checkCommand;

    /// <summary>Hard / Medium / Easy of the active track, from its Expert.</summary>
    public ICommand ReduceTrackCommand => _reduceTrackCommand ??= new RelayCommand(() => ReduceRequested?.Invoke(false),
        () => ActiveTrack?.NotesByDifficulty[Difficulty.Expert].Count > 0);
    private RelayCommand? _reduceTrackCommand;

    /// <summary>The same for every track that has an Expert.</summary>
    public ICommand ReduceAllCommand => _reduceAllCommand ??= new RelayCommand(() => ReduceRequested?.Invoke(true),
        () => Tracks.Any(t => t.NotesByDifficulty[Difficulty.Expert].Count > 0));
    private RelayCommand? _reduceAllCommand;

    /// <summary>Set by the host when the editor is opened from «Revisar los instrumentos…»: the window opens the check at once.</summary>
    public bool OpenCheckOnShow { get; set; }

    private bool AnyNotes() => Tracks.Any(t => t.NotesByDifficulty.Values.Any(c => c.Count > 0));

    /// <summary>Length of the real audio (0 when there is none, so «after the end» is not judged against the last note).</summary>
    public double AudioEndMs => _totalDurationMs > 0 ? _totalDurationMs : Playback?.TotalTimeMs ?? 0;

    private IEnumerable<InstrumentTrack> TracksOf(InstrumentType? only) =>
        only is { } i ? Tracks.Where(t => t.Instrument == i) : Tracks;

    public List<InstrumentIssue> RunCheck(InstrumentType? only = null) => InstrumentCheck.Run(TracksOf(only), _grid, AudioEndMs);

    /// <summary>Fixes what the check can fix alone (one undo step) and says what it did.</summary>
    public string FixCheck(InstrumentType? only = null, IReadOnlyCollection<string>? kinds = null)
    {
        PushUndo();
        var msg = InstrumentCheck.Fix(TracksOf(only), _grid, AudioEndMs, kinds);
        if (DiscardUndoIfUnchanged()) msg = "No había nada que se pudiera arreglar solo.";
        RaiseSelectionCommands();
        SetStatus(msg);
        Modified?.Invoke();
        return msg;
    }

    /// <summary>Shows the problem: its track, its difficulty, half a second before it.</summary>
    public void GoTo(InstrumentIssue issue)
    {
        var track = Tracks.FirstOrDefault(t => t.Instrument == issue.Instrument);
        if (track is not null) ActiveTrack = track;
        ActiveDifficulty = issue.Difficulty;
        Seek(Math.Max(0, issue.AtMs - 500));
    }

    private List<InstrumentTrack> ReduceTargets(bool all) =>
        (all ? Tracks.ToList() : ActiveTrack is { } a ? [a] : [])
        .Where(t => t.NotesByDifficulty[Difficulty.Expert].Count > 0).ToList();

    /// <summary>
    /// What would be replaced, as a question for the user — null when the lower difficulties are empty
    /// (nothing to lose, no need to ask).
    /// </summary>
    public string? ReduceQuestion(bool all)
    {
        var targets = ReduceTargets(all);
        int existing = targets.Sum(t => DifficultyReducer.Lower.Sum(d => t.NotesByDifficulty[d].Count));
        if (existing == 0) return null;
        var names = string.Join(", ", targets.Where(t => DifficultyReducer.Lower.Any(d => t.NotesByDifficulty[d].Count > 0)).Select(t => t.Name));
        return $"Se sustituirán las {existing} notas de Hard, Medium y Easy de {names} por una versión hecha desde Expert " +
               "(menos notas, menos colores, acordes más pequeños — como lo hacen los charts oficiales).\n\n" +
               "Se puede deshacer con Ctrl+Z. ¿Seguir?";
    }

    /// <summary>Rebuilds Hard / Medium / Easy from Expert (active track or all of them), one undo step.</summary>
    public string ReduceDifficulties(bool all)
    {
        var targets = ReduceTargets(all);
        if (targets.Count == 0)
        {
            SetStatus("No hay ninguna pista con Expert de la que partir.");
            return StatusText;
        }
        PushUndo();
        var parts = new List<string>();
        int learned = 0;
        foreach (var t in targets)
        {
            var done = DifficultyReducer.Apply(t, _grid, null, true, out bool usedModel);
            if (usedModel) learned++;
            parts.Add($"{t.Name} {done.GetValueOrDefault(Difficulty.Hard)} / {done.GetValueOrDefault(Difficulty.Medium)} / {done.GetValueOrDefault(Difficulty.Easy)}");
        }
        RaiseSelectionCommands();
        string how = learned == targets.Count ? " con el modelo aprendido de los charts oficiales"
                   : learned == 0 ? " con las reglas" : " (modelo aprendido; reglas en las pistas muy cortas)";
        var msg = $"Hard / Medium / Easy hechas desde Expert{how}: " + string.Join(" · ", parts) + " notas.";
        SetStatus(msg);
        Modified?.Invoke();
        return msg;
    }

    private void RaiseCheckCommands()
    {
        _checkCommand?.RaiseCanExecuteChanged();
        _reduceTrackCommand?.RaiseCanExecuteChanged();
        _reduceAllCommand?.RaiseCanExecuteChanged();
    }
}
