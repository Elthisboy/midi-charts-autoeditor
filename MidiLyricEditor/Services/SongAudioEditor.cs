using System.IO;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace MidiLyricEditor.Services;

/// <summary>Swap the song's audio for another recording of the same song.</summary>
public sealed class ReplaceAudioOptions
{
    public required string Folder { get; init; }
    public required string MidiPath { get; init; }

    /// <summary>The new file (.ogg, .mp3, .wav, .flac, .m4a…).</summary>
    public required string NewAudio { get; init; }

    /// <summary>How much later the music starts in the new file than in the current one.</summary>
    public double OffsetMs { get; init; }

    /// <summary>
    /// true = move the chart and leave the new file exactly as it is (nothing is re-encoded when it
    /// is already a format the game plays); false = cut or pad the new audio and leave the chart.
    /// </summary>
    public bool MoveChart { get; init; }

    /// <summary>
    /// How much faster than normal the new audio has to be played to run like the old one (1 = the same
    /// speed). Moving the chart, its tempo follows the new audio instead and the file is left alone.
    /// </summary>
    public double Speed { get; init; } = 1.0;

    /// <summary>
    /// The user saw the warning and wants it anyway: a recording that does not match, or a shift that
    /// is not the one measured. Without it nothing is replaced in those cases.
    /// </summary>
    public bool Force { get; init; }

    public float Quality { get; init; } = AudioEdit.MaxQuality;

    /// <summary>Write .wav instead of .ogg: no re-compression at all, at the cost of size.</summary>
    public bool Lossless { get; init; }
}

/// <summary>Cut the intro and/or the ending of a song: audio and chart together.</summary>
public sealed class TrimSongOptions
{
    public required string Folder { get; init; }
    public required string MidiPath { get; init; }

    /// <summary>Time cut from the beginning (0 = keep it).</summary>
    public double StartMs { get; init; }

    /// <summary>The song ends here (null = keep the ending).</summary>
    public double? EndMs { get; init; }

    public bool SnapToBar { get; init; } = true;

    /// <summary>Fade at the new ending so the song does not stop dead.</summary>
    public double FadeOutMs { get; init; } = 1200;

    public float Quality { get; init; } = AudioEdit.MaxQuality;

    /// <summary>Write .wav instead of .ogg: no re-compression at all, at the cost of size.</summary>
    public bool Lossless { get; init; }
}

public sealed class SongEditReport
{
    public List<string> Lines { get; } = [];
    public double NewLengthMs { get; set; }
    public double OldLengthMs { get; set; }
    public string BackupFolder { get; set; } = "";
    public SongTimeEditReport? Chart { get; set; }

    /// <summary>How the chart sits on the new audio, measured before anything is replaced (null = could not be measured).</summary>
    public SyncCheck? Sync { get; set; }

    public string Summary
    {
        get
        {
            var parts = new List<string> { $"{Fmt(OldLengthMs)} → {Fmt(NewLengthMs)}" };
            if (Chart is { } chart && chart.Text != "sin cambios") parts.Add(chart.Text);
            if (Sync is { } sync) parts.Add(sync.Text);
            if (BackupFolder.Length > 0) parts.Add(L.F($"copia en {BackupFolder}"));
            return string.Join("  ·  ", parts);
        }
    }

    public static string Fmt(double ms) => $"{(int)(ms / 60000)}:{(int)(ms / 1000) % 60:00}";
}

/// <summary>Chart against audio after the change: how far each third of the song is from where it was (ms; + = the chart is late).</summary>
public sealed record SyncCheck(double StartMs, double MiddleMs, double EndMs)
{
    /// <summary>Beyond this the notes are felt off the music.</summary>
    public const double MaxErrorMs = 30;
    public double Worst => new[] { StartMs, MiddleMs, EndMs }.Max(Math.Abs);
    public bool Ok => Worst <= MaxErrorMs;
    public string Text => Ok
        ? L.F($"sincronía comprobada (error máximo {Worst:0} ms)")
        : L.F($"desincronizado: {StartMs:+0;-0;0} ms al principio, {MiddleMs:+0;-0;0} ms en medio, {EndMs:+0;-0;0} ms al final");
}

/// <summary>
/// Whole-song audio surgery: replacing the audio with a better copy and cutting the intro or the
/// ending. Both jobs move the audio and the chart the same amount, so the notes keep falling on the
/// music; the files that get replaced are never deleted, they move into a backup subfolder.
///
/// Order of work: the chart is edited in memory first (it decides the exact cut, which lands on a
/// bar line), then every audio file is written to a temporary folder, and only when all of that
/// worked do the old files move aside and the new ones take their place.
/// </summary>
public static class SongAudioEditor
{
    /// <summary>How the messages name the place the replaced files end up (the song's data folder, see <see cref="SongData"/>).</summary>
    public static string BackupFolder => L.T("«original», en los datos del editor (Archivo → Abrir los datos del editor de esta canción)");

    /// <summary>Audio in the song folder that is part of the song (a preview clip is not).</summary>
    public static List<string> SongAudio(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.GetFiles(folder)
            .Where(f => new[] { ".ogg", ".mp3", ".wav" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .Where(f => !Path.GetFileNameWithoutExtension(f).StartsWith("preview", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Audio files the song folder has that cannot be read here (.opus has to be converted first).</summary>
    public static List<string> Unreadable(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.opus").ToList()
            : [];

    public static Task<SongEditReport> TrimAsync(TrimSongOptions o, IProgress<string>? log = null, CancellationToken ct = default)
        => Task.Run(() => Trim(o, log, ct), ct);

    public static Task<SongEditReport> ReplaceAudioAsync(ReplaceAudioOptions o, IProgress<string>? log = null, CancellationToken ct = default)
        => Task.Run(() => Replace(o, log, ct), ct);

    // ── Trim ──────────────────────────────────────────────────────────

    private static SongEditReport Trim(TrimSongOptions o, IProgress<string>? log, CancellationToken ct)
    {
        var audio = SongAudio(o.Folder);
        if (audio.Count == 0) throw new InvalidOperationException(L.T("La canción no tiene audio (.ogg, .mp3 o .wav) que recortar."));
        if (o.StartMs <= 0.5 && o.EndMs is null) throw new InvalidOperationException(L.T("No hay nada que recortar: indica un corte al inicio o al final."));

        var report = new SongEditReport { OldLengthMs = audio.Select(a => AudioEdit.TryDurationMs(a) ?? 0).DefaultIfEmpty(0).Max() };

        // the chart decides the exact cut: it snaps to the bar and the audio follows it to the ms
        var file = MidiFile.Read(o.MidiPath, MidiLyricService.ReadingSettings);
        var edit = SongTimeEdit.Apply(file, new SongTimeEditOptions
        {
            CutStartMs = o.StartMs,
            CutEndMs = o.EndMs,
            SnapToBar = o.SnapToBar,
        });
        report.Chart = edit;
        log?.Report(L.F($"Chart: {edit.Text}"));

        var work = PrepareWork(o.Folder);
        double newLength = 0;
        List<string> moved;
        try
        {
            foreach (var source in audio)
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(work, Path.GetFileNameWithoutExtension(source) + OutputExtension(source, o.Lossless));
                log?.Report(L.F($"Recortando {Path.GetFileName(source)}…"));
                var result = AudioEdit.Run(new AudioEditOptions
                {
                    Source = source,
                    Destination = target,
                    StartMs = edit.CutStartMs,
                    EndMs = edit.CutEndMs,
                    FadeInMs = edit.CutStartMs > 1 ? 15 : 0,
                    FadeOutMs = edit.CutEndMs is not null ? o.FadeOutMs : 0,
                    Quality = o.Quality,
                    Speed = 1.0,
                }, null, ct);
                newLength = Math.Max(newLength, result.DurationMs);
                report.Lines.Add($"{Path.GetFileName(target)} · {SongEditReport.Fmt(result.DurationMs)} · {result.Bytes / 1048576.0:0.0} MB");
            }

            moved = SwapIn(o.Folder, audio, work, report, log);
        }
        finally { TryDelete(work); }

        SongData.RecordAudioChange(o.Folder, moved, o.MidiPath);
        FinishChart(file, o.MidiPath, newLength);
        UpdateIni(o.Folder, newLength, -edit.CutStartMs);
        report.NewLengthMs = newLength;
        log?.Report(L.F($"Listo: {report.Summary}"));
        return report;
    }

    // ── Replace the audio ─────────────────────────────────────────────

    private static SongEditReport Replace(ReplaceAudioOptions o, IProgress<string>? log, CancellationToken ct)
    {
        if (!File.Exists(o.NewAudio)) throw new InvalidOperationException(L.T("No existe el archivo de audio elegido."));
        if (!AudioEdit.CanRead(o.NewAudio))
            throw new InvalidOperationException(L.F($"No se puede leer {Path.GetExtension(o.NewAudio)}: usa .ogg, .mp3, .wav, .flac o .m4a."));

        var old = SongAudio(o.Folder);
        var report = new SongEditReport { OldLengthMs = old.Select(a => AudioEdit.TryDurationMs(a) ?? 0).DefaultIfEmpty(0).Max() };
        bool untouched = o.MoveChart && Playable(o.NewAudio);

        // the edited chart first, in memory: it is what gets checked against the new audio
        var before = MidiFile.Read(o.MidiPath, MidiLyricService.ReadingSettings);
        var file = MidiFile.Read(o.MidiPath, MidiLyricService.ReadingSettings);
        if (o.MoveChart)
        {
            if (Math.Abs(o.OffsetMs) > 0.5)
            {
                // exact milliseconds, not bars: the chart has to land on the new recording
                report.Chart = SongTimeEdit.Apply(file, new SongTimeEditOptions { CutStartMs = -o.OffsetMs, SnapToBar = false });
                log?.Report(L.F($"Chart movido {o.OffsetMs:+0;-0} ms"));
            }
            if (Math.Abs(o.Speed - 1.0) > 1e-7 && HasNotes(file))
            {
                // the song starts at OffsetMs now; from there on every moment comes Speed times later
                ChartResync.Apply(file, t => (o.Speed - 1.0) * (t - o.OffsetMs), []);
                log?.Report(L.F($"Tempo del chart ajustado a la grabación nueva ({(o.Speed - 1) * 100:+0.###;-0.###} %)"));
            }
        }

        var work = PrepareWork(o.Folder);
        double newLength;
        List<string> moved;
        try
        {
            var target = Path.Combine(work, "song" + (untouched ? Path.GetExtension(o.NewAudio).ToLowerInvariant() : o.Lossless ? ".wav" : ".ogg"));
            if (untouched)
            {
                log?.Report(L.F($"Copiando {Path.GetFileName(o.NewAudio)} sin recodificar…"));
                File.Copy(o.NewAudio, target, overwrite: true);
                newLength = AudioEdit.TryDurationMs(target) ?? report.OldLengthMs;
                report.Lines.Add(L.F($"song{Path.GetExtension(target)} · copiado tal cual (sin pérdida)"));
            }
            else
            {
                log?.Report(L.F($"Preparando {Path.GetFileName(o.NewAudio)}…"));
                var result = AudioEdit.Run(new AudioEditOptions
                {
                    Source = o.NewAudio,
                    Destination = target,
                    StartMs = o.MoveChart ? 0 : o.OffsetMs / o.Speed,      // the cut happens after the speed change
                    FadeInMs = o.MoveChart || o.OffsetMs <= 1 ? 0 : 15,
                    Speed = o.MoveChart ? 1.0 : o.Speed,
                    Quality = o.Quality,
                }, null, ct);
                newLength = result.DurationMs;
                report.Lines.Add($"{Path.GetFileName(target)} · {SongEditReport.Fmt(result.DurationMs)} · {result.Bytes / 1048576.0:0.0} MB · {result.SampleRate / 1000.0:0.#} kHz");
            }

            if (old.Count > 0)
            {
                log?.Report(L.T("Comprobando la sincronía…"));
                var (kind, sync) = CheckSync(old, target, before, file, ct);
                report.Sync = sync;
                if (sync is not null) log?.Report(sync.Text);
                else log?.Report(kind == RecordingKind.Unknown ? L.T("La sincronía no se puede medir en un audio tan corto.") : Mismatch(kind));
                if (!o.Force && kind is RecordingKind.Different or RecordingKind.Edited)
                    throw new InvalidOperationException(L.X("{0} No se ha cambiado nada.", Mismatch(kind)));
                if (!o.Force && sync is { Ok: false })
                    throw new InvalidOperationException(L.F($"El chart quedaría {sync.Text}. No se ha cambiado nada: pulsa «Detectar de nuevo» o marca «Sustituir de todas formas»."));
            }

            byte[] midiBefore = File.ReadAllBytes(o.MidiPath);
            var oldChart = Path.Combine(Path.GetTempPath(), $"mle-antes-{Guid.NewGuid():N}.mid");
            var swap = new Swap(o.Folder);
            try
            {
                File.WriteAllBytes(oldChart, midiBefore);
                moved = SwapIn(o.Folder, old, work, report, log, swap);
                FinishChart(file, o.MidiPath, newLength);
                SongData.RecordAudioChange(o.Folder, moved, oldChart);
            }
            catch (Exception ex)
            {
                AppLog.Error("replace audio: se restaura", ex);
                swap.Undo();
                File.WriteAllBytes(o.MidiPath, midiBefore);
                throw;
            }
            finally { try { File.Delete(oldChart); } catch { /* a temp file */ } }
        }
        finally { TryDelete(work); }

        UpdateIni(o.Folder, newLength, o.MoveChart ? o.OffsetMs : 0);
        report.NewLengthMs = newLength;
        log?.Report(L.F($"Listo: {report.Summary}"));
        return report;
    }

    /// <summary>What to tell the user when the two recordings do not line up as a whole.</summary>
    public static string Mismatch(RecordingKind kind) => kind switch
    {
        RecordingKind.Edited => L.T("La grabación nueva tiene partes cortadas o añadidas: ningún desfase único la cuadra entera."),
        RecordingKind.Different => L.T("La grabación nueva no coincide con la actual: parece otra versión (directo, remezcla…) u otra canción."),
        _ => "",
    };

    private static bool HasNotes(MidiFile file) => file.GetTrackChunks().Any(t => t.Events.OfType<NoteOnEvent>().Any(n => n.Velocity > 0));

    /// <summary>
    /// Where every note of the old chart went, against where the same music went from the old audio to
    /// the new one. Measured on the finished files, so it also catches a mistake in the edit itself.
    /// </summary>
    internal static (RecordingKind, SyncCheck?) CheckSync(IReadOnlyList<string> oldAudio, string newAudio, MidiFile before, MidiFile after, CancellationToken ct = default)
    {
        var match = RecordingMatch.Compare(AudioAlign.Envelope(oldAudio), AudioAlign.Envelope([newAudio]), ct);
        if (match.Kind != RecordingKind.Same) return (match.Kind, null);
        var a = NoteTimes(before);
        var b = NoteTimes(after);
        // notes only ever get lost at the front, so the two lists are paired from the end
        int n = Math.Min(a.Count, b.Count);
        if (n < 3) return (match.Kind, null);
        var errors = a.TakeLast(n).Zip(b.TakeLast(n), (x, y) => (At: x, Error: y - match.At(x))).ToList();
        double Part(int k)
        {
            var v = errors.Skip(k * n / 3).Take(Math.Max(1, (k + 1) * n / 3 - k * n / 3)).Select(e => e.Error).ToList();
            return k switch { 0 => v[0], 2 => v[^1], _ => v[v.Count / 2] };
        }
        return (match.Kind, new SyncCheck(Part(0), Part(1), Part(2)));
    }

    /// <summary>Times of every note of the chart's parts, in order.</summary>
    private static List<double> NoteTimes(MidiFile file)
    {
        var map = file.GetTempoMap();
        var ticks = new List<long>();
        foreach (var track in file.GetTrackChunks())
        {
            var name = track.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault()?.Text ?? "";
            if (!name.StartsWith("PART", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("HARM", StringComparison.OrdinalIgnoreCase)) continue;
            long at = 0;
            foreach (var e in track.Events)
            {
                at += e.DeltaTime;
                if (e is NoteOnEvent on && on.Velocity > 0 && (int)on.NoteNumber is >= 36 and <= 102) ticks.Add(at);
            }
        }
        ticks.Sort();
        return ticks.Select(t => MidiTime.TicksToMs(map, t)).ToList();
    }

    // ── Shared steps ──────────────────────────────────────────────────

    /// <summary>The files moved while replacing, so a failure halfway puts every one back.</summary>
    private sealed class Swap(string folder)
    {
        private readonly List<(string From, string To)> _moves = [];
        public void Move(string from, string to) { File.Move(from, to); _moves.Add((from, to)); }
        public void Undo()
        {
            foreach (var (from, to) in Enumerable.Reverse(_moves))
                try
                {
                    if (from.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) File.Move(to, from, overwrite: true);
                    else File.Delete(to);                       // a new file: it came from the work folder
                }
                catch (Exception ex) { AppLog.Write($"audio edit: no se pudo restaurar {from}: {ex.Message}"); }
        }
    }

    /// <summary>The game plays these as they are; anything else has to be re-encoded.</summary>
    private static bool Playable(string path) =>
        new[] { ".ogg", ".mp3", ".wav" }.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>A .wav stays a .wav (no loss); everything else comes out as .ogg, unless asked otherwise.</summary>
    private static string OutputExtension(string source, bool lossless) =>
        lossless || Path.GetExtension(source).Equals(".wav", StringComparison.OrdinalIgnoreCase) ? ".wav" : ".ogg";

    private static string PrepareWork(string folder)
    {
        var work = Path.Combine(SongData.DirFor(folder), "audio-nuevo");
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        return work;
    }

    /// <summary>
    /// Moves the files that are being replaced into the backup folder and puts the new ones in
    /// their place. A leftover notes.chart goes too: Clone Hero would read it instead of the
    /// notes.mid this editor just rewrote, and it no longer matches the audio.
    /// </summary>
    /// <returns>Where the replaced audio files ended up.</returns>
    private static List<string> SwapIn(string folder, IReadOnlyList<string> replaced, string work, SongEditReport report, IProgress<string>? log, Swap? swap = null)
    {
        swap ??= new Swap(folder);
        var backup = SongData.AudioBackupDir(folder);
        Directory.CreateDirectory(backup);
        var kept = new List<string>();
        foreach (var source in replaced)
        {
            var target = FreeName(backup, Path.GetFileName(source));
            swap.Move(source, target);
            kept.Add(target);
        }
        foreach (var chart in Directory.GetFiles(folder, "*.chart"))
        {
            swap.Move(chart, FreeName(backup, Path.GetFileName(chart)));
            report.Lines.Add(L.F($"{Path.GetFileName(chart)} movido a {BackupFolder} (el juego habría leído ese en vez del notes.mid)"));
        }
        foreach (var made in Directory.GetFiles(work))
        {
            var target = Path.Combine(folder, Path.GetFileName(made));
            if (File.Exists(target)) File.Delete(target);
            swap.Move(made, target);
            log?.Report(L.F($"{Path.GetFileName(target)} en su sitio"));
        }
        report.BackupFolder = BackupFolder;
        foreach (var opus in Unreadable(folder))
            report.Lines.Add(L.F($"{Path.GetFileName(opus)} no se ha tocado (.opus: conviértelo a .ogg al abrir la canción)"));
        return kept;
    }

    /// <summary>
    /// A name nothing is using inside the backup folder: editing the same song twice must not throw
    /// away the copy that the first edit kept.
    /// </summary>
    private static string FreeName(string folder, string name)
    {
        var target = Path.Combine(folder, name);
        if (!File.Exists(target)) return target;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 2; i < 100 && File.Exists(target); i++)
            target = Path.Combine(folder, $"{stem}-{i}{ext}");
        return target;
    }

    /// <summary>Writes the edited chart: [end] at the new length, a .bak and a version copy.</summary>
    private static void FinishChart(MidiFile file, string midiPath, double lengthMs)
    {
        if (lengthMs > 0) SongTimeEdit.SetEndMarker(file, lengthMs);
        SongVersions.Snapshot(midiPath);
        try { File.Copy(midiPath, midiPath + ".bak", overwrite: true); }
        catch (Exception ex) { AppLog.Write("audio edit: .bak: " + ex.Message); }
        MidiLyricService.PinTrackNames(file);
        file.Write(midiPath, overwriteFile: true, settings: MidiLyricService.WritingSettings);
        SongVersions.Snapshot(midiPath);
    }

    /// <summary>song_length from the new audio, and the preview moved with the song.</summary>
    private static void UpdateIni(string folder, double lengthMs, double shiftMs)
    {
        try
        {
            var path = Path.Combine(folder, "song.ini");
            var ini = SongIni.TryLoad(folder);
            if (ini is null) return;
            if (lengthMs > 0) ini.Set("song_length", ((long)Math.Round(lengthMs)).ToString());
            int preview = ini.GetInt("preview_start_time", -1);
            if (preview > 0)
            {
                double moved = preview + shiftMs;
                ini.Set("preview_start_time", moved > 0 && moved < lengthMs - 1000 ? ((long)Math.Round(moved)).ToString() : "-1");
            }
            ini.Save(path);
        }
        catch (Exception ex) { AppLog.Write("audio edit: song.ini: " + ex.Message); }
    }

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) { AppLog.Write("audio edit: temp: " + ex.Message); }
    }
}
