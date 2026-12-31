using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;

namespace MidiLyricEditor.Services;

/// <summary>What the library check can find in a song. The order is the one of the «Qué falla» filter.</summary>
public enum LibraryProblem
{
    Unplayable, BadAudio, FairAudio, LateNotes, Difficulties, NoExpert, NoStarPower,
    NoCover, PoorCover, HeavyCover, Metadata, Opus, Duplicate,
    LosslessAudio, HighBitrate, Video, Leftovers,
}

/// <summary>One finding; <see cref="Files"/> are the ones it is about and <see cref="SavingBytes"/> what solving it would free.</summary>
public sealed record LibraryIssue(LibraryProblem Kind, CheckLevel Level, string Text, long SavingBytes = 0, IReadOnlyList<string>? Files = null);

/// <summary>A song of the library with what was found in it (a row of the list).</summary>
public sealed class LibrarySong(string folder) : INotifyPropertyChanged
{
    private bool _selected;
    private string _status = "";
    private volatile IReadOnlyList<LibraryIssue> _issues = [];

    public string Folder { get; } = folder;
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    /// <summary>notes.mid or notes.chart (null = the song has no chart).</summary>
    public string? ChartPath { get; set; }
    public string? CoverPath { get; set; }
    public long Bytes { get; set; }
    public double LastNoteMs { get; set; }
    public double AudioMs { get; set; }
    /// <summary>«Guitarra 4/4 · Bajo 1/4…».</summary>
    public string Parts { get; set; } = "";
    public string CoverLabel { get; set; } = "";
    public AudioQualityReport? Quality { get; set; }
    public bool AudioDone { get; set; }

    public IReadOnlyList<LibraryIssue> Issues { get => _issues; set => _issues = value; }

    public bool Selected { get => _selected; set { _selected = value; Raise(); } }
    public string Status { get => _status; set { _status = value; Raise(); } }

    public bool Has(LibraryProblem kind) => _issues.Any(i => i.Kind == kind);
    public string Display => Artist.Length > 0 ? $"{Artist} - {Title}" : Title;
    public string AudioLabel => !AudioDone ? L.T("pendiente…") : Quality is not { } q ? "—"
        : q.Problems.Count > 0 ? (q.IsBad ? "⚠ " : "") + q.Summary : L.T("buena");
    public string SizeLabel => LibraryCheck.Mb(Bytes);
    public long SavingBytes => _issues.Sum(i => i.SavingBytes);
    public string SavingLabel => SavingBytes < 100_000 ? "" : "−" + LibraryCheck.Mb(SavingBytes);
    /// <summary>Everything the other columns do not say.</summary>
    public string OtherLabel => string.Join(" · ", _issues.Where(i => i.Kind is not (LibraryProblem.BadAudio or LibraryProblem.FairAudio)).Select(i => i.Text));
    public string Tip => _issues.Count == 0 ? Folder : string.Join("\n", _issues.Select(i => "• " + i.Text)) + "\n" + Folder;
    public CheckLevel? Worst => _issues.Count == 0 ? null : _issues.Min(i => i.Level);

    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// «Analizar una carpeta de canciones»: what is wrong with every song of a library, and what could be
/// smaller. It only reads. Two passes: <see cref="ReadFiles"/> (chart, cover, song.ini, sizes: quick) and
/// <see cref="ReadAudio"/> (decodes pieces of the audio; remembered between runs). <see cref="LibraryFix"/> solves.
/// </summary>
public static class LibraryCheck
{
    /// <summary>Where the files a fix takes out of the songs go: next to the library, same folders inside.</summary>
    public const string RemovedSuffix = " (quitado por el editor)";

    /// <summary>Below this many pixels a cover is a blur on the song list; below the second one it is only small.</summary>
    public const int PoorCoverPx = 200, SmallCoverPx = 400;
    public const long HeavyCoverBytes = 1_000_000;
    /// <summary>Compressed audio over this (kbps, stereo) can lose weight at the ≈160 the encoder writes.</summary>
    public const int HighKbps = 224, TargetKbps = 160;

    private static readonly string[] AudioExt = [".ogg", ".opus", ".mp3", ".wav", ".flac"];
    private static readonly string[] VideoExt = [".mp4", ".webm", ".avi", ".mpg", ".mpeg", ".ogv", ".mkv", ".mov", ".wmv"];
    /// <summary>Files other programs leave behind; no game reads them.</summary>
    private static readonly string[] JunkExt = [".sfk", ".bat", ".eof", ".xen", ".bak", ".backup", ".tmp"];

    public static string Mb(long bytes) => bytes >= 1_000_000_000
        ? (bytes / 1e9).ToString("0.0", Es) + " GB" : (bytes / 1e6).ToString(bytes < 10_000_000 ? "0.0" : "0", Es) + " MB";
    private static readonly CultureInfo Es = new("es-ES");

    // ── finding the songs ─────────────────────────────────────────────

    /// <summary>Every song folder of a tree: one with a chart, a song.ini or a song audio file. Songs have no songs inside.</summary>
    public static List<string> FindSongs(string root, CancellationToken ct = default)
    {
        var found = new List<string>();
        void Walk(string dir, int depth)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (IsSong(dir)) { found.Add(dir); return; }
                if (depth > 8) return;
                foreach (var sub in new DirectoryInfo(dir).GetDirectories().OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
                    if (!sub.Name.StartsWith('.') && !sub.Name.EndsWith(RemovedSuffix, StringComparison.OrdinalIgnoreCase)
                        && (sub.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) == 0)
                        Walk(sub.FullName, depth + 1);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Write($"library: {dir}: {ex.Message}"); }
        }
        Walk(root, 0);
        return found;
    }

    private static bool IsSong(string dir) =>
        PartImporter.ChartIn(dir) is not null || File.Exists(Path.Combine(dir, "song.ini"))
        || AudioExt.Any(e => File.Exists(Path.Combine(dir, "song" + e)));

    // ── first pass: files ─────────────────────────────────────────────

    public static LibrarySong ReadFiles(string folder)
    {
        var song = new LibrarySong(folder);
        ReadFiles(song);
        return song;
    }

    /// <summary>Chart, cover, song.ini and sizes. Leaves the audio findings of an earlier pass out.</summary>
    public static void ReadFiles(LibrarySong song)
    {
        var issues = new List<LibraryIssue>();
        var folder = song.Folder;
        var files = new DirectoryInfo(folder).GetFiles();
        song.Bytes = files.Sum(f => f.Length);
        song.AudioDone = false;
        song.Quality = null;

        var ini = SongIni.TryLoad(folder);
        (song.Title, song.Artist) = SongSummary.Names(ini, folder);
        song.Album = ini?.Get("album")?.Trim() ?? "";
        song.ChartPath = PartImporter.ChartIn(folder);

        var audio = files.Where(f => IsAudio(f.Name)).ToList();
        if (audio.Count == 0)
            issues.Add(new(LibraryProblem.Unplayable, CheckLevel.Error, L.T("no tiene audio")));
        else if (audio.All(f => Ext(f) == ".opus"))
            issues.Add(new(LibraryProblem.Opus, CheckLevel.Info, L.T("audio .opus: YARG lo toca, Clone Hero no; aquí no se puede medir (al abrirla en el editor se convierte)")));

        ReadChart(song, issues);
        ReadCover(song, issues);

        // song.ini: only what can be filled in with certainty
        var missing = new List<string>();
        if (ini is null) missing.Add(L.T("no hay song.ini"));
        else
        {
            if (string.IsNullOrWhiteSpace(ini.Get("name"))) missing.Add(L.T("título"));
            if (string.IsNullOrWhiteSpace(ini.Get("artist"))) missing.Add(L.T("artista"));
            if (ini.GetInt("song_length", 0) <= 0) missing.Add(L.T("duración"));
        }
        if (missing.Count > 0)
            issues.Add(new(LibraryProblem.Metadata, CheckLevel.Warning, ini is null ? L.T("no hay song.ini") : L.X("song.ini sin {0}", string.Join(", ", missing))));

        var video = files.Where(f => VideoExt.Contains(Ext(f))).ToList();
        if (video.Count > 0)
            issues.Add(new(LibraryProblem.Video, CheckLevel.Info, L.F($"video de fondo ({Mb(video.Sum(f => f.Length))})"), video.Sum(f => f.Length), Paths(video)));

        var junk = files.Where(f => JunkExt.Contains(Ext(f)) || song.ChartPath is not null && IsRockBandPackage(f)).ToList();
        if (junk.Count > 0)
            issues.Add(new(LibraryProblem.Leftovers, CheckLevel.Info,
                $"{(junk.Count == 1 ? L.F($"«{junk[0].Name}» no lo usa el juego") : L.F($"{junk.Count} archivos que el juego no usa"))} ({Mb(junk.Sum(f => f.Length))})",
                junk.Sum(f => f.Length), Paths(junk)));

        song.Issues = Sorted(issues);
    }

    private static List<string> Paths(IEnumerable<FileInfo> files) => files.Select(f => f.FullName).ToList();
    private static string Ext(FileInfo f) => f.Extension.ToLowerInvariant();
    private static List<LibraryIssue> Sorted(IEnumerable<LibraryIssue> issues) => issues.OrderBy(i => i.Level).ThenBy(i => i.Kind).ToList();

    private static bool IsAudio(string name) => AudioExt.Contains(Path.GetExtension(name).ToLowerInvariant())
        && !name.StartsWith("preview", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Rock Band package (CON / LIVE / PIRS) a chart was unpacked from: next to the unpacked song it is a second copy.</summary>
    private static bool IsRockBandPackage(FileInfo f)
    {
        if (f.Length < 500_000 || AudioExt.Contains(Ext(f)) || VideoExt.Contains(Ext(f)) || Ext(f) is ".mid" or ".chart" or ".png" or ".jpg") return false;
        try
        {
            Span<byte> head = stackalloc byte[4];
            using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            s.ReadExactly(head);
            return Encoding.ASCII.GetString(head) is "CON " or "LIVE" or "PIRS";
        }
        catch { return false; }
    }

    private static void ReadChart(LibrarySong song, List<LibraryIssue> issues)
    {
        song.Parts = "";
        song.LastNoteMs = 0;
        if (song.ChartPath is null) { issues.Add(new(LibraryProblem.Unplayable, CheckLevel.Error, L.T("no tiene chart (notes.mid o notes.chart)"))); return; }
        try
        {
            var (file, tracks, grid) = LoadChart(song.ChartPath);
            var parts = new List<string>();
            var lacking = new List<string>();
            foreach (var t in tracks)
            {
                var have = Enum.GetValues<Difficulty>().Where(d => t.NotesByDifficulty[d].Count > 0).ToList();
                if (have.Count == 0) continue;
                parts.Add($"{InstrumentMeta.DisplayName(t.Instrument)} {have.Count}/4");
                if (have.Count == 4) continue;
                if (!have.Contains(Difficulty.Expert))
                    issues.Add(new(LibraryProblem.NoExpert, CheckLevel.Warning, L.F($"{InstrumentMeta.DisplayName(t.Instrument)} no tiene Experto (ábrela y usa «Generar instrumentos con IA»: la hace desde el audio sin tocar lo que hay)")));
                else
                    lacking.Add($"{InstrumentMeta.DisplayName(t.Instrument)} ({string.Join(", ", DifficultyReducer.Lower.Except(have).Select(Spanish))})");
            }
            if (lacking.Count > 0) issues.Add(new(LibraryProblem.Difficulties, CheckLevel.Error, L.X("faltan dificultades: {0}", string.Join("; ", lacking))));

            var power = InstrumentCheck.Run(tracks, grid).Where(i => i.Kind == InstrumentCheck.NoStarPower)
                .Select(i => InstrumentMeta.DisplayName(i.Instrument)).Distinct().ToList();
            if (power.Count > 0) issues.Add(new(LibraryProblem.NoStarPower, CheckLevel.Info, L.X("sin Star Power: {0}", string.Join(", ", power))));

            int sung = 0;
            foreach (var chunk in file.GetTrackChunks())
            {
                var name = chunk.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text?.Trim() ?? "";
                bool vocals = name.Equals("PART VOCALS", StringComparison.OrdinalIgnoreCase);
                if (!vocals) continue;
                var notes = chunk.GetNotes().Where(n => (int)n.NoteNumber is >= 36 and <= 84).ToList();
                sung = notes.Count;
                if (sung > 0) song.LastNoteMs = MidiTime.TicksToMs(file.GetTempoMap(), notes.Max(n => n.Time));
            }
            if (sung > 0) parts.Add(L.T("Voces"));
            foreach (var n in tracks.SelectMany(t => t.NotesByDifficulty.Values).SelectMany(v => v))
                song.LastNoteMs = Math.Max(song.LastNoteMs, n.StartMs);
            song.Parts = string.Join(" · ", parts);
            if (parts.Count == 0) issues.Add(new(LibraryProblem.Unplayable, CheckLevel.Error, L.T("el chart no tiene notas")));
        }
        catch (Exception ex)
        {
            AppLog.Write($"library: {song.ChartPath}: {ex.Message}");
            issues.Add(new(LibraryProblem.Unplayable, CheckLevel.Error, L.T("el chart no se puede leer")));
        }
    }

    internal static (MidiFile File, List<InstrumentTrack> Tracks, TempoGrid Grid) LoadChart(string path)
    {
        var file = PartImporter.LoadSource(path);
        var tracks = PartImporter.Parts.Select(p => new InstrumentTrack(p.Inst)).ToList();
        InstrumentMidiParser.PopulateTracks(file, tracks);
        return (file, tracks, TempoGrid.FromTempoMap(file.GetTempoMap(), SongTimeEdit.LengthMs(file)));
    }

    private static string Spanish(Difficulty d) => d switch
    { Difficulty.Expert => L.T("Experto"), Difficulty.Hard => L.T("Difícil"), Difficulty.Medium => L.T("Medio"), _ => L.T("Fácil") };

    private static void ReadCover(LibrarySong song, List<LibraryIssue> issues)
    {
        song.CoverPath = SongSummary.FindCover(song.Folder);
        song.CoverLabel = L.T("falta");
        if (song.CoverPath is not { } path) { issues.Add(new(LibraryProblem.NoCover, CheckLevel.Warning, L.T("sin carátula"))); return; }
        if (CoverSize(path) is not { } size)
        {
            song.CoverLabel = L.T("ilegible");
            issues.Add(new(LibraryProblem.PoorCover, CheckLevel.Warning, L.T("la carátula no se puede leer")));
            return;
        }
        song.CoverLabel = $"{size.W}×{size.H}";
        int small = Math.Min(size.W, size.H);
        if (small < SmallCoverPx)
            issues.Add(new(LibraryProblem.PoorCover, small < PoorCoverPx ? CheckLevel.Warning : CheckLevel.Info,
                           L.F($"carátula {(small < PoorCoverPx ? L.T("de muy poca calidad") : L.T("pequeña"))} ({size.W}×{size.H})")));
        else if (Math.Max(size.W, size.H) > small * 1.2)
            issues.Add(new(LibraryProblem.PoorCover, CheckLevel.Info, L.F($"la carátula no es cuadrada ({size.W}×{size.H}): el juego la deforma o la recorta")));
        long bytes = new FileInfo(path).Length;
        if (bytes > HeavyCoverBytes)
            issues.Add(new(LibraryProblem.HeavyCover, CheckLevel.Info, L.F($"carátula muy pesada ({Mb(bytes)})"), bytes - 250_000, [path]));
    }

    /// <summary>Pixels of an image, from its header (null = cannot be read).</summary>
    public static (int W, int H)? CoverSize(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var frame = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch { return null; }
    }

    // ── second pass: audio ────────────────────────────────────────────

    /// <summary>
    /// Quality, length and weight of the audio. Of a song in stems the three biggest files are heard and judged
    /// together: a bass alone has no treble and a guitar alone may sit on one side, and neither is a fault.
    /// </summary>
    public static void ReadAudio(LibrarySong song, LibraryAudioCache? cache = null, CancellationToken ct = default)
    {
        var issues = song.Issues.Where(i => i.Kind is not (LibraryProblem.BadAudio or LibraryProblem.FairAudio or LibraryProblem.LateNotes
                                                          or LibraryProblem.LosslessAudio or LibraryProblem.HighBitrate)).ToList();
        var files = new DirectoryInfo(song.Folder).GetFiles().Where(f => IsAudio(f.Name) && Ext(f) != ".opus").ToList();
        bool stems = files.Count + Directory.GetFiles(song.Folder, "*.opus").Length > 1;
        var heard = new List<(FileInfo File, AudioQualityReport Q)>();
        foreach (var f in files.Where(f => !f.Name.StartsWith("crowd", StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f.Length).Take(3))
        {
            ct.ThrowIfCancellationRequested();
            heard.Add((f, cache?.Get(f) ?? Analyze(f, cache)));
        }
        song.AudioDone = true;
        song.Quality = null;
        song.AudioMs = 0;
        if (heard.Count > 0)
        {
            var q = song.Quality = stems ? Together(heard.Select(h => h.Q).ToList()) : heard[0].Q;
            song.AudioMs = heard.Max(h => h.Q.DurationMs);
            if (q.Problems.Count > 0)
                issues.Add(new(q.IsBad ? LibraryProblem.BadAudio : LibraryProblem.FairAudio, q.IsBad ? CheckLevel.Error : CheckLevel.Warning, "audio: " + q.Summary));
            if (song.AudioMs > 0 && song.LastNoteMs > song.AudioMs + 1000)
                issues.Add(new(LibraryProblem.LateNotes, CheckLevel.Error,
                    L.F($"hay notas hasta {MidiLyricService.FormatMs(song.LastNoteMs)} y el audio acaba en {MidiLyricService.FormatMs(song.AudioMs)}")));

            var lossless = files.Where(f => Ext(f) is ".wav" or ".flac").ToList();
            if (lossless.Count > 0)
            {
                long left = (long)(lossless.Count * song.AudioMs / 1000 * TargetKbps * 125);
                long saving = lossless.Sum(f => f.Length) - left;
                if (saving > 0)
                    issues.Add(new(LibraryProblem.LosslessAudio, CheckLevel.Info, L.F($"audio sin comprimir ({Mb(lossless.Sum(f => f.Length))})"), saving, Paths(lossless)));
            }
            // the stems that were not heard last as long as the others: their size says their bitrate
            var fat = files.Where(f => Ext(f) is ".ogg" or ".mp3")
                .Select(f => (File: f, Kbps: heard.FirstOrDefault(h => h.File == f).Q is { } known ? known.Channels <= 2 ? Stereo(known) : 0
                                             : song.AudioMs > 0 ? (int)(f.Length * 8 / song.AudioMs) : 0))
                .Where(f => f.Kbps >= HighKbps).ToList();
            if (fat.Count > 0)
                issues.Add(new(LibraryProblem.HighBitrate, CheckLevel.Info, L.F($"audio a {fat.Max(f => f.Kbps)} kbps"),
                    fat.Sum(f => (long)(f.File.Length * (1 - TargetKbps / (double)f.Kbps))), Paths(fat.Select(f => f.File))));
        }
        song.Issues = Sorted(issues);
    }

    private static int Stereo(AudioQualityReport q) => q.Kbps * 2 / Math.Max(1, q.Channels);

    private static AudioQualityReport Analyze(FileInfo f, LibraryAudioCache? cache)
    {
        var q = AudioQuality.Analyze(f.FullName);
        cache?.Put(f, q);
        return q;
    }

    /// <summary>The stems as the one song they make: the best treble, the worst clipping, the volume of the sum.</summary>
    internal static AudioQualityReport Together(IReadOnlyList<AudioQualityReport> stems)
    {
        // a silent stem (a part that does not play) says nothing
        var live = stems.Where(q => q.SampleRate > 0 && q.RmsDb > -60).ToList();
        if (live.Count == 0)
            return new AudioQualityReport { Level = AudioQualityLevel.Bad, Problems = [stems.All(q => q.SampleRate == 0) ? L.T("no se puede leer el audio") : L.T("el audio está en silencio")] };
        var best = live.MaxBy(q => q.CutoffHz ?? q.SampleRate / 2.0)!;
        double rms = 10 * Math.Log10(live.Sum(q => Math.Pow(10, q.RmsDb / 10)));
        double clip = live.Max(q => q.ClippedShare);
        var bad = new List<string>();
        var fair = new List<string>();
        if (stems.Any(q => q.SampleRate == 0)) bad.Add(L.T("una de las pistas no se puede leer"));
        if (best.SampleRate < 32_000) bad.Add(L.F($"frecuencia de muestreo baja ({best.SampleRate / 1000.0:0.#} kHz)"));
        else if (best.CutoffHz is { } c && c < AudioQuality.FairCutoffHz)
            (c < AudioQuality.BadCutoffHz ? bad : fair).Add(L.F($"agudos cortados en {c / 1000:0.#} kHz"));
        if (clip > 0.01) bad.Add(L.F($"una pista está saturada ({clip * 100:0.#} % de muestras al máximo)"));
        if (rms < -35) bad.Add(L.F($"volumen muy bajo ({rms:0} dB)"));
        else if (rms < -28) fair.Add(L.F($"volumen bajo ({rms:0} dB)"));
        return new AudioQualityReport
        {
            Level = bad.Count > 0 ? AudioQualityLevel.Bad : fair.Count > 0 ? AudioQualityLevel.Fair : AudioQualityLevel.Good,
            Problems = [.. bad, .. fair],
            SampleRate = best.SampleRate, Channels = best.Channels, DurationMs = live.Max(q => q.DurationMs),
            Kbps = live.Sum(q => q.Kbps), CutoffHz = best.CutoffHz, ClippedShare = clip, RmsDb = rms,
        };
    }

    // ── across songs ──────────────────────────────────────────────────

    /// <summary>Marks the songs whose artist and title are the same as another one's.</summary>
    public static void MarkDuplicates(IEnumerable<LibrarySong> songs)
    {
        foreach (var group in songs.Where(s => s.Title.Length > 0).GroupBy(s => Key(s.Artist) + "|" + Key(s.Title)))
        {
            var list = group.ToList();
            foreach (var s in list)
            {
                var issues = s.Issues.Where(i => i.Kind != LibraryProblem.Duplicate).ToList();
                if (list.Count > 1)
                    issues.Add(new(LibraryProblem.Duplicate, CheckLevel.Info,
                        L.X("repetida: también en {0}", string.Join(", ", list.Where(o => o != s).Select(o => $"«{Path.GetFileName(o.Folder)}»").Take(3)))));
                s.Issues = Sorted(issues);
            }
        }
    }

    /// <summary>Lower case, no accents, letters and digits only.</summary>
    internal static string Key(string text) => new(text.Normalize(NormalizationForm.FormD)
        .Where(c => char.IsLetterOrDigit(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
        .Select(char.ToLowerInvariant).ToArray());
}

/// <summary>What was measured of each audio file, so the second look at a library takes seconds.</summary>
public sealed class LibraryAudioCache
{
    /// <summary>Part of the key: raise it when <see cref="AudioQuality"/> measures something differently.</summary>
    private const int Version = 1;
    private readonly string _path;
    private readonly ConcurrentDictionary<string, AudioQualityReport> _known;

    public LibraryAudioCache(string? path = null)
    {
        _path = path ?? Path.Combine(AppPaths.DataDir, "analisis-audio.json");
        try { _known = new(JsonSerializer.Deserialize<Dictionary<string, AudioQualityReport>>(File.ReadAllText(_path)) ?? []); }
        catch { _known = new(); }
    }

    private static string KeyOf(FileInfo f) => $"{Version}|{f.FullName.ToLowerInvariant()}|{f.Length}|{f.LastWriteTimeUtc.Ticks}";
    public AudioQualityReport? Get(FileInfo f) => _known.GetValueOrDefault(KeyOf(f));
    public void Put(FileInfo f, AudioQualityReport q) { if (q.SampleRate > 0) _known[KeyOf(f)] = q; }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(new Dictionary<string, AudioQualityReport>(_known)));
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (Exception ex) { AppLog.Write("library cache: " + ex.Message); }
    }
}
