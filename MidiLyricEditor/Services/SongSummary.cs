using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>How a chip of the song card reads: done, half done, missing, or plain information.</summary>
public enum PartState { Done, Partial, Missing, Info }

/// <summary>One chip of the song card («Guitarra», «Bajo: solo Experto», «Sin voces»…).</summary>
public sealed record PartChip(string Text, PartState State, string? Tip = null);

/// <summary>
/// What the start screen and the song header show about a song: the song.ini credits, the cover and,
/// per part, what is charted. <see cref="Read"/> works from the files alone (for the recent songs, off
/// the UI thread); <see cref="Chips"/> builds the chips from note counts, so the header can use the
/// open song's live data.
/// </summary>
public sealed class SongSummary
{
    public required string MidiPath { get; init; }
    public string Folder => Path.GetDirectoryName(MidiPath) ?? "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Genre { get; init; } = "";
    public string Year { get; init; } = "";
    public string Charter { get; init; } = "";
    public double LengthMs { get; init; }
    public string? CoverPath { get; init; }
    public DateTime LastWrite { get; init; }
    public IReadOnlyList<PartChip> Parts { get; init; } = [];

    private static readonly string[] CoverNames = ["album.png", "album.jpg", "album.jpeg", "album.webp"];

    public static string? FindCover(string folder) =>
        CoverNames.Select(n => Path.Combine(folder, n)).FirstOrDefault(File.Exists);

    /// <summary>A small, unlocked copy of the cover (null when the song has none or it cannot be read).</summary>
    public static ImageSource? LoadCover(string? path, int width = 160)
    {
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;          // the file stays free (the export copies it)
            img.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            img.DecodePixelWidth = width;
            img.UriSource = new Uri(path);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch { return null; }
    }

    /// <summary>The title of a song.ini, or the folder name («Artista - Título») split in two.</summary>
    public static (string Title, string Artist) Names(SongIni? ini, string folder)
    {
        var title = ini?.Get("name")?.Trim() ?? "";
        var artist = ini?.Get("artist")?.Trim() ?? "";
        if (title.Length == 0)
        {
            var name = Path.GetFileName(folder.TrimEnd('\\', '/'));
            var dash = name.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0 && artist.Length == 0) { artist = name[..dash].Trim(); title = name[(dash + 3)..].Trim(); }
            else title = name;
        }
        return (title, artist);
    }

    public static string CharterOf(SongIni? ini) =>
        (ini?.Get("charter") ?? ini?.Get("frets") ?? "").Trim();

    // ── chips ─────────────────────────────────────────────────────────

    private static readonly InstrumentType[] Order = [InstrumentType.Guitar, InstrumentType.Bass, InstrumentType.Drums, InstrumentType.Keys];

    internal static string DiffName(Difficulty d) => d switch
    {
        Difficulty.Expert => L.T("Experto"),
        Difficulty.Hard => L.T("Difícil"),
        Difficulty.Medium => L.T("Medio"),
        _ => L.T("Fácil"),
    };

    /// <summary>
    /// The chips for these counts: per instrument, the difficulties with notes; the lead vocals and the
    /// harmonies. Instruments with no notes at all are left out (most songs don't chart every one).
    /// </summary>
    public static List<PartChip> Chips(IReadOnlyDictionary<InstrumentType, IReadOnlyDictionary<Difficulty, int>> instruments,
                                       int vocals, int harm2, int harm3)
    {
        var chips = new List<PartChip>();
        foreach (var inst in Order)
        {
            if (!instruments.TryGetValue(inst, out var byDiff)) continue;
            var have = Enum.GetValues<Difficulty>().Where(d => byDiff.TryGetValue(d, out var c) && c > 0).ToList();
            if (have.Count == 0) continue;
            var name = InstrumentMeta.DisplayName(inst);
            var tip = string.Join(" · ", Enum.GetValues<Difficulty>().Reverse()
                .Select(d => $"{DiffName(d)} {(byDiff.TryGetValue(d, out var c) ? c : 0)}"));
            chips.Add(have.Count == 4
                ? new PartChip(name, PartState.Done, tip)
                : have.Count == 1
                    ? new PartChip(L.F($"{name}: solo {DiffName(have[0])}"), PartState.Partial, L.X("{0} — faltan dificultades (Instrumentos → reducir)", tip))
                    : new PartChip(L.F($"{name}: {have.Count} de 4 dificultades"), PartState.Partial, tip));
        }
        chips.Add(vocals > 0
            ? new PartChip(L.F($"Voces · {vocals} notas"), PartState.Done)
            : new PartChip(L.T("Sin voces"), PartState.Missing, L.T("La canción no tiene notas en PART VOCALS")));
        if (harm2 > 0)
            chips.Add(new PartChip(harm3 > 0 ? L.T("Armonías V2 + V3") : L.T("Armonía V2"), PartState.Done,
                                   L.F($"V2 {harm2} notas") + (harm3 > 0 ? L.F($" · V3 {harm3} notas") : "")));
        return chips;
    }

    // ── reading a song from its files (recent list) ───────────────────

    /// <summary>Everything the start screen shows about the chart at <paramref name="midiPath"/>; null if it is gone.</summary>
    public static SongSummary? Read(string midiPath)
    {
        if (!File.Exists(midiPath)) return null;
        var folder = Path.GetDirectoryName(midiPath) ?? "";
        var ini = SongIni.TryLoad(folder);
        var (title, artist) = Names(ini, folder);
        var parts = new List<PartChip>();
        try { parts = ReadParts(midiPath); }
        catch { /* the card still shows the names */ }
        return new SongSummary
        {
            MidiPath = midiPath,
            Title = title,
            Artist = artist,
            Genre = ini?.Get("genre")?.Trim() ?? "",
            Year = ini?.Get("year")?.Trim() ?? "",
            Charter = CharterOf(ini),
            LengthMs = ini?.GetInt("song_length", 0) ?? 0,
            CoverPath = FindCover(folder),
            LastWrite = File.GetLastWriteTime(midiPath),
            Parts = parts,
        };
    }

    private static readonly Dictionary<string, InstrumentType> TrackInstrument = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PART GUITAR"] = InstrumentType.Guitar,
        ["PART BASS"] = InstrumentType.Bass,
        ["PART DRUMS"] = InstrumentType.Drums,
        ["PART KEYS"] = InstrumentType.Keys,
    };

    /// <summary>Counts notes per part straight from the MIDI (the base note of each difficulty row, like the game).</summary>
    private static List<PartChip> ReadParts(string midiPath)
    {
        // a copy in memory, opened with full sharing: the card never keeps the song's file busy
        byte[] bytes;
        using (var fs = new FileStream(midiPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
        }
        using var ms = new MemoryStream(bytes);
        var file = MidiFile.Read(ms, new ReadingSettings
        {
            TextEncoding = System.Text.Encoding.Latin1,
            InvalidChunkSizePolicy = InvalidChunkSizePolicy.Ignore,
            NotEnoughBytesPolicy = NotEnoughBytesPolicy.Ignore,
            NoHeaderChunkPolicy = NoHeaderChunkPolicy.Ignore,
            InvalidChannelEventParameterValuePolicy = InvalidChannelEventParameterValuePolicy.SnapToLimits,
            InvalidMetaEventParameterValuePolicy = InvalidMetaEventParameterValuePolicy.SnapToLimits,
            UnknownChunkIdPolicy = UnknownChunkIdPolicy.ReadAsUnknownChunk,
        });
        var inst = new Dictionary<InstrumentType, IReadOnlyDictionary<Difficulty, int>>();
        int vocals = 0, harm2 = 0, harm3 = 0;
        foreach (var track in file.GetTrackChunks())
        {
            var name = track.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text?.Trim() ?? "";
            if (name.Length == 0) continue;
            var notes = track.GetNotes();
            if (TrackInstrument.TryGetValue(name, out var it))
            {
                var counts = new Dictionary<Difficulty, int>();
                foreach (var d in Enum.GetValues<Difficulty>())
                {
                    int lo = d switch { Difficulty.Expert => 96, Difficulty.Hard => 84, Difficulty.Medium => 72, _ => 60 };
                    int hi = lo + (it == InstrumentType.Drums ? 5 : 4);
                    counts[d] = notes.Count(n => n.NoteNumber >= lo && n.NoteNumber <= hi);
                }
                inst[it] = counts;
            }
            else
            {
                int sung = notes.Count(n => n.NoteNumber >= 36 && n.NoteNumber <= 84);
                if (name.Equals("PART VOCALS", StringComparison.OrdinalIgnoreCase)) vocals = sung;
                else if (name.Equals("HARM2", StringComparison.OrdinalIgnoreCase)) harm2 = sung;
                else if (name.Equals("HARM3", StringComparison.OrdinalIgnoreCase)) harm3 = sung;
                else if (name.Equals("HARM1", StringComparison.OrdinalIgnoreCase) && vocals == 0) vocals = sung;
            }
        }
        return Chips(inst, vocals, harm2, harm3);
    }

    /// <summary>«hoy», «ayer», «hace 3 días», «12 nov».</summary>
    public static string Ago(DateTime when, DateTime? now = null)
    {
        var today = (now ?? DateTime.Now).Date;
        var days = (today - when.Date).Days;
        return days <= 0 ? L.T("hoy")
             : days == 1 ? L.T("ayer")
             : days < 7 ? L.F($"hace {days} días")
             : when.ToString("d MMM", new System.Globalization.CultureInfo("es-ES"));
    }

    public static string FormatLength(double ms) =>
        ms <= 0 ? "" : $"{(int)(ms / 60000)}:{(int)(ms / 1000) % 60:D2}";
}
