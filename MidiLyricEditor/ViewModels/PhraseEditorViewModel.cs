using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>One phrase row in the lyric editor.</summary>
public class PhraseRowViewModel : INotifyPropertyChanged
{
    private readonly PhraseEditorViewModel _owner;
    private string _newText;
    private string _status = "";

    public PhraseRowViewModel(PhraseEditorViewModel owner, MainViewModel.PhraseGroup group)
    {
        _owner = owner;
        Group = group;
        Original = group.Text;
        _newText = Original;
        PlayCommand  = new RelayCommand(() => _owner.Play(this));
        ApplyCommand = new RelayCommand(() => _owner.Apply(this), () => IsChanged);
    }

    public MainViewModel.PhraseGroup Group { get; private set; }

    public int Number => Group.Index + 1;
    public string TimeLabel => $"{MidiLyricService.FormatMs(Group.StartMs)} – {MidiLyricService.FormatMs(Group.EndMs)}";
    public string Original { get; private set; }
    public int NoteCount => Group.Notes.Count;

    /// <summary>Text typed by the user (Spanish translation, etc.).</summary>
    public string NewText
    {
        get => _newText;
        set
        {
            _newText = value ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(SyllableCount));
            OnPropertyChanged(nameof(CountLabel));
            OnPropertyChanged(nameof(IsChanged));
            OnPropertyChanged(nameof(Preview));
            (ApplyCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public int SyllableCount => Syllabifier.Count(_newText, _owner.Language);

    /// <summary>How the syllables will be written to the notes ("ho- la mun- do").</summary>
    public string Preview => string.Join(" ", Syllabifier.Split(_newText, _owner.Language));

    public bool IsChanged => _newText.Trim() != Original.Trim();

    /// <summary>Same text but the note count no longer matches (e.g. after editing notes elsewhere).</summary>
    public bool NeedsRefit => SyllableCount != NoteCount && _newText.Trim().Length > 0;

    public string CountLabel
    {
        get
        {
            int s = SyllableCount, n = NoteCount;
            if (!IsChanged) return L.F($"{n} notas");
            if (s == n) return L.F($"{s} sílabas = {n} notas");
            return s > n ? L.F($"{s} sílabas · {n} notas → se dividirán {s - n}") : L.F($"{s} sílabas · {n} notas → se unirán {n - s}");
        }
    }

    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public ICommand PlayCommand { get; }
    public ICommand ApplyCommand { get; }

    /// <summary>Re-points the row at freshly grouped notes after an apply/undo.</summary>
    public void Rebind(MainViewModel.PhraseGroup group)
    {
        Group = group;
        Original = group.Text;
        OnPropertyChanged(nameof(Group));
        OnPropertyChanged(nameof(Number));
        OnPropertyChanged(nameof(TimeLabel));
        OnPropertyChanged(nameof(Original));
        OnPropertyChanged(nameof(NoteCount));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(IsChanged));
        (ApplyCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public void RefreshCounts()
    {
        OnPropertyChanged(nameof(SyllableCount));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(Preview));
        (ApplyCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Phrase-by-phrase lyric editor: shows the current lyric of every phrase of a voice,
/// lets the user type a new one (a translation, typically) and fits it onto the notes.
/// </summary>
public class PhraseEditorViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private VoiceId _voice;
    private string _summary = "";

    public PhraseEditorViewModel(MainViewModel main, VoiceId voice)
    {
        _main = main;
        _voice = voice;
        ApplyAllCommand  = new RelayCommand(ApplyAll, () => Rows.Any(r => r.IsChanged));
        ReloadCommand    = new RelayCommand(Reload);
        PasteAllCommand  = new RelayCommand(() => PasteRequested?.Invoke());
        UndoCommand      = new RelayCommand(() => { _main.UndoCommand.Execute(null); Reload(); }, () => _main.UndoCommand.CanExecute(null));
        RegenerateCommand = new RelayCommand(() => { _main.RegeneratePhrases(_voice); Reload(); });
        // Keep rows pointing at live notes when the song changes elsewhere (piano roll, undo…).
        _main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.VocalNotes) && !_applying) RebindAll(); };
        Reload();
    }

    private bool _applying;

    public ObservableCollection<PhraseRowViewModel> Rows { get; } = [];

    public VoiceId Voice
    {
        get => _voice;
        set
        {
            if (_voice == value) return;
            _voice = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsV0)); OnPropertyChanged(nameof(IsV1));
            OnPropertyChanged(nameof(IsV2)); OnPropertyChanged(nameof(IsV3));
            OnPropertyChanged(nameof(VoiceLabel));
            Reload();
        }
    }

    public string VoiceLabel => VoiceConfig.GetLabel(_voice);
    public bool IsV0 { get => _voice == VoiceId.Main;     set { if (value) Voice = VoiceId.Main;     else OnPropertyChanged(); } }
    public bool IsV1 { get => _voice == VoiceId.Harmony1; set { if (value) Voice = VoiceId.Harmony1; else OnPropertyChanged(); } }
    public bool IsV2 { get => _voice == VoiceId.Harmony2; set { if (value) Voice = VoiceId.Harmony2; else OnPropertyChanged(); } }
    public bool IsV3 { get => _voice == VoiceId.Harmony3; set { if (value) Voice = VoiceId.Harmony3; else OnPropertyChanged(); } }

    /// <summary>Split words with Spanish rules; off = only manual hyphens split words.</summary>
    public bool AutoSpanish
    {
        get => _language == SyllableLanguage.Spanish;
        set { Language = value ? SyllableLanguage.Spanish : SyllableLanguage.Manual; }
    }

    private SyllableLanguage _language = SyllableLanguage.Spanish;

    /// <summary>Which rules split the words that carry no manual hyphen.</summary>
    public SyllableLanguage Language
    {
        get => _language;
        set
        {
            _language = value;
            OnPropertyChanged(); OnPropertyChanged(nameof(AutoSpanish));
            OnPropertyChanged(nameof(IsSpanish)); OnPropertyChanged(nameof(IsEnglish)); OnPropertyChanged(nameof(IsManual));
            foreach (var r in Rows) r.RefreshCounts();
        }
    }

    public bool IsSpanish { get => _language == SyllableLanguage.Spanish; set { if (value) Language = SyllableLanguage.Spanish; else OnPropertyChanged(); } }
    public bool IsEnglish { get => _language == SyllableLanguage.English; set { if (value) Language = SyllableLanguage.English; else OnPropertyChanged(); } }
    public bool IsManual  { get => _language == SyllableLanguage.Manual;  set { if (value) Language = SyllableLanguage.Manual;  else OnPropertyChanged(); } }

    public string Summary
    {
        get => _summary;
        set { _summary = value; OnPropertyChanged(); }
    }

    public int NoteTotal => Rows.Sum(r => r.NoteCount);

    public ICommand ApplyAllCommand { get; }
    public ICommand ReloadCommand { get; }
    public ICommand PasteAllCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RegenerateCommand { get; }

    /// <summary>The window shows the multi-line paste dialog and calls <see cref="PasteLines"/>.</summary>
    public event Action? PasteRequested;

    public void Reload()
    {
        var groups = _main.GetPhraseGroups(_voice);
        var typed = Rows.ToDictionary(r => r.Number, r => r.NewText);
        Rows.Clear();
        foreach (var g in groups)
        {
            var row = new PhraseRowViewModel(this, g);
            if (typed.TryGetValue(row.Number, out var t) && t.Trim() != row.Original.Trim() && groups.Count == typed.Count)
                row.NewText = t;
            Rows.Add(row);
        }
        OnPropertyChanged(nameof(NoteTotal));
        (ApplyAllCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
        Summary = groups.Count == 0
            ? L.T("Esta voz no tiene notas. Importa una melodía desde un MIDI (Ctrl+Shift+I), copia otra voz o dibuja notas en el piano roll (Ctrl+M).")
            : L.F($"{groups.Count} frases · {NoteTotal} notas");
    }

    /// <summary>Distributes pasted lines (one per phrase) over the rows in order.</summary>
    public void PasteLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        for (int i = 0; i < Math.Min(lines.Count, Rows.Count); i++)
            Rows[i].NewText = lines[i];
        (ApplyAllCommand as RelayCommand)?.RaiseCanExecuteChanged();
        Summary = lines.Count == Rows.Count
            ? L.F($"{lines.Count} líneas asignadas a {Rows.Count} frases.")
            : L.F($"{lines.Count} líneas para {Rows.Count} frases — revisa el reparto antes de aplicar.");
    }

    public void Apply(PhraseRowViewModel row)
    {
        if (row.NewText.Trim().Length == 0 && row.NoteCount == 0) return;
        _applying = true;
        try
        {
            var result = _main.ApplyPhraseText(row.Group, row.NewText, _language);
            row.Status = "✓ " + result;
        }
        finally { _applying = false; }
        RebindAll();
    }

    private void ApplyAll()
    {
        int applied = 0;
        _applying = true;
        try
        {
            foreach (var row in Rows.Where(r => r.IsChanged).ToList())
            {
                var result = _main.ApplyPhraseText(row.Group, row.NewText, _language);
                row.Status = "✓ " + result;
                applied++;
            }
        }
        finally { _applying = false; }
        RebindAll();
        Summary = L.F($"{applied} frases aplicadas. Revisa tiempos y tonos en el piano roll (Ctrl+M).");
    }

    /// <summary>After the model changed, re-point rows at the new note groups (keeps typed text/status).</summary>
    private void RebindAll()
    {
        var groups = _main.GetPhraseGroups(_voice);
        if (groups.Count != Rows.Count) { Reload(); return; }
        for (int i = 0; i < groups.Count; i++)
        {
            var row = Rows[i];
            row.Rebind(groups[i]);
            if (!row.IsChanged) row.NewText = row.Original;
        }
        OnPropertyChanged(nameof(NoteTotal));
        (ApplyAllCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public void Play(PhraseRowViewModel row) => _main.PlayRange(row.Group.StartMs, row.Group.EndMs);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
