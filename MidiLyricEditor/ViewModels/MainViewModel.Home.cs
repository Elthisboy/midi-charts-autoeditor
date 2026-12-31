using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MidiLyricEditor.Controls;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>A part of a recent song: lit when it has notes.</summary>
public sealed record PartLight(string Name, bool IsOn, string Tip);

/// <summary>One card of the start screen's recent songs.</summary>
public sealed class RecentSongItem
{
    public required SongSummary Summary { get; init; }
    public ImageSource? Cover { get; init; }
    public required ICommand OpenCommand { get; init; }
    public string Title => Summary.Title;
    public string Subtitle => string.Join(" · ", new[] { Summary.Artist, SongSummary.Ago(Summary.LastWrite) }.Where(s => s.Length > 0));
    public string Initial => Summary.Title.Length > 0 ? Summary.Title[..1].ToUpperInvariant() : "♪";
    public IReadOnlyList<PartChip> Parts => Summary.Parts;
    public string Path => Summary.MidiPath;
    public string Artist => Summary.Artist;
    public string When => SongSummary.Ago(Summary.LastWrite);
    public string AccessibleName => $"{Title}, {Artist}. " + string.Join(", ", Lights.Where(l => l.IsOn).Select(l => l.Name));

    /// <summary>The five parts, always the same ones in the same place: lit when the song has it.</summary>
    public IReadOnlyList<PartLight> Lights => new[] { L.T("Guitarra"), L.T("Bajo"), L.T("Batería"), L.T("Teclado"), L.T("Voz") }.Select(name =>
    {
        var chip = Parts.FirstOrDefault(p => p.State != PartState.Missing && p.Text.StartsWith(name == L.T("Voz") ? L.T("Voces") : name, StringComparison.Ordinal));
        return new PartLight(name, chip is not null, chip is null ? L.T("No tiene") : chip.Tip is { } t ? $"{chip.Text}\n{t}" : chip.Text);
    }).ToList();
}

/// <summary>
/// The start screen (recent songs) and, with a song open, its header: cover, credits and what each part
/// has; the sections drawn over the waveform.
/// </summary>
public partial class MainViewModel
{
    // ── start screen ──────────────────────────────────────────────────

    public ObservableCollection<RecentSongItem> RecentSongs { get; } = [];
    public bool HasRecentSongs => RecentSongs.Count > 0;
    private int _recentLoad;

    /// <summary>Reads the recent songs' files in the background and fills <see cref="RecentSongs"/>.</summary>
    public void LoadRecentSongs()
    {
        var paths = AppSettings.Recent.ToList();
        int token = ++_recentLoad;
        var dispatcher = Dispatcher.CurrentDispatcher;
        Task.Run(() => paths.Select(p =>
            {
                try { return SongSummary.Read(p); }
                catch { return null; }
            })
            .Where(s => s is not null).Select(s => (s!, SongSummary.LoadCover(s!.CoverPath, 96))).ToList())
            .ContinueWith(t => dispatcher.BeginInvoke(() =>
            {
                if (token != _recentLoad || !t.IsCompletedSuccessfully) return;
                RecentSongs.Clear();
                foreach (var (s, cover) in t.Result)
                {
                    var path = s.MidiPath;
                    RecentSongs.Add(new RecentSongItem
                    {
                        Summary = s,
                        Cover = cover,
                        OpenCommand = new RelayCommand(() => LoadMidiFile(path)),
                    });
                }
                OnPropertyChanged(nameof(HasRecentSongs));
            }));
    }

    // ── song header ───────────────────────────────────────────────────

    private string _songTitle = "", _songSubtitle = "", _songInitial = "♪";
    private ImageSource? _songCover;
    private IReadOnlyList<PartChip> _songParts = [];

    public string SongTitle { get => _songTitle; private set { _songTitle = value; OnPropertyChanged(); } }
    public string SongArtist { get => _songArtist; private set { _songArtist = value; OnPropertyChanged(); } }
    private string _songArtist = "";
    public string SongSubtitle { get => _songSubtitle; private set { _songSubtitle = value; OnPropertyChanged(); } }
    public string SongInitial { get => _songInitial; private set { _songInitial = value; OnPropertyChanged(); } }
    public ImageSource? SongCover { get => _songCover; private set { _songCover = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasSongCover)); } }
    public bool HasSongCover => _songCover is not null;
    public IReadOnlyList<PartChip> SongParts { get => _songParts; private set { _songParts = value; OnPropertyChanged(); } }

    /// <summary>The open song has no lead vocal notes (the grid shows an invitation instead of an empty list).</summary>
    public bool HasNoVocals => _service.IsLoaded && !Notes.Any(n => n.Voice == VoiceId.Main);

    /// <summary>Re-reads song.ini and the cover (on opening a song and after editing its settings) and the parts.</summary>
    public void RefreshSongInfo()
    {
        if (LoadedFilePath is not { } midi)
        {
            SongTitle = SongSubtitle = "";
            SongCover = null;
            SongParts = [];
            SongArtist = "";
            ScheduleBoard();
            return;
        }
        var folder = Path.GetDirectoryName(midi) ?? "";
        var ini = SongIni.TryLoad(folder);
        var (title, artist) = SongSummary.Names(ini, folder);
        SongTitle = title;
        SongArtist = artist;
        SongInitial = title.Length > 0 ? title[..1].ToUpperInvariant() : "♪";
        var length = SongSummary.FormatLength(AudioDurationMs > 0 ? AudioDurationMs : ini?.GetInt("song_length", 0) ?? 0);
        var charter = SongSummary.CharterOf(ini);
        SongSubtitle = string.Join(" · ", new[]
        {
            artist, ini?.Get("genre")?.Trim() ?? "", ini?.Get("year")?.Trim() ?? "", length,
            charter.Length > 0 ? "charter " + charter : "",
        }.Where(s => s.Length > 0));
        SongCover = SongSummary.LoadCover(SongSummary.FindCover(folder));
        RefreshSongParts();
    }

    /// <summary>The chips from the open song's notes (cheap: called after edits).</summary>
    public void RefreshSongParts()
    {
        if (!_service.IsLoaded) return;
        var inst = InstrumentTracks.ToDictionary(t => t.Instrument,
            t => (IReadOnlyDictionary<Difficulty, int>)t.NotesByDifficulty.ToDictionary(kv => kv.Key, kv => kv.Value.Count));
        var chips = SongSummary.Chips(inst,
            Notes.Count(n => n.Voice == VoiceId.Main),
            Notes.Count(n => n.Voice == VoiceId.Harmony2),
            Notes.Count(n => n.Voice == VoiceId.Harmony3));
        var audio = LoadedAudioPaths;
        if (audio.Length > 0)
            chips.Add(new PartChip(audio.Length == 1 ? L.X("Audio: {0}", Path.GetFileName(audio[0])) : L.F($"Audio: {audio.Length} pistas"),
                                   PartState.Info, string.Join("\n", audio.Select(Path.GetFileName))));
        else
            chips.Add(new PartChip(L.T("Sin audio"), PartState.Missing, L.T("Audio → Cargar audio…")));
        SongParts = chips;
        ScheduleBoard();
        OnPropertyChanged(nameof(HasNoVocals));
    }

    /// <summary>
    /// Makes this editor the one the playback coordinator talks to again: a view model built off-screen
    /// (a batch's work copy) registers itself under the same name when it is created.
    /// </summary>
    public void ReRegisterPlayback() => PlaybackManager.Instance.Register(this);

    // ── sections over the waveform ────────────────────────────────────

    private IReadOnlyList<WaveSection>? _waveSections;
    public IReadOnlyList<WaveSection>? WaveSections { get => _waveSections; private set { _waveSections = value; OnPropertyChanged(); } }

    private void RebuildWaveSections()
    {
        var total = AudioDurationMs;
        WaveSections = total <= 0 || Sections.Count == 0
            ? null
            : Sections.Where(s => s.StartMs >= 0 && s.StartMs < total)
                      .Select(s => new WaveSection(s.StartMs / total, s.Name)).ToList();
    }
}
