using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>One row of the list: a section the user can rename and move.</summary>
public sealed class SectionRow : INotifyPropertyChanged
{
    private string _name;
    private double _startMs;

    public SectionRow(double startMs, string name, TempoGrid? grid)
    {
        _startMs = startMs;
        _name = name;
        Grid = grid;
    }

    public TempoGrid? Grid { get; }

    public string Name
    {
        get => _name;
        set { _name = value ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); }
    }

    public double StartMs
    {
        get => _startMs;
        set { _startMs = Math.Max(0, value); OnPropertyChanged(); OnPropertyChanged(nameof(Where)); OnPropertyChanged(nameof(Display)); }
    }

    public string Where => Grid is null
        ? MidiLyricService.FormatMs(_startMs)
        : $"{Grid.Label(_startMs)} · {MidiLyricService.FormatMs(_startMs)}";

    public string Display => $"{Name}   —   {Where}";

    public SongSection ToSection() => new(StartMs, Name);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>
/// "Secciones de la canción": the parts of the song (intro, verse, pre-chorus, chorus, solo, outro) as
/// the practice sections the games show. They can be read from the audio — a couple of seconds, no
/// models and no GPU — and then corrected by hand; the instrument generator charts with them, so a
/// corrected map is also a better chart.
/// </summary>
public sealed class SectionsViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private readonly TempoGrid _grid;
    private SectionRow? _selected;
    private bool _isBusy;
    private string _status = L.T("Las secciones salen en el modo práctica de YARG y Clone Hero.");
    private string _log = "";

    public SectionsViewModel(MainViewModel main)
    {
        _main = main;
        _grid = main.BuildTempoGrid();
        foreach (var s in main.Sections) Rows.Add(new SectionRow(s.StartMs, s.Name, _grid));
        Rows.CollectionChanged += (_, _) => { Changed(); };
        DetectCommand = new RelayCommand(() => _ = DetectAsync(), () => !_isBusy && CanDetect);
        AddCommand = new RelayCommand(AddAtCursor, () => !_isBusy);
        MoveCommand = new RelayCommand(MoveToCursor, () => !_isBusy && _selected is not null);
        RemoveCommand = new RelayCommand(Remove, () => !_isBusy && _selected is not null);
        ClearCommand = new RelayCommand(() => { Rows.Clear(); Status = L.T("Lista vacía: al aplicar se quitan las secciones del chart."); },
                                        () => !_isBusy && Rows.Count > 0);
        GoCommand = new RelayCommand(() => { if (_selected is not null) _main.SeekToMs(_selected.StartMs); }, () => _selected is not null);
        ApplyCommand = new RelayCommand(Apply, () => !_isBusy);
    }

    public ObservableCollection<SectionRow> Rows { get; } = [];

    public ICommand DetectCommand { get; }
    public ICommand AddCommand { get; }
    public ICommand MoveCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand GoCommand { get; }
    public ICommand ApplyCommand { get; }

    public event Action? Finished;

    public SectionRow? Selected
    {
        get => _selected;
        set { _selected = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasSelection)); Raise(); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIdle)); Raise(); }
    }

    public bool IsIdle => !_isBusy;

    public bool HasSelection => _selected is not null;

    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }
    public string Log { get => _log; private set { _log = value; OnPropertyChanged(); } }

    private bool CanDetect => ChartAiRunner.HasTools && VocalAiEnvironment.IsInstalled &&
                              _main.LoadedAudioPaths.Length > 0;

    public string DetectHint => !ChartAiRunner.HasTools || !VocalAiEnvironment.IsInstalled
        ? L.T("Para leer el mapa hace falta el motor de IA instalado (menú IA → Instalar la IA).")
        : _main.LoadedAudioPaths.Length == 0
            ? L.T("Carga el audio de la canción para poder leer el mapa.")
            : L.T("Lee la canción y propone las partes: unos segundos, sin GPU ni descargas.");

    public string Summary => Rows.Count == 0
        ? L.T("Sin secciones.")
        : L.X("{0} secciones · {1}{2}", Rows.Count, string.Join(", ", Rows.OrderBy(r => r.StartMs).Take(8).Select(r => r.Name)), Rows.Count > 8 ? "…" : "");

    // ── by hand ───────────────────────────────────────────────────────

    private void AddAtCursor()
    {
        double ms = Bar(_main.CurrentTimeMs);
        var row = new SectionRow(ms, Suggest(ms), _grid);
        Rows.Add(row);
        Sort();
        Selected = row;
        Status = L.F($"Sección añadida en {row.Where}. Cámbiale el nombre si quieres.");
    }

    /// <summary>A name that follows the ones already there: «verso 2» after «verso 1».</summary>
    private string Suggest(double ms)
    {
        var before = Rows.Where(r => r.StartMs <= ms).OrderBy(r => r.StartMs).LastOrDefault();
        if (before is null) return Rows.Count == 0 ? "intro" : L.T("parte");
        var kind = SongSections.KindOf(before.Name);
        string word = kind switch
        {
            "intro" => L.T("verso"), "verse" => L.T("coro"), "prechorus" => L.T("coro"), "chorus" => L.T("verso"),
            "solo" => L.T("coro"), "bridge" => L.T("coro"), _ => L.T("parte"),
        };
        int n = Rows.Count(r => SongSections.KindOf(r.Name) == SongSections.KindOf(word)) + 1;
        return n > 1 ? $"{word} {n}" : word;
    }

    private void MoveToCursor()
    {
        if (_selected is null) return;
        _selected.StartMs = Bar(_main.CurrentTimeMs);
        Sort();
        Status = L.F($"«{_selected.Name}» ahora empieza en {_selected.Where}.");
    }

    private void Remove()
    {
        if (_selected is null) return;
        var name = _selected.Name;
        Rows.Remove(_selected);
        Selected = null;
        Status = L.F($"«{name}» quitada.");
    }

    /// <summary>The nearest bar line: a section marker belongs on a downbeat, and the engine's grid can
    /// drift a beat on a song whose tempo map changes every bar.</summary>
    private double Bar(double ms)
    {
        var (startMs, nextMs, _) = _grid.BarAt(ms);
        return ms - startMs <= nextMs - ms ? startMs : nextMs;
    }

    private void Sort()
    {
        var ordered = Rows.OrderBy(r => r.StartMs).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            int at = Rows.IndexOf(ordered[i]);
            if (at != i) Rows.Move(at, i);
        }
    }

    // ── read from the audio ───────────────────────────────────────────

    private async Task DetectAsync()
    {
        IsBusy = true;
        Status = L.T("Leyendo la canción…");
        try
        {
            string work = _main.SongFolder is { } song ? Path.Combine(SongData.DirFor(song), "chartai") : Path.Combine(Path.GetTempPath(), "mle-chartai");
            var req = _main.BuildSectionsRequest(work);
            var found = await ChartAiRunner.SectionsAsync(req, new Progress<VocalAiProgress>(p => Status = p.Message),
                                                          new Progress<string>(Append), CancellationToken.None);
            if (found.Sections.Count == 0)
            {
                Status = L.T("No se pudieron distinguir las partes de esta canción.");
                return;
            }
            Rows.Clear();
            foreach (var s in found.Sections) Rows.Add(new SectionRow(Bar(s.StartMs), s.Name, _grid));
            Sort();
            Status = L.F($"{Rows.Count} secciones propuestas sobre {found.Bars} compases. Corrige lo que no cuadre y pulsa «Guardar en el chart».");
            Append(Summary);
        }
        catch (Exception ex)
        {
            Status = L.X("No se pudo leer el mapa: {0}", ex.Message);
            Append("ERROR: " + ex.Message);
            AppLog.Error("chartai sections", ex);
        }
        finally
        {
            IsBusy = false;
            Changed();
        }
    }

    private void Apply()
    {
        var list = Rows.Where(r => SongSections.Clean(r.Name).Length > 0)
                       .OrderBy(r => r.StartMs).Select(r => r.ToSection()).ToList();
        int n = _main.ApplySections(list, L.T("Secciones"));
        Status = n == 0 ? L.T("El chart se queda sin secciones.") : L.F($"{n} secciones guardadas en el chart (recuerda guardar la canción).");
        Finished?.Invoke();
    }

    private void Append(string line)
    {
        Log = (Log.Length == 0 ? "" : Log + "\n") + line;
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(Summary));
        Raise();
    }

    private void Raise()
    {
        foreach (var c in new[] { DetectCommand, AddCommand, MoveCommand, RemoveCommand, ClearCommand, GoCommand, ApplyCommand })
            (c as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
