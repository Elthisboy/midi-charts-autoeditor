using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// «Revisar las voces»: runs <see cref="VocalCheck"/> over the loaded song and lists what the game
/// would not like, with a jump to each problem and a fix for the ones the app can solve alone.
/// </summary>
public sealed class VocalCheckViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private CheckIssue? _selected;

    public VocalCheckViewModel(MainViewModel main)
    {
        _main = main;
        RefreshCommand = new RelayCommand(Refresh);
        FixAllCommand  = new RelayCommand(FixAll, () => Issues.Any(i => i.CanFix));
        GoToCommand    = new RelayCommand(() => GoTo(_selected), () => _selected is not null);
        Refresh();
    }

    public ObservableCollection<CheckIssue> Issues { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand FixAllCommand { get; }
    public ICommand GoToCommand { get; }

    public CheckIssue? Selected
    {
        get => _selected;
        set { _selected = value; OnPropertyChanged(); (GoToCommand as RelayCommand)?.RaiseCanExecuteChanged(); }
    }

    private string _summary = "";
    public string Summary { get => _summary; private set { _summary = value; OnPropertyChanged(); } }

    private string _lastFix = "";
    public string LastFix { get => _lastFix; private set { _lastFix = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasLastFix)); } }
    public bool HasLastFix => _lastFix.Length > 0;

    public void Refresh()
    {
        Issues.Clear();
        foreach (var issue in VocalCheck.Run(_main.Notes, _main.Phrases, _main.Overdrive))
            Issues.Add(issue);

        int errors = Issues.Count(i => i.Level == CheckLevel.Error);
        int warnings = Issues.Count(i => i.Level == CheckLevel.Warning);
        int infos = Issues.Count(i => i.Level == CheckLevel.Info);
        Summary = Issues.Count == 0
            ? L.T("Todo en orden: el chart de voces cumple las reglas del juego.")
            : L.X("{0} problema{1} · {2} aviso{3} · {4} sugerencia{5}{6}", errors, S(errors), warnings, S(warnings), infos, S(infos), Issues.Any(i => i.CanFix) ? L.T(" — los marcados se pueden arreglar solos.") : "");
        (FixAllCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private static string S(int n) => n == 1 ? "" : "s";

    private void FixAll()
    {
        LastFix = _main.FixVocalIssues();
        Refresh();
    }

    /// <summary>Moves the song (and the editors) to the problem so it can be seen.</summary>
    public void GoTo(CheckIssue? issue)
    {
        if (issue is null) return;
        _main.SeekToMs(Math.Max(0, issue.AtMs - 500));
        _main.VoiceManager.ActiveVoice = issue.Voice;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
