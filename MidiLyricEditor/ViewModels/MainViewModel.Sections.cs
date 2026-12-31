using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// The parts of the song — intro, verse, pre-chorus, chorus, solo, outro — as the <c>[section …]</c>
/// markers of the chart. YARG and Clone Hero show them as the practice sections, the piano roll draws
/// them over the notes, and the instrument generator uses them: the parts that are the same kind of
/// part get charted alike, and the arcade guitar decides per section who leads.
/// </summary>
public partial class MainViewModel
{
    /// <summary>The sections of the chart that is open, in time order.</summary>
    public ObservableCollection<SongSection> Sections { get; } = [];

    public event Action? SectionsRequested;
    public event Action? SectionsChanged;

    public ICommand SectionsCommand => _sectionsCommand ??= new RelayCommand(
        () => SectionsRequested?.Invoke(), () => _service.IsLoaded);
    private RelayCommand? _sectionsCommand;

    public string SectionsSummary => Sections.Count == 0
        ? L.T("La canción no tiene secciones marcadas.")
        : L.X("{0} secciones: {1}{2}", Sections.Count, string.Join(", ", Sections.Take(6).Select(s => s.Name)), Sections.Count > 6 ? "…" : "");

    /// <summary>Reads the markers of the file that has just been opened.</summary>
    public void LoadSections()
    {
        Sections.Clear();
        if (_service.File is { } file)
            foreach (var s in SongSections.Read(file)) Sections.Add(s);
        OnPropertyChanged(nameof(Sections));
        OnPropertyChanged(nameof(SectionsSummary));
        RebuildWaveSections();
        SectionsChanged?.Invoke();
    }

    /// <summary>
    /// Writes <paramref name="list"/> into the chart's EVENTS track (replacing the markers it had) and
    /// leaves it unsaved, so the user still decides. Returns how many were written.
    /// </summary>
    public int ApplySections(IReadOnlyList<SongSection> list, string? what = null)
    {
        if (_service.File is not { } file) return 0;
        int written = SongSections.Write(file, list);
        LoadSections();
        MarkDirty();
        if (what is { Length: > 0 })
            Notify(written == 0 ? L.F($"{what}: sin secciones.") : L.F($"{what}: {written} secciones."), ToastKind.Success);
        AppLog.Write($"sections: {written} escritas ({what ?? "sin etiqueta"})");
        return written;
    }

    /// <summary>The chart's context for the engine: tempo map, time signatures and the sung spans.</summary>
    public ChartAiRequest BuildSectionsRequest(string workDir)
    {
        var map = _service.GetTempoMap();
        var vocals = Notes.Where(n => n.DurationMs > 0)
                          .Select(n => (n.StartMs, n.EndMs))
                          .OrderBy(v => v.StartMs).ToList();
        return new ChartAiRequest
        {
            WorkDir = workDir,
            Drums = false, Bass = false, Guitar = false, Keys = false,
            MixAudio = LoadedAudioPaths,
            GuitarAudio = GuitarStemPaths(),
            Tempo = map is null ? [] : ChartAiRunner.TempoRows(map),
            Signatures = map is null ? [] : ChartAiRunner.SignatureRows(map),
            VocalSpans = vocals,
            TicksPerBeat = TicksPerBeat,
        };
    }

    /// <summary>The song's guitar stem when it ships one: it tells a guitar solo from a quiet bridge.</summary>
    private string[] GuitarStemPaths() =>
        LoadedAudioPaths.Where(p => Path.GetFileNameWithoutExtension(p)
                                        .StartsWith("guitar", StringComparison.OrdinalIgnoreCase)).ToArray();
}
