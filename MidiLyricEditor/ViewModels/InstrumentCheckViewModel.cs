using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>One entry of the track filter («Todas las pistas», «Guitarra»…).</summary>
public sealed record CheckFilter(string Label, InstrumentType? Instrument);

/// <summary>
/// «Revisar el chart de instrumentos»: runs <see cref="InstrumentCheck"/> over the editor's tracks and
/// lists what the game would not like, with a jump to each problem and fixes that go through the
/// editor's undo history.
/// </summary>
public sealed class InstrumentCheckViewModel : INotifyPropertyChanged
{
    private readonly InstrumentEditorViewModel _editor;
    private InstrumentIssue? _selected;
    private CheckFilter _filter;
    private bool _stale;

    public InstrumentCheckViewModel(InstrumentEditorViewModel editor)
    {
        _editor = editor;
        Filters.Add(new CheckFilter(L.T("Todas las pistas"), null));
        foreach (var t in editor.Tracks.Where(t => t.NotesByDifficulty.Values.Any(c => c.Count > 0)))
            Filters.Add(new CheckFilter(t.Name, t.Instrument));
        _filter = Filters[0];
        RefreshCommand = new RelayCommand(Refresh);
        FixAllCommand = new RelayCommand(() => Fix(null), () => Issues.Any(i => i.CanFix));
        FixKindCommand = new RelayCommand(() => Fix(_selected is { } s ? [s.Kind] : null), () => _selected?.CanFix == true);
        GoToCommand = new RelayCommand(() => { if (_selected is { } s) _editor.GoTo(s); }, () => _selected is not null);
        _editor.Modified += OnEditorModified;
        Refresh();
    }

    public ObservableCollection<InstrumentIssue> Issues { get; } = [];
    public ObservableCollection<CheckFilter> Filters { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand FixAllCommand { get; }
    public ICommand FixKindCommand { get; }
    public ICommand GoToCommand { get; }

    public CheckFilter Filter
    {
        get => _filter;
        set { if (value is null || value == _filter) return; _filter = value; OnPropertyChanged(); Refresh(); }
    }

    public InstrumentIssue? Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FixKindLabel));
            (GoToCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (FixKindCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>The second fix button names what it will touch.</summary>
    public string FixKindLabel => _selected?.CanFix == true
        ? L.F($"Arreglar solo los de este tipo ({Issues.Count(i => i.Kind == _selected.Kind)})")
        : L.T("Arreglar solo los de este tipo");

    private string _summary = "";
    public string Summary { get => _summary; private set { _summary = value; OnPropertyChanged(); } }

    private string _lastFix = "";
    public string LastFix { get => _lastFix; private set { _lastFix = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasLastFix)); } }
    public bool HasLastFix => _lastFix.Length > 0;

    public void Refresh()
    {
        _stale = false;
        Issues.Clear();
        foreach (var issue in _editor.RunCheck(_filter.Instrument))
            Issues.Add(issue);

        int errors = Issues.Count(i => i.Level == CheckLevel.Error);
        int warnings = Issues.Count(i => i.Level == CheckLevel.Warning);
        int infos = Issues.Count(i => i.Level == CheckLevel.Info);
        bool anyNotes = _editor.Tracks.Any(t => t.NotesByDifficulty.Values.Any(c => c.Count > 0));
        Summary = !anyNotes ? L.T("Esta canción todavía no tiene notas de instrumentos: no hay nada que revisar.")
            : Issues.Count == 0
            ? (_filter.Instrument is null ? L.T("Todo en orden: los instrumentos cumplen las reglas del juego.") : L.F($"{_filter.Label}: todo en orden."))
            : L.X("{0} problema{1} · {2} aviso{3} · {4} sugerencia{5}{6}", errors, S(errors), warnings, S(warnings), infos, S(infos), Issues.Any(i => i.CanFix) ? L.T(" — los marcados se pueden arreglar solos.") : "");
        Selected = null;
        (FixAllCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    /// <summary>The window got the focus back: if the chart changed meanwhile, the list is redone.</summary>
    public void RefreshIfStale()
    {
        if (_stale) Refresh();
    }

    private void OnEditorModified() => _stale = true;

    private static string S(int n) => n == 1 ? "" : "s";

    private void Fix(IReadOnlyCollection<string>? kinds)
    {
        LastFix = _editor.FixCheck(_filter.Instrument, kinds);
        Refresh();
    }

    /// <summary>Stops listening to the editor (the window closed).</summary>
    public void Detach() => _editor.Modified -= OnEditorModified;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
