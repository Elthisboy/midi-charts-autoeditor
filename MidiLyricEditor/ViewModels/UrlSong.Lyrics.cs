using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>What the user can put right in a song of the link list: its names, its lyrics, or that it has none.</summary>
public sealed partial class UrlSong
{
    private string _lyrics = "", _lyricsNote = "";
    private bool _instrumentsOnly, _needsLyrics;
    private string? _downloadName;

    public static string MissingLyrics => L.T("Falta la letra");

    /// <summary>The folder of the download: it stays the same when the names are corrected, not to download again.</summary>
    public string DownloadName => _downloadName ??= FolderName;

    public string Artist { get => Info.Artist; set => Rename(value, Info.Title); }
    public string Title { get => Info.Title; set => Rename(Info.Artist, value); }

    private void Rename(string artist, string title)
    {
        (artist, title) = (artist.Trim(), title.Trim());
        if (artist == Info.Artist && title == Info.Title) return;
        _ = DownloadName;
        Info.Artist = artist;
        Info.Title = title;
        Info.Query = $"{artist} - {title}";
        Info.Edited = true;
        OnPropertyChanged(nameof(Artist));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Display));
    }

    /// <summary>The lyrics pasted or looked for by the user; empty: they are looked for when downloading.</summary>
    public string Lyrics
    {
        get => _lyrics;
        set
        {
            _lyrics = value;
            if (value.Trim().Length > 0) { InstrumentsOnly = false; Solved(); }
            OnPropertyChanged();
        }
    }

    /// <summary>The user accepts the song without a voice.</summary>
    public bool InstrumentsOnly
    {
        get => _instrumentsOnly;
        set { _instrumentsOnly = value; if (value) Solved(); OnPropertyChanged(); }
    }

    /// <summary>Downloaded, but its lyrics were not found: it waits for the user instead of coming out without a voice.</summary>
    public bool NeedsLyrics { get => _needsLyrics; private set { _needsLyrics = value; OnPropertyChanged(); } }

    /// <summary>What the search has to say (what LRCLIB has that is not sure…).</summary>
    public string LyricsNote { get => _lyricsNote; set { _lyricsNote = value; OnPropertyChanged(); } }

    public void AskForLyrics(string note)
    {
        NeedsLyrics = true;
        Status = MissingLyrics;
        LyricsNote = L.X("No se encontró la letra. {0}Corrige el artista y el título y búscala otra vez, pégala abajo, o marca «Solo instrumentos»; después pulsa «Crear canciones».", note.Length > 0 ? note + ". " : "");
    }

    private void Solved()
    {
        if (!_needsLyrics) return;
        NeedsLyrics = false;
        LyricsNote = "";
        Status = L.T("Lista para crear");
    }

    /// <summary>What the downloader is asked for, at the start of each try.</summary>
    public UrlSongInfo Request()
    {
        NeedsLyrics = false;
        LyricsNote = "";
        Info.SkipLyrics = _instrumentsOnly || _lyrics.Trim().Length > 0;
        return Info;
    }
}
