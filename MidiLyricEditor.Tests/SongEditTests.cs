using System.IO;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using NAudio.Wave;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>
/// Replacing the audio of a song and cutting its intro / ending: the audio editor (cut, pad, fade,
/// Ogg Vorbis output), the automatic alignment of two recordings and the whole-chart time edit.
/// </summary>
public class SongEditTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mle_edit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// A wav of tone bursts in 100 ms slots, loud and quiet in a fixed pseudo-random order, so its
    /// loudness envelope is as unrepeating as real music: two copies can only line up one way.
    /// </summary>
    private static string Bursts(string path, double seconds, double leadSilenceSeconds = 0)
    {
        const int rate = 44100;
        using var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, 2));
        for (int i = 0; i < (int)(leadSilenceSeconds * rate); i++) { writer.WriteSample(0); writer.WriteSample(0); }

        int slot = rate / 10;
        uint seed = 20260924;
        double phase = 0;
        for (int s = 0; s < (int)(seconds * 10); s++)
        {
            seed = seed * 1664525 + 1013904223;
            float amp = ((seed >> 16) & 3) switch { 0 => 0f, 1 => 0.15f, 2 => 0.45f, _ => 0.8f };
            double hz = 180 + ((seed >> 8) & 7) * 90;
            for (int i = 0; i < slot; i++)
            {
                phase += 2 * Math.PI * hz / rate;
                float v = amp * (float)Math.Sin(phase);
                writer.WriteSample(v);
                writer.WriteSample(v);
            }
        }
        return path;
    }

    private static double DurationMs(string path) => AudioEdit.TryDurationMs(path) ?? 0;

    // ── The audio editor ──────────────────────────────────────────────

    [Fact]
    public void CutsTheFrontAndWritesAPlayableOgg()
    {
        var dir = TempDir();
        var source = Bursts(Path.Combine(dir, "song.wav"), 3.0);
        var target = Path.Combine(dir, "out.ogg");

        var result = AudioEdit.Run(new AudioEditOptions { Source = source, Destination = target, StartMs = 1000 });

        Assert.True(File.Exists(target));
        Assert.InRange(result.DurationMs, 1940, 2060);
        Assert.InRange(DurationMs(target), 1900, 2100);     // and the file really decodes
        Assert.Equal(44100, result.SampleRate);
        Assert.Equal(2, result.Channels);
    }

    [Fact]
    public void PadsTheFrontWhenTheOffsetIsNegative()
    {
        var dir = TempDir();
        var source = Bursts(Path.Combine(dir, "song.wav"), 2.0);
        var target = Path.Combine(dir, "out.wav");

        var result = AudioEdit.Run(new AudioEditOptions { Source = source, Destination = target, StartMs = -500 });

        Assert.InRange(result.DurationMs, 2450, 2550);
        // the first 400 ms have to be silent: the music was pushed back
        using var reader = new AudioFileReader(target);
        var buffer = new float[(int)(0.4 * reader.WaveFormat.SampleRate) * reader.WaveFormat.Channels];
        int read = reader.Read(buffer, 0, buffer.Length);
        Assert.True(read > 0);
        Assert.True(buffer.Take(read).All(v => Math.Abs(v) < 1e-4f), "el relleno del principio no está en silencio");
    }

    [Fact]
    public void CutsTheEndAndFadesIt()
    {
        var dir = TempDir();
        var source = Bursts(Path.Combine(dir, "song.wav"), 4.0);
        var target = Path.Combine(dir, "out.wav");

        var result = AudioEdit.Run(new AudioEditOptions
        { Source = source, Destination = target, EndMs = 2000, FadeOutMs = 500 });

        Assert.InRange(result.DurationMs, 1950, 2050);
        using var reader = new AudioFileReader(target);
        reader.CurrentTime = TimeSpan.FromMilliseconds(1980);
        var tail = new float[2048];
        int read = reader.Read(tail, 0, tail.Length);
        Assert.True(tail.Take(read).All(v => Math.Abs(v) < 0.05f), "el final no se ha desvanecido");
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(22050)]
    public void TheReEncodedAudioKeepsItsTiming(int rate)
    {
        // the Vorbis encoder swallows half a block at the start; if that is not compensated the
        // whole song comes out a few ms early and every chart made for it goes out of sync
        var dir = TempDir();
        var source = System.IO.Path.Combine(dir, "clicks.wav");
        using (var writer = new WaveFileWriter(source, new WaveFormat(rate, 16, 2)))
            for (int i = 0; i < rate * 2; i++)
            {
                float v = i % (rate / 2) < 64 ? 0.9f : 0f;     // a click every half second, one at 0
                writer.WriteSample(v);
                writer.WriteSample(v);
            }

        var target = System.IO.Path.Combine(dir, "clicks.ogg");
        AudioEdit.Run(new AudioEditOptions { Source = source, Destination = target, FadeInMs = 0 });

        using var reader = AudioEdit.OpenReader(target);
        var provider = reader.ToSampleProvider();
        var buffer = new float[rate * 2];
        long at = 0, firstClick = -1;
        int read;
        while (firstClick < 0 && (read = provider.Read(buffer, 0, buffer.Length)) > 0)
            for (int i = 0; i < read; i += 2, at++)
                if (Math.Abs(buffer[i]) > 0.2f) { firstClick = at; break; }

        Assert.InRange(firstClick, 0, rate / 200);            // within 5 ms of where it was
    }

    [Fact]
    public void TheEncoderKeepsBothTonesOfATestSignal()
    {
        // Guard for the bug that ruined the first trims: above quality 0,5 this encoder's tunings
        // fall apart — the quieter tone sinks and the noise floor jumps — so "more quality" made
        // the audio worse. The dialogs cannot go above AudioEdit.MaxQuality; this proves what that
        // gives: both tones intact and everything else at least 40 dB below them.
        var dir = TempDir();
        const int rate = 44100;
        var source = Path.Combine(dir, "tonos.wav");
        using (var writer = new WaveFileWriter(source, new WaveFormat(rate, 16, 2)))
            for (int i = 0; i < rate * 3; i++)
            {
                float v = 0.5f * (float)Math.Sin(2 * Math.PI * 1000 * i / rate)
                        + 0.2f * (float)Math.Sin(2 * Math.PI * 3300 * i / rate);
                writer.WriteSample(v);
                writer.WriteSample(v);
            }

        var target = Path.Combine(dir, "tonos.ogg");
        AudioEdit.Run(new AudioEditOptions { Source = source, Destination = target, FadeInMs = 0, Quality = 1.0f });

        var clean = Spectrum(source, rate);
        var encoded = Spectrum(target, rate);
        double tone1 = Peak(encoded, rate, 1000), tone2 = Peak(encoded, rate, 3300);
        double margin = tone2 - Rest(encoded, rate, [1000, 3300]);

        Assert.InRange(tone1, Peak(clean, rate, 1000) - 3, Peak(clean, rate, 1000) + 3);
        Assert.InRange(tone2, Peak(clean, rate, 3300) - 3, Peak(clean, rate, 3300) + 3);
        Assert.True(margin > 40, $"el ruido está a solo {margin:0} dB del tono flojo");
    }

    private const int FftSize = 4096;          // 10,8 Hz per bin at 44,1 kHz

    /// <summary>Magnitude spectrum in dB up to the Nyquist frequency, one second into the file.</summary>
    private static double[] Spectrum(string path, int rate)
    {
        using var reader = AudioEdit.OpenReader(path);
        var provider = reader.ToSampleProvider();
        int channels = provider.WaveFormat.Channels;
        Fill(provider, new float[rate * channels]);

        var block = new float[FftSize * channels];
        int read = Fill(provider, block);
        var windowed = new double[FftSize];
        for (int i = 0; i < FftSize && (i + 1) * channels <= read; i++)
        {
            double sum = 0;
            for (int c = 0; c < channels; c++) sum += block[i * channels + c];
            windowed[i] = sum / channels * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1.0)));
        }

        var magnitudes = new double[FftSize / 2];
        for (int k = 0; k < magnitudes.Length; k++)
        {
            double re = 0, im = 0, w = 2 * Math.PI * k / FftSize;
            for (int i = 0; i < FftSize; i++) { re += windowed[i] * Math.Cos(w * i); im -= windowed[i] * Math.Sin(w * i); }
            magnitudes[k] = 20 * Math.Log10(Math.Sqrt(re * re + im * im) + 1e-12);
        }
        return magnitudes;
    }

    /// <summary>Reads until the buffer is full (a decoder answers in small chunks).</summary>
    private static int Fill(NAudio.Wave.ISampleProvider provider, float[] buffer)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            int n = provider.Read(buffer, done, buffer.Length - done);
            if (n <= 0) break;
            done += n;
        }
        return done;
    }

    /// <summary>Loudest bin around a frequency (dB).</summary>
    private static double Peak(double[] spectrum, int rate, double hz)
    {
        int centre = (int)Math.Round(hz * FftSize / rate);
        double best = double.MinValue;
        for (int i = Math.Max(0, centre - 2); i < Math.Min(spectrum.Length, centre + 3); i++)
            best = Math.Max(best, spectrum[i]);
        return best;
    }

    /// <summary>Loudest bin that is not one of the tones: what the encoder invented.</summary>
    private static double Rest(double[] spectrum, int rate, double[] tones)
    {
        double best = double.MinValue;
        for (int i = 2; i < spectrum.Length; i++)
        {
            double hz = i * (double)rate / FftSize;
            if (tones.Any(t => Math.Abs(hz - t) < 150)) continue;
            best = Math.Max(best, spectrum[i]);
        }
        return best;
    }

    // ── Automatic alignment of two recordings ─────────────────────────

    [Fact]
    public void FindsHowMuchLaterTheNewAudioStarts()
    {
        var dir = TempDir();
        var current = Bursts(Path.Combine(dir, "song.wav"), 8.0);
        var better = Bursts(Path.Combine(dir, "better.wav"), 8.0, leadSilenceSeconds: 0.7);

        var align = AudioAlign.Estimate([current], better);

        Assert.InRange(align.OffsetMs, 640, 760);
        Assert.True(align.Confidence > 0.25, $"confianza demasiado baja: {align.Confidence:0.00}");
        Assert.False(align.HasDrift);
    }

    /// <summary>The Vorbis encoder overflows on a sound that dies away to almost nothing.</summary>
    [Fact]
    public void AudioThatFadesToAlmostNothingIsStillWritten()
    {
        var dir = TempDir();
        var source = Path.Combine(dir, "a.wav");
        using (var w = new WaveFileWriter(source, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)))
            for (int i = 0; i < 44100 * 6; i++)
            {
                float g = (float)Math.Pow(10, -i / 44100.0 * 3);        // 60 dB less every second
                w.WriteSample(g * (float)Math.Sin(i * 0.05));
                w.WriteSample(-g * (float)Math.Sin(i * 0.05));
            }
        var r = AudioEdit.Run(new AudioEditOptions { Source = source, Destination = Path.Combine(dir, "a.ogg"), FadeInMs = 0 });
        Assert.InRange(r.DurationMs, 5950, 6100);
    }

    [Fact]
    public void FindsNoOffsetBetweenTheSameRecording()
    {
        var dir = TempDir();
        var a = Bursts(Path.Combine(dir, "a.wav"), 8.0);
        var b = Bursts(Path.Combine(dir, "b.wav"), 8.0);

        var align = AudioAlign.Estimate([a], b);

        Assert.InRange(align.OffsetMs, -20, 20);
    }

    // ── The chart time edit ───────────────────────────────────────────

    /// <summary>120 bpm, 4/4 (a bar = 2 s), notes of 250 ms at the given times, [end] at the end.</summary>
    private static MidiFile Chart(double lengthMs, params double[] noteMs)
    {
        const int tpb = 480;
        var file = SongProject.BuildEmptyMidi(120, tpb, (long)lengthMs, "test");
        var track = file.GetTrackChunks().First(t => t.Events.OfType<SequenceTrackNameEvent>().Any(n => n.Text == "PART VOCALS"));
        long prev = 0;
        foreach (var ms in noteMs.OrderBy(m => m))
        {
            long on = (long)Math.Round(ms / 500.0 * tpb);
            long off = on + tpb / 4;
            track.Events.Add(new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)100) { DeltaTime = on - prev });
            track.Events.Add(new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = off - on });
            prev = off;
        }
        return file;
    }

    private static List<double> NoteTimes(MidiFile file)
    {
        var map = file.GetTempoMap();
        var times = new List<double>();
        foreach (var track in file.GetTrackChunks())
        {
            long abs = 0;
            foreach (var evt in track.Events)
            {
                abs += evt.DeltaTime;
                if (evt is NoteOnEvent on && on.Velocity > 0 && on.NoteNumber == 60)
                    times.Add(Math.Round(MidiTime.TicksToMs(map, abs)));
            }
        }
        times.Sort();
        return times;
    }

    private static double EndMarkerMs(MidiFile file)
    {
        var map = file.GetTempoMap();
        foreach (var track in file.GetTrackChunks())
        {
            long abs = 0;
            foreach (var evt in track.Events)
            {
                abs += evt.DeltaTime;
                if (evt is BaseTextEvent text && text.Text.Contains("[end]")) return MidiTime.TicksToMs(map, abs);
            }
        }
        return -1;
    }

    [Fact]
    public void CuttingOnABarMovesEverythingAndDropsWhatWasBefore()
    {
        var file = Chart(8000, 1000, 3000, 5000);

        var report = SongTimeEdit.Apply(file, new SongTimeEditOptions { CutStartMs = 2000 });

        Assert.Equal(2000, report.CutStartMs, 1);
        Assert.Equal(0, report.LeadInMs);                  // 2 s is exactly one bar: no lead-in
        Assert.Equal(1, report.DroppedNotes);
        Assert.Equal([1000, 3000], NoteTimes(file));
    }

    [Fact]
    public void CuttingBetweenBarsKeepsTheTimesToTheMillisecond()
    {
        var file = Chart(8000, 1000, 3000, 5000);

        var report = SongTimeEdit.Apply(file, new SongTimeEditOptions { CutStartMs = 2500, SnapToBar = false });

        Assert.Equal(2500, report.CutStartMs, 1);
        Assert.Equal(1500, report.LeadInMs, 1);            // the leftover of that bar becomes the lead-in
        Assert.Equal([500, 2500], NoteTimes(file));
    }

    [Fact]
    public void CuttingInsideABarWithTempoChangesStillMovesEverythingByTheCut()
    {
        // a beat-mapped first bar (every beat its own tempo), as the AI and real charts have:
        // the tempo changes inside the cut bar used to stay in the lead-in and stretch it
        var file = Chart(12000, 3000, 5000, 7000);
        var tempo = file.GetTrackChunks().First(t => t.Events.Any(e => e is SetTempoEvent));
        var timed = tempo.GetTimedEvents().Select(e => (e.Time, e.Event)).ToList();
        timed.RemoveAll(x => x.Event is SetTempoEvent);
        timed.Add((0, new SetTempoEvent(770_000)));
        timed.Add((480, new SetTempoEvent(680_000)));
        timed.Add((960, new SetTempoEvent(400_000)));
        timed.Add((1440, new SetTempoEvent(500_000)));
        tempo.Events.Clear();
        long prev = 0;
        foreach (var (t, e) in timed.OrderBy(x => x.Time)) { e.DeltaTime = t - prev; prev = t; tempo.Events.Add(e); }
        var before = NoteTimes(file);

        SongTimeEdit.Apply(file, new SongTimeEditOptions { CutStartMs = 915, SnapToBar = false });

        Assert.Equal(before.Select(t => t - 915).ToList(), NoteTimes(file));
    }

    [Fact]
    public void SnappingMovesTheCutToTheNearestBar()
    {
        var file = Chart(8000, 1000, 3000, 5000);

        var report = SongTimeEdit.Apply(file, new SongTimeEditOptions { CutStartMs = 3600, SnapToBar = true });

        Assert.Equal(4000, report.CutStartMs, 1);          // 3,6 s → the bar at 4 s
        Assert.Equal(0, report.LeadInMs);
        Assert.Equal([1000], NoteTimes(file));
    }

    [Fact]
    public void InsertingTimeMovesTheWholeChartLater()
    {
        var file = Chart(8000, 1000, 3000);

        var report = SongTimeEdit.Apply(file, new SongTimeEditOptions { CutStartMs = -1200, SnapToBar = false });

        Assert.Equal(1200, report.LeadInMs, 1);
        Assert.Equal(0, report.DroppedNotes);
        Assert.Equal([2200, 4200], NoteTimes(file));
    }

    [Fact]
    public void CuttingTheEndDropsTheNotesAfterIt()
    {
        var file = Chart(10000, 1000, 3000, 7000);

        var report = SongTimeEdit.Apply(file, new SongTimeEditOptions { CutEndMs = 4000 });

        Assert.Equal(4000, report.CutEndMs);
        Assert.Equal(1, report.DroppedNotes);
        Assert.Equal([1000, 3000], NoteTimes(file));
    }

    [Fact]
    public void TheEndMarkerFollowsTheNewLength()
    {
        var file = Chart(10000, 1000);

        SongTimeEdit.Apply(file, new SongTimeEditOptions { CutStartMs = 2000, CutEndMs = 8000 });
        SongTimeEdit.SetEndMarker(file, 6000);

        Assert.Equal(6000, EndMarkerMs(file), 2);
    }

    [Fact]
    public void TheTempoOfTheSongSurvivesACutBetweenBars()
    {
        var file = Chart(8000, 3000);

        SongTimeEdit.Apply(file, new SongTimeEditOptions { CutStartMs = 2500, SnapToBar = false });

        // after the lead-in bar the song is back at its own 120 bpm
        var map = file.GetTempoMap();
        double bpm = map.GetTempoAtTime(new MetricTimeSpan(0, 0, 3)).BeatsPerMinute;
        Assert.Equal(120, bpm, 1);
    }

    // ── The whole job: folder + audio + chart + song.ini ──────────────

    /// <summary>A playable song folder: notes.mid with notes at the given times, song.wav and song.ini.</summary>
    private static string Song(double audioSeconds, params double[] noteMs)
    {
        var dir = TempDir();
        Chart(audioSeconds * 1000, noteMs).Write(Path.Combine(dir, "notes.mid"), true);
        Bursts(Path.Combine(dir, "song.wav"), audioSeconds);
        var ini = new SongIni();
        ini.Set("name", "Prueba");
        ini.Set("artist", "Nadie");
        ini.Set("song_length", ((long)(audioSeconds * 1000)).ToString());
        ini.Set("preview_start_time", "5000");
        ini.Save(Path.Combine(dir, "song.ini"));
        return dir;
    }

    [Fact]
    public async Task TrimsTheIntroOfTheAudioAndTheChartTogether()
    {
        var dir = Song(10.0, 1000, 3000, 5000, 9000);
        var midi = Path.Combine(dir, "notes.mid");

        var report = await SongAudioEditor.TrimAsync(new TrimSongOptions
        { Folder = dir, MidiPath = midi, StartMs = 2000 });

        Assert.InRange(report.NewLengthMs, 7900, 8100);
        Assert.Equal([1000, 3000, 7000], NoteTimes(MidiFile.Read(midi)));
        Assert.InRange(DurationMs(Path.Combine(dir, "song.wav")), 7900, 8100);
        Assert.True(File.Exists(Path.Combine(SongData.AudioBackupDir(dir), "song.wav")), "no se guardó el audio original");

        var ini = SongIni.Load(Path.Combine(dir, "song.ini"));
        Assert.InRange(ini.GetInt("song_length", 0), 7900, 8100);
        Assert.Equal(3000, ini.GetInt("preview_start_time", 0));    // 5 s − 2 s
        Assert.InRange(EndMarkerMs(MidiFile.Read(midi)), 7900, 8100);
    }

    [Fact]
    public async Task TrimmingWithoutLossWritesWav()
    {
        var dir = Song(10.0, 1000, 5000);
        var midi = Path.Combine(dir, "notes.mid");

        var report = await SongAudioEditor.TrimAsync(new TrimSongOptions
        { Folder = dir, MidiPath = midi, StartMs = 2000, Lossless = true });

        var wav = Path.Combine(dir, "song.wav");
        Assert.True(File.Exists(wav));
        Assert.InRange(report.NewLengthMs, 7900, 8100);

        // nothing was re-compressed: what comes out is what went in, sample for sample
        using var source = new AudioFileReader(Path.Combine(SongData.AudioBackupDir(dir), "song.wav"));
        using var trimmed = new AudioFileReader(wav);
        source.CurrentTime = TimeSpan.FromMilliseconds(3000);
        trimmed.CurrentTime = TimeSpan.FromMilliseconds(1000);
        var a = new float[4096];
        var b = new float[4096];
        source.Read(a, 0, a.Length);
        trimmed.Read(b, 0, b.Length);
        double worst = 0;
        for (int i = 0; i < a.Length; i++) worst = Math.Max(worst, Math.Abs(a[i] - b[i]));
        Assert.True(worst < 0.002, $"el audio sin pérdida cambió (máxima diferencia {worst:0.####})");
    }

    [Fact]
    public async Task TrimsTheEndingWithAFade()
    {
        var dir = Song(10.0, 1000, 9000);
        var midi = Path.Combine(dir, "notes.mid");

        var report = await SongAudioEditor.TrimAsync(new TrimSongOptions
        { Folder = dir, MidiPath = midi, EndMs = 6000, FadeOutMs = 800 });

        Assert.InRange(report.NewLengthMs, 5900, 6100);
        Assert.Equal([1000], NoteTimes(MidiFile.Read(midi)));
        Assert.InRange(DurationMs(Path.Combine(dir, "song.wav")), 5900, 6100);
    }

    [Fact]
    public async Task ReplacesTheAudioByCuttingItsLongerIntro()
    {
        var dir = Song(8.0, 1000, 3000);
        var midi = Path.Combine(dir, "notes.mid");
        var better = Bursts(Path.Combine(TempDir(), "mejor.wav"), 8.0, leadSilenceSeconds: 1.0);

        var report = await SongAudioEditor.ReplaceAudioAsync(new ReplaceAudioOptions
        { Folder = dir, MidiPath = midi, NewAudio = better, OffsetMs = 1000, MoveChart = false });

        // the new audio lost its extra second, so the chart did not have to move
        Assert.True(File.Exists(Path.Combine(dir, "song.ogg")));
        Assert.False(File.Exists(Path.Combine(dir, "song.wav")));
        Assert.True(File.Exists(Path.Combine(SongData.AudioBackupDir(dir), "song.wav")));
        Assert.InRange(DurationMs(Path.Combine(dir, "song.ogg")), 7900, 8100);
        Assert.Equal([1000, 3000], NoteTimes(MidiFile.Read(midi)));
        Assert.InRange(report.NewLengthMs, 7900, 8100);
    }

    [Fact]
    public async Task ReplacesTheAudioUntouchedAndMovesTheChartInstead()
    {
        var dir = Song(8.0, 1000, 3000);
        var midi = Path.Combine(dir, "notes.mid");
        var better = Bursts(Path.Combine(TempDir(), "mejor.wav"), 8.0, leadSilenceSeconds: 1.0);
        long bytes = new FileInfo(better).Length;

        await SongAudioEditor.ReplaceAudioAsync(new ReplaceAudioOptions
        { Folder = dir, MidiPath = midi, NewAudio = better, OffsetMs = 1000, MoveChart = true });

        // copied byte for byte (no re-encoding) and the chart moved the second instead
        var placed = Path.Combine(dir, "song.wav");
        Assert.True(File.Exists(placed));
        Assert.Equal(bytes, new FileInfo(placed).Length);
        Assert.Equal([2000, 4000], NoteTimes(MidiFile.Read(midi)));
    }

    [Fact]
    public async Task ReplacingTheAudioKeepsTheAccentsAndMovesTheInstrumentsWithTheVoice()
    {
        var dir = TempDir();
        var midi = Path.Combine(dir, "notes.mid");
        var file = Chart(8000, 1000, 3000);
        var vocals = file.GetTrackChunks().First(t => t.Events.OfType<SequenceTrackNameEvent>().Any(n => n.Text == "PART VOCALS"));
        vocals.Events.Insert(2, new LyricEvent("canción") { DeltaTime = 0 });
        var drums = new InstrumentTrack(InstrumentType.Drums);
        drums.NotesByDifficulty[Difficulty.Expert].Add(new InstrumentNote { StartMs = 1500, DurationMs = 50, Lane = 1 });
        InstrumentMidiParser.ApplyTracks(file, [drums]);
        file.Write(midi, true, settings: MidiLyricService.WritingSettings);
        Bursts(Path.Combine(dir, "song.wav"), 8.0);
        var better = Bursts(Path.Combine(TempDir(), "mejor.wav"), 8.0, leadSilenceSeconds: 0.14);

        await SongAudioEditor.ReplaceAudioAsync(new ReplaceAudioOptions
        { Folder = dir, MidiPath = midi, NewAudio = better, OffsetMs = 140, MoveChart = true });

        var after = MidiFile.Read(midi, MidiLyricService.ReadingSettings);
        Assert.Contains(after.GetTrackChunks().SelectMany(t => t.Events).OfType<LyricEvent>(), l => l.Text == "canción");
        Assert.Equal([1140, 3140], NoteTimes(after));
        var moved = new InstrumentTrack(InstrumentType.Drums);
        InstrumentMidiParser.PopulateTracks(after, [moved]);
        Assert.InRange(moved.NotesByDifficulty[Difficulty.Expert].Single().StartMs, 1639, 1641);
    }

    [Fact]
    public async Task AStaleNotesChartGoesToTheBackupSoTheGameDoesNotReadIt()
    {
        var dir = Song(6.0, 1000);
        File.WriteAllText(Path.Combine(dir, "notes.chart"), "[Song]\n{\n}\n");

        await SongAudioEditor.TrimAsync(new TrimSongOptions
        { Folder = dir, MidiPath = Path.Combine(dir, "notes.mid"), StartMs = 2000 });

        Assert.False(File.Exists(Path.Combine(dir, "notes.chart")));
        Assert.True(File.Exists(Path.Combine(SongData.AudioBackupDir(dir), "notes.chart")));
    }

    [Fact]
    public async Task TrimmingTwiceKeepsBothOriginals()
    {
        var dir = Song(12.0, 1000, 5000);
        var midi = Path.Combine(dir, "notes.mid");

        await SongAudioEditor.TrimAsync(new TrimSongOptions { Folder = dir, MidiPath = midi, StartMs = 2000 });
        await SongAudioEditor.TrimAsync(new TrimSongOptions { Folder = dir, MidiPath = midi, StartMs = 2000 });

        var backup = SongData.AudioBackupDir(dir);
        Assert.True(File.Exists(Path.Combine(backup, "song.wav")), "falta el audio original");
        Assert.True(File.Exists(Path.Combine(backup, "song-2.wav")), "el segundo recorte pisó la copia del primero");
    }

    [Fact]
    public async Task NothingToCutIsRefused()
    {
        var dir = Song(5.0, 1000);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SongAudioEditor.TrimAsync(new TrimSongOptions
        { Folder = dir, MidiPath = Path.Combine(dir, "notes.mid") }));
    }
}
