using System.IO;

namespace MidiLyricEditor.Services;

/// <summary>Why the open song sounds or not: the main window says it as it is.</summary>
public enum SongAudioState { Unknown, Loaded, NoneInFolder, NeedsConversion, NotSure, Failed }

/// <summary>
/// Which audio of a folder belongs to a chart. A song folder (song.ini, or opened as a folder) gives all
/// its audio. A chart opened as a file, with no song.ini, only takes audio that is clearly its own:
/// <list type="bullet">
/// <item>the game's names (song.ogg, drums.ogg…) when the chart is notes.* or the only one in the folder;</item>
/// <item>the only audio of the folder, when the chart is notes.*;</item>
/// <item>the audio with the same name as the chart (tema.mid + tema.ogg).</item>
/// </list>
/// </summary>
public sealed record SongAudio(IReadOnlyList<string> Files, IReadOnlyList<string> PendingOpus, bool HasOther)
{
    public static SongAudio Find(string chartPath, bool wholeFolder)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(chartPath));
        if (folder is null || !Directory.Exists(folder)) return new([], [], false);

        var files = Directory.GetFiles(folder);
        var audio = files.Where(f => SongProject.IsAudioFile(f) && !Name(f).Equals("preview", StringComparison.OrdinalIgnoreCase)).ToList();
        var own = wholeFolder || File.Exists(Path.Combine(folder, "song.ini")) ? audio : OwnAudio(chartPath, files, audio);

        var isOwn = own.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var play = StemNames.DiscoverStems(folder).Where(isOwn.Contains).ToList();
        if (play.Count == 0)
            play = new[] { ".ogg", ".mp3", ".wav" }
                .SelectMany(ext => own.Where(f => Path.GetExtension(f).Equals(ext, StringComparison.OrdinalIgnoreCase)))
                .Take(1).ToList();
        return new(play, OpusConverter.FindPending(folder).Where(isOwn.Contains).ToList(), audio.Count > own.Count);
    }

    private static List<string> OwnAudio(string chartPath, string[] files, List<string> audio)
    {
        var chart = Name(chartPath);
        bool isNotes = chart.Equals("notes", StringComparison.OrdinalIgnoreCase);
        bool onlyChart = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".mid" or ".midi" or ".chart")
                              .Select(Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() <= 1;
        if (isNotes || onlyChart)
        {
            var named = audio.Where(SongProject.HasGameAudioName).ToList();
            if (named.Count > 0) return named;
        }
        if (isNotes && audio.Select(Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1) return audio;
        return audio.Where(f => Name(f).Equals(chart, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static string Name(string path) => Path.GetFileNameWithoutExtension(path);
}
