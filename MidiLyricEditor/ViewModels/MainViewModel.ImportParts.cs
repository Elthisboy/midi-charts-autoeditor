using System.Windows.Input;
using Melanchall.DryWetMidi.Core;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

public partial class MainViewModel
{
    /// <summary>Editores → «Importar instrumentos de otro chart…».</summary>
    public event Action? ImportPartsRequested;

    public ICommand ImportPartsCommand => _importPartsCommand ??= new RelayCommand(
        () => ImportPartsRequested?.Invoke(), () => _service.IsLoaded);
    private RelayCommand? _importPartsCommand;

    /// <summary>
    /// Replaces the given instrument parts with the other chart's (moved to this song's time, see
    /// <see cref="PartImporter"/>). Pending edits of the other instruments are committed to the
    /// in-memory file first, and the instrument tracks are read back from it afterwards. The file on
    /// disk changes when the song is saved.
    /// </summary>
    public PartImportReport ImportParts(MidiFile source, IReadOnlyList<InstrumentType> parts, PartTimeMap map, bool snap) =>
        ImportParts(source, parts.ToDictionary(p => p, _ => (IReadOnlyCollection<Difficulty>)Enum.GetValues<Difficulty>()), map, snap);

    /// <summary>
    /// Per part, the difficulties to replace. A part with all four is copied whole (its whole track,
    /// star power and solos included); a part with only some gets just those difficulties' notes.
    /// </summary>
    public PartImportReport ImportParts(MidiFile source, IReadOnlyDictionary<InstrumentType, IReadOnlyCollection<Difficulty>> parts,
                                        PartTimeMap map, bool snap)
    {
        if (_service.File is null) throw new InvalidOperationException(L.T("No hay ninguna canción abierta."));
        InstrumentMidiParser.ApplyTracks(_service.File, InstrumentTracks);
        var whole = parts.Where(p => p.Value.Distinct().Count() == 4).Select(p => p.Key).ToList();
        var report = PartImporter.Import(_service.File, source, whole, map, snap);
        InstrumentMidiParser.PopulateTracks(_service.File, InstrumentTracks);
        foreach (var (inst, diffs) in parts.Where(p => p.Value.Count is > 0 and < 4))
        {
            var track = InstrumentTracks.FirstOrDefault(t => t.Instrument == inst);
            if (track is null) continue;
            var r = PartImporter.ImportDifficulties(_service.File, source, track, diffs, map, snap);
            report.Imported.AddRange(r.Imported);
            report.Events += r.Events;
            report.Dropped += r.Dropped;
            report.Snapped += r.Snapped;
        }
        MarkDirty();
        AppLog.Write($"import parts: {string.Join(", ", report.Imported)} · offset {map.OffsetMs} ms · speed {map.Speed} · " +
                     $"{report.Events} events · snapped {report.Snapped} · dropped {report.Dropped} · exact {report.TickExact}");
        return report;
    }
}
