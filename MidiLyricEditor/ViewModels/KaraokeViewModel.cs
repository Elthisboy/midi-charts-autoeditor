using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// Drives the karaoke preview panel. Shows previous/current/next lines
/// assembled from lyric syllables.
/// </summary>
public class KaraokeViewModel : INotifyPropertyChanged
{
    private string _previousLine = "";
    private string _currentLine = "";
    private string _nextLine = "";
    private string _currentSyllable = "";

    public string PreviousLine
    {
        get => _previousLine;
        set { _previousLine = value; OnPropertyChanged(); }
    }

    public string CurrentLine
    {
        get => _currentLine;
        set { _currentLine = value; OnPropertyChanged(); }
    }

    public string NextLine
    {
        get => _nextLine;
        set { _nextLine = value; OnPropertyChanged(); }
    }

    public string CurrentSyllable
    {
        get => _currentSyllable;
        set { _currentSyllable = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// Builds karaoke lines from lyric events. Call from the playback timer.
    /// </summary>
    /// <param name="events">All lyric events (time-sorted).</param>
    /// <param name="currentIndex">Index of the currently playing event.</param>
    public void Update(IList<LyricEntryViewModel> events, int currentIndex)
    {
        if (events.Count == 0 || currentIndex < 0)
        {
            PreviousLine = "";
            CurrentLine = "";
            NextLine = "";
            CurrentSyllable = "";
            return;
        }

        // Build phrase lines: group consecutive syllables into lines.
        // A new line starts when there's a gap > 2 seconds between events,
        // or when the text contains a phrase marker (newline, +, =).
        var lines = BuildLines(events);

        // Find which line contains the current index
        int currentLineIdx = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (currentIndex >= lines[i].StartIndex && currentIndex <= lines[i].EndIndex)
            {
                currentLineIdx = i;
                break;
            }
        }

        if (currentLineIdx < 0)
        {
            // Current index is past all lines — show last line as previous
            PreviousLine = lines.Count > 0 ? lines[^1].Text : "";
            CurrentLine = "";
            NextLine = "";
            CurrentSyllable = "";
            return;
        }

        PreviousLine = currentLineIdx > 0 ? lines[currentLineIdx - 1].Text : "";
        CurrentLine = lines[currentLineIdx].Text;
        NextLine = currentLineIdx < lines.Count - 1 ? lines[currentLineIdx + 1].Text : "";
        CurrentSyllable = events[currentIndex].Text;
    }

    private static List<PhraseLine> BuildLines(IList<LyricEntryViewModel> events)
    {
        var lines = new List<PhraseLine>();
        int lineStart = 0;

        for (int i = 0; i < events.Count; i++)
        {
            bool isLast = i == events.Count - 1;
            bool isBreak = false;

            if (!isLast)
            {
                var text = events[i].Text.Trim();
                // Phrase markers used in YARG/CH MIDI lyrics
                isBreak = text is "+" or "=" or "-"
                    || text.Contains('\n')
                    || text.Contains('\r');

                // Also break on large time gaps (> 2s)
                if (!isBreak)
                {
                    double msThis = MainViewModel.ParseTimeToMs(events[i].FormattedTime);
                    double msNext = MainViewModel.ParseTimeToMs(events[i + 1].FormattedTime);
                    if (msNext - msThis > 2000)
                        isBreak = true;
                }
            }

            if (isBreak || isLast)
            {
                int lineEnd = isBreak && IsPhraseMarker(events[i].Text.Trim()) ? i - 1 : i;
                if (lineEnd >= lineStart)
                {
                    var syllables = new List<string>();
                    for (int j = lineStart; j <= lineEnd; j++)
                    {
                        var t = events[j].Text;
                        // In MIDI lyrics, a leading space means "new word", no space = continuation
                        syllables.Add(t);
                    }
                    lines.Add(new PhraseLine(lineStart, lineEnd, string.Concat(syllables).Trim()));
                }
                lineStart = isBreak ? i + 1 : i + 1;
            }
        }

        return lines;
    }

    private static bool IsPhraseMarker(string text)
        => text is "+" or "=" or "-" or "\n" or "\r\n";

    private record PhraseLine(int StartIndex, int EndIndex, string Text);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
