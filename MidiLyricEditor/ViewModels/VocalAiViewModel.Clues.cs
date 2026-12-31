using System.IO;
using System.Windows.Input;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>Sources that say who sings each line of a duet: a karaoke file, or lyrics with the names of the singers.</summary>
public sealed partial class VocalAiViewModel
{
    public ICommand KaraokeCluesCommand { get; }
    public ICommand PasteCluesCommand { get; }
    public ICommand SearchCluesCommand { get; }
    /// <summary>The window asks for the file, reads the clipboard and opens the browser.</summary>
    public event Action? KaraokeCluesRequested;
    public event Action? PasteCluesRequested;
    public event Action<string>? SearchCluesRequested;

    /// <summary>A web search for lyrics that name the singers. Only the title and the artist go in it, and only when the user presses the button.</summary>
    internal string CluesSearchUrl => "https://www.google.com/search?q=" + Uri.EscapeDataString($"{_main.SongTitle} {SongArtist()} lyrics".Replace("  ", " "));

    private string SongArtist() =>
        _main.LoadedFilePath is { } midi && Path.GetDirectoryName(midi) is { } folder ? SongSummary.Names(SongIni.TryLoad(folder), folder).Artist : "";

    /// <summary>The song's folder, where a karaoke file may already be.</summary>
    internal string? SongFolder => _main.LoadedFilePath is { } midi ? Path.GetDirectoryName(midi) : null;

    public void UseKaraokeClues(string path)
    {
        try
        {
            var song = UltraStarSong.Load(path);
            UseClues(SingerClues.FromUltraStar(song), L.T("El karaoke"), L.T("ese archivo no es un karaoke UltraStar de dos cantantes (P1 y P2)."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            SaidOfClues(L.X("No se pudo leer el karaoke: {0}", ex.Message));
        }
    }

    public void UseTextClues(string text) =>
        UseClues(SingerClues.FromText(text, SongArtist()), L.T("La letra copiada"),
                 L.T("lo copiado no dice quién canta. Copia una letra con los nombres, como «[Verso 1: Ana]», «Ana: …» o el nombre solo en una línea."));

    private void UseClues(List<ClueWord> clues, string source, string noSingers)
    {
        if (_result?.Singers is not { TwoSingers: true } s) return;
        string same = L.T("No cambia nada: ");
        if (clues.Count == 0) { SaidOfClues(same + noSingers); return; }
        var byLine = SingerClues.ByLine(clues, SingerLines.Select(l => (l.Line, l.Text)).ToList(), out double common);
        if (!SingerClues.IsSameLyrics(common)) { SaidOfClues(L.X("{0}solo coincide el {1:0} % de la letra. Parece otra canción u otra versión.", same, common * 100)); return; }
        var r = s.ApplyClues(byLine, LongEnough());
        SaidOfClues(r.Outcome switch
        {
            CluesOutcome.Applied => L.F($"{source} encaja con las voces: cambian {r.Changed} líneas (en cursiva). Escucha algunas; «Reparto detectado» vuelve atrás."),
            CluesOutcome.VoicesDisagree => L.X("{0}{1} no encaja con las voces que se oyen. Puede ser otra versión, o dos voces muy parecidas.", same, source.ToLowerInvariant()),
            CluesOutcome.AlreadyRight => L.X("{0}el reparto ya coincide casi del todo con {1}.", same, source.ToLowerInvariant()),
            CluesOutcome.NoPrints => L.X("{0}este resultado no guarda las voces; genera otra vez.", same),
            _ => L.X("{0}hay muy pocas líneas claras de cada cantante para comprobarlo.", same),
        });
    }

    /// <summary>
    /// Lyrics found on the Internet for a song that is made without anyone looking: the closest to its words is used,
    /// if it has most of them and the voices agree. Returns what came of it, for the log.
    /// </summary>
    public string UseFoundClues(IReadOnlyList<List<ClueWord>> found)
    {
        if (_result?.Singers is not { TwoSingers: true } s) return L.T("no se oyen dos cantantes: se deja como está");
        var lines = SingerLines.Select(l => (l.Line, l.Text)).ToList();
        var (byLine, common) = found.Select(f => (Lines: SingerClues.ByLine(f, lines, out double c), Common: c)).MaxBy(x => x.Common);
        if (byLine is null || common < SingerClues.SameLyricsFound) return L.T("la letra encontrada es de otra versión: se deja el reparto detectado");
        var r = s.ApplyClues(byLine, LongEnough());
        RefreshSingerLines();
        return r.Outcome switch
        {
            CluesOutcome.Applied => L.F($"encaja con las voces: {r.Changed} líneas cambian de cantante"),
            CluesOutcome.AlreadyRight => L.T("coincide con el reparto detectado: no cambia nada"),
            CluesOutcome.VoicesDisagree => L.T("no encaja con las voces: se deja el reparto detectado"),
            _ => L.T("no se pudo comprobar con las voces: se deja el reparto detectado"),
        };
    }

    private void SaidOfClues(string text)
    {
        _samplesOutcome = text;
        AppendLog(L.X("Dueto: {0}", text));
        RefreshSingerLines();
    }
}
