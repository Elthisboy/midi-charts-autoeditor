using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Melanchall.DryWetMidi.Core;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>
/// Solves what <see cref="LibraryCheck"/> found, one kind at a time and only the kinds asked for. Nothing is
/// deleted: a file that leaves a song is moved to a folder next to the library, and a chart that
/// changes keeps its earlier versions in the editor's history.
/// </summary>
public sealed partial class LibraryFix(string root)
{
    /// <summary>The kinds that can be solved here, in the order they are done.</summary>
    public static readonly LibraryProblem[] Kinds =
    [
        LibraryProblem.Difficulties, LibraryProblem.NoStarPower, LibraryProblem.NoCover, LibraryProblem.PoorCover, LibraryProblem.HeavyCover,
        LibraryProblem.LosslessAudio, LibraryProblem.HighBitrate, LibraryProblem.Video, LibraryProblem.Leftovers, LibraryProblem.Metadata,
    ];

    private readonly string _root = Path.GetFullPath(root).TrimEnd('\\', '/');

    /// <summary>Asks for a cover (artist, title, album) → image bytes, or null when there is none for sure.</summary>
    public Func<LibrarySong, CancellationToken, Task<byte[]?>> FindCover { get; init; } = CoverSearch.FindAsync;

    /// <summary>Where the removed files go: «Songs (quitado por el editor)», with the same folders inside.</summary>
    public string RemovedFolder => Path.GetDirectoryName(_root) is { } parent
        ? Path.Combine(parent, Path.GetFileName(_root) + LibraryCheck.RemovedSuffix)
        : Path.Combine(_root + "\\", "canciones" + LibraryCheck.RemovedSuffix);

    /// <summary>Solves the chosen kinds in one song; what each one did (or why it could not), in words.</summary>
    public async Task<List<string>> ApplyAsync(LibrarySong song, IReadOnlyCollection<LibraryProblem> kinds, CancellationToken ct = default)
    {
        var done = new List<string>();
        foreach (var kind in Kinds.Where(k => kinds.Contains(k) && song.Has(k)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var said = kind switch
                {
                    LibraryProblem.Difficulties => FixChart(song, InstrumentCheck.Empty),
                    LibraryProblem.NoStarPower => FixChart(song, InstrumentCheck.NoStarPower),
                    LibraryProblem.NoCover or LibraryProblem.PoorCover => await NewCoverAsync(song, ct),
                    LibraryProblem.HeavyCover => ShrinkCover(song),
                    LibraryProblem.LosslessAudio or LibraryProblem.HighBitrate => await Task.Run(() => Compress(song, kind, ct), ct),
                    LibraryProblem.Video or LibraryProblem.Leftovers => MoveOut(song, kind),
                    _ => FillIni(song),
                };
                done.Add(said);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Error($"library fix {kind}: {song.Folder}", ex);
                done.Add("⚠ " + ex.Message);
            }
        }
        return done;
    }

    // ── chart ─────────────────────────────────────────────────────────

    private static string FixChart(LibrarySong song, string kind)
    {
        if (song.ChartPath is not { } path || ChartFile.IsChartFile(path))
            return L.T("⚠ solo tiene notes.chart: ábrela en el editor para arreglar el chart");
        var (file, tracks, grid) = LibraryCheck.LoadChart(path);
        int Filled() => tracks.Sum(t => t.NotesByDifficulty.Values.Count(n => n.Count > 0));
        int before = Filled();
        InstrumentCheck.Fix(tracks, grid, 0, [kind]);
        int made = Filled() - before;
        if (kind == InstrumentCheck.Empty && made == 0) return L.T("no se pudo crear ninguna dificultad");
        InstrumentMidiParser.ApplyTracks(file, tracks.Where(t => t.NotesByDifficulty.Values.Any(n => n.Count > 0)));
        MidiLyricService.PinTrackNames(file);
        if (SongVersions.Snapshot(path) is null) throw new IOException(L.T("no se pudo guardar una copia del chart: no se toca"));
        var temp = path + ".tmp";
        try
        {
            file.Write(temp, overwriteFile: true, settings: MidiLyricService.WritingSettings);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
        SongVersions.Snapshot(path);
        return kind == InstrumentCheck.Empty ? made == 1 ? L.T("1 dificultad creada desde Experto") : L.F($"{made} dificultades creadas desde Experto") : L.T("Star Power añadido");
    }

    // ── files that leave ──────────────────────────────────────────────

    private string MoveOut(LibrarySong song, LibraryProblem kind)
    {
        var files = song.Issues.Where(i => i.Kind == kind).SelectMany(i => i.Files ?? []).Where(File.Exists).ToList();
        long bytes = files.Sum(f => new FileInfo(f).Length);
        foreach (var f in files) Remove(f);
        return $"{(files.Count == 1 ? L.T("1 archivo apartado") : L.F($"{files.Count} archivos apartados"))} ({LibraryCheck.Mb(bytes)})";
    }

    /// <summary>Moves a file of the library to <see cref="RemovedFolder"/>; returns where it is now.</summary>
    private string Remove(string file)
    {
        var target = Path.Combine(RemovedFolder, Path.GetRelativePath(_root, file) is var rel && rel.StartsWith("..") ? Path.GetFileName(file) : rel);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var free = target;
        for (int i = 2; File.Exists(free); i++)
            free = Path.Combine(Path.GetDirectoryName(target)!, $"{Path.GetFileNameWithoutExtension(target)}-{i}{Path.GetExtension(target)}");
        File.Move(file, free);
        return free;
    }

    /// <summary>Puts <paramref name="made"/> in the song in place of <paramref name="old"/>; if that fails the old files come back.</summary>
    private void Swap(IReadOnlyList<string> old, string made, string target)
    {
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var f in old) moved.Add((f, Remove(f)));
            File.Move(made, target);
        }
        catch
        {
            foreach (var (from, to) in moved) if (!File.Exists(from)) File.Move(to, from);
            throw;
        }
    }

    // ── audio ─────────────────────────────────────────────────────────

    private string Compress(LibrarySong song, LibraryProblem kind, CancellationToken ct)
    {
        long before = 0, after = 0;
        int count = 0, kept = 0;
        foreach (var source in song.Issues.Where(i => i.Kind == kind).SelectMany(i => i.Files ?? []).Where(File.Exists).ToList())
        {
            var target = Path.ChangeExtension(source, ".ogg");
            if (File.Exists(target) && !target.Equals(source, StringComparison.OrdinalIgnoreCase)) { kept++; continue; }
            using (var r = AudioEdit.OpenReader(source))
                if (r.WaveFormat.Channels > 2) { kept++; continue; }    // several stems in one file: leave it
            var made = Path.Combine(Path.GetTempPath(), $"mle-{Guid.NewGuid():N}.ogg");
            try
            {
                AudioEdit.Run(new AudioEditOptions { Source = source, Destination = made, FadeInMs = 0 }, null, ct);
                long was = new FileInfo(source).Length, now = new FileInfo(made).Length;
                if (now > was * 0.9) { kept++; continue; }              // not worth another encode
                CheckSame(source, made, ct);
                Swap([source], made, target);
                before += was; after += now; count++;
            }
            finally { File.Delete(made); }
        }
        return count == 0 ? L.T("el audio se queda igual: no se ganaba tamaño")
            : L.X("audio comprimido: {0} → {1}{2}", LibraryCheck.Mb(before), LibraryCheck.Mb(after), kept > 0 ? L.F($" ({kept} sin cambios)") : "");
    }

    /// <summary>The new file has to last the same and sound at the same moment, or the chart would lose the sync.</summary>
    private static void CheckSame(string source, string made, CancellationToken ct)
    {
        double a = AudioEdit.TryDurationMs(source) ?? 0, b = AudioEdit.TryDurationMs(made) ?? 0;
        // Media Foundation gives whole seconds for .flac
        double slack = Path.GetExtension(source).Equals(".flac", StringComparison.OrdinalIgnoreCase) ? 1100 : 60;
        if (b <= 0 || Math.Abs(a - b) > slack) throw new InvalidOperationException(L.F($"el audio comprimido no dura lo mismo ({a:0} y {b:0} ms): no se cambia"));
        var m = RecordingMatch.Compare(AudioAlign.Envelope([source]), AudioAlign.Envelope([made]), ct);
        if (m.Kind is RecordingKind.Same && (Math.Abs(m.OffsetMs) > 5 || Math.Abs(m.Speed - 1) > 1e-4) || m.Kind == RecordingKind.Edited)
            throw new InvalidOperationException(L.T("el audio comprimido no quedaba sincronizado: no se cambia"));
    }

    // ── cover ─────────────────────────────────────────────────────────

    private async Task<string> NewCoverAsync(LibrarySong song, CancellationToken ct)
    {
        var bytes = await FindCover(song, ct);
        if (bytes is null) return L.T("no se encontró una carátula segura para esta canción");
        var made = Path.Combine(Path.GetTempPath(), $"mle-{Guid.NewGuid():N}.jpg");
        try
        {
            await File.WriteAllBytesAsync(made, bytes, ct);
            if (LibraryCheck.CoverSize(made) is not { } now) return L.T("la carátula descargada no se puede leer");
            var was = song.CoverPath is { } p ? LibraryCheck.CoverSize(p) : null;
            if (was is { } w && Math.Min(now.W, now.H) <= Math.Min(w.W, w.H)) return L.T("la carátula encontrada no es mejor que la que tiene");
            Swap(Covers(song.Folder), made, Path.Combine(song.Folder, "album.jpg"));
            return L.F($"carátula nueva ({now.W}×{now.H})");
        }
        finally { File.Delete(made); }
    }

    private string ShrinkCover(LibrarySong song)
    {
        if (song.CoverPath is not { } path || !File.Exists(path) || new FileInfo(path).Length <= LibraryCheck.HeavyCoverBytes) return L.T("la carátula ya no pesa");
        var made = Path.Combine(Path.GetTempPath(), $"mle-{Guid.NewGuid():N}.jpg");
        try
        {
            BitmapSource image;
            using (var s = File.OpenRead(path))
                image = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            double scale = Math.Min(1, 1024.0 / Math.Max(image.PixelWidth, image.PixelHeight));
            if (scale < 1) image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            var enc = new JpegBitmapEncoder { QualityLevel = 90 };
            enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0)));
            using (var s = File.Create(made)) enc.Save(s);
            long was = new FileInfo(path).Length, now = new FileInfo(made).Length;
            if (now > was * 0.9) return L.T("la carátula se queda igual: no se ganaba tamaño");
            Swap(Covers(song.Folder), made, Path.Combine(song.Folder, "album.jpg"));
            return L.F($"carátula: {LibraryCheck.Mb(was)} → {LibraryCheck.Mb(now)}");
        }
        finally { File.Delete(made); }
    }

    /// <summary>Every album.* image: the game looks for them in its own order, so none of the old ones may stay.</summary>
    private static List<string> Covers(string folder) => Directory.GetFiles(folder, "album.*")
        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp").ToList();

    // ── song.ini ──────────────────────────────────────────────────────

    private static string FillIni(LibrarySong song)
    {
        var path = Path.Combine(song.Folder, "song.ini");
        // a song.ini that is there but cannot be read is not the same as none: do not write over it
        var ini = File.Exists(path) ? SongIni.Load(path) : new SongIni();
        var set = new List<string>();
        void Fill(string key, string name, string value)
        {
            if (!string.IsNullOrWhiteSpace(ini.Get(key)) && !(key == "song_length" && ini.GetInt(key, 0) <= 0) || value.Length == 0) return;
            ini.Set(key, value);
            set.Add(name);
        }
        Fill("name", L.T("título"), song.Title);
        Fill("artist", L.T("artista"), song.Artist);
        if (ini.GetInt("song_length", 0) <= 0 && SongExporter.SongLengthMs(song.Folder) is { } ms) Fill("song_length", L.T("duración"), ms.ToString());
        if (set.Count == 0) return L.T("song.ini: falta un dato que solo puedes escribir tú (Datos de la canción)");
        ini.Save(path);
        return "song.ini: " + string.Join(", ", set);
    }
}

/// <summary>
/// The cover of a song from Deezer's public search (no account). Only the artist, the title and the album are sent, and
/// only when the user asks for covers. A result counts when both artist and title are the same.
/// </summary>
public static partial class CoverSearch
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly SemaphoreSlim Gate = new(1);
    private static DateTime _last;

    public static async Task<byte[]?> FindAsync(LibrarySong song, CancellationToken ct)
    {
        if (song.Artist.Length == 0 || song.Title.Length == 0) return null;
        string Clean(string s) => s.Replace('"', ' ');
        // the exact search comes back empty for some well-known songs that the free one finds
        foreach (var query in new[] { $"artist:\"{Clean(song.Artist)}\" track:\"{Clean(Bare(song.Title))}\"", $"{Clean(song.Artist)} {Clean(Bare(song.Title))}" })
        {
            var json = await GetAsync("https://api.deezer.com/search?limit=25&q=" + Uri.EscapeDataString(query), ct);
            if (Pick(System.Text.Encoding.UTF8.GetString(json), song.Artist, song.Title, song.Album, song.AudioMs) is { } url)
                return await GetAsync(url, ct);
        }
        return null;
    }

    /// <summary>At most one request every 150 ms (the service allows 50 every 5 s).</summary>
    private static async Task<byte[]> GetAsync(string url, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var wait = _last.AddMilliseconds(150) - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            try { return await Http.GetByteArrayAsync(url, ct); }
            catch (HttpRequestException ex) { throw new InvalidOperationException(L.X("no se pudo buscar la carátula (¿hay conexión?): {0}", ex.Message), ex); }
            finally { _last = DateTime.UtcNow; }
        }
        finally { Gate.Release(); }
    }

    /// <summary>«Take On Me (2x Bass Pedal)» → «Take On Me»: what charts add in brackets is not in the title.</summary>
    internal static string Bare(string title) => Brackets().Replace(title, " ").Trim() is { Length: > 0 } t ? t : title;

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]")] private static partial Regex Brackets();
    [GeneratedRegex(@"\b(live|unplugged|en vivo|en directo|karaoke|tribute|cover|remix|instrumental)\b", RegexOptions.IgnoreCase)] private static partial Regex OtherVersion();

    /// <summary>The cover url of the right record: the album the song.ini names first, then the closest length.</summary>
    internal static string? Pick(string json, string artist, string title, string album, double audioMs)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return null;
        string wantArtist = LibraryCheck.Key(artist), wantTitle = LibraryCheck.Key(Bare(title)), wantAlbum = LibraryCheck.Key(Bare(album));
        string? best = null;
        double top = double.MaxValue;
        foreach (var t in data.EnumerateArray())
        {
            string name = t.GetProperty("title").GetString() ?? "";
            var a = t.GetProperty("album");
            string record = a.GetProperty("title").GetString() ?? "";
            if (LibraryCheck.Key(t.GetProperty("artist").GetProperty("name").GetString() ?? "") != wantArtist) continue;
            if (LibraryCheck.Key(Bare(name)) != wantTitle) continue;
            bool sameAlbum = wantAlbum.Length > 0 && LibraryCheck.Key(Bare(record)) == wantAlbum;
            if (!sameAlbum && OtherVersion().IsMatch(name + " " + record) && !OtherVersion().IsMatch(title + " " + album)) continue;
            if (a.GetProperty("cover_xl").GetString() is not { Length: > 0 } url) continue;
            double score = (sameAlbum ? 0 : 1e6) + (audioMs > 0 ? Math.Abs(t.GetProperty("duration").GetDouble() - audioMs / 1000) : 0);
            if (score < top) (top, best) = (score, url);
        }
        return best;
    }
}
