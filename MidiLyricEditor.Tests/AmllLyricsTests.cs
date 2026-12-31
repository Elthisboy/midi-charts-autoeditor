using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using MidiLyricEditor.Services.VocalAi;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>Who sings a duet, looked for in AMLL: the right file or none, and a failure never stops the song. No network; invented songs.</summary>
public sealed class AmllLyricsTests : IDisposable
{
    private readonly string _dir = Path.Combine(TestSetup.Root, "amll " + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<string> _asked = [];
    private string IndexFile => Path.Combine(_dir, "indice.jsonl");

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private static string Entry(string file, string title, params string[] artists) =>
        $$"""{"metadata":[["album",["x"]],["artists",[{{string.Join(",", artists.Select(a => $"\"{a}\""))}}]],["musicName",["{{title}}"]]],"rawLyricFile":"{{file}}"}""";

    private static readonly string Index = string.Join("\n",
        Entry("100-a.ttml", "Río Claro", "Ana Sol", "Luis Mar"),
        Entry("200-a.ttml", "Río Claro (From \\\"La Película\\\")", "Ana Sol"),
        Entry("300-a.ttml", "Río Claro (Remix)", "Ana Sol"),
        Entry("400-a.ttml", "Río Claro", "Otra Gente"),
        "esto no es json",
        """{"rawLyricFile":"500-a.ttml"}""",
        Entry("../fuera.ttml", "Río Claro", "Ana Sol"));

    private const string Ttml = """
        <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata"><head/><body dur="03:20.5"><div>
        <p ttm:agent="v1"><span>Sale</span> <span>el</span> <span>sol</span><span ttm:role="x-bg"><span>(eh)</span></span></p>
        <p ttm:agent="v2"><span>Duer</span><span>me</span> <span>ya</span><span ttm:role="x-translation">sleep</span></p>
        <p ttm:agent="v1000"><span>Todos</span></p></div></body></tt>
        """;

    private sealed class Web(Func<string, string?> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => Task.FromResult(answer(r.RequestUri!.ToString()) is { } b
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(b)) } : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private AmllLyrics Make(bool online = true) => new(new HttpClient(new Web(u =>
    {
        _asked.Add(u[AmllLyrics.Root.Length..]);
        return !online ? null : u.EndsWith(".jsonl") ? Index : Ttml;
    })), IndexFile);

    [Theory]
    [InlineData("Río Claro", "Ana Sol", "200-a.ttml,100-a.ttml")]
    [InlineData("rio claro (Official Video)", "ANA SOL & Luis Mar", "200-a.ttml,100-a.ttml")]
    [InlineData("Rio Claro ft. Luis Mar", "Ana Sol", "200-a.ttml,100-a.ttml")]
    [InlineData("Río Claro (Remix)", "Ana Sol", "300-a.ttml")]
    [InlineData("Río Claro (En vivo)", "Ana Sol", "")]
    [InlineData("Río Claro", "Nadie", "")]
    [InlineData("Río", "Ana Sol", "")]
    [InlineData("", "Ana Sol", "")]
    public void The_same_title_version_and_artist(string title, string artist, string files)
        => Assert.Equal(files, string.Join(",", AmllLyrics.Pick(Index, title, [artist, ""])));

    [Fact]
    public void Each_word_with_its_singer_without_backing_or_translation()
    {
        var (words, seconds) = AmllLyrics.Parse(Ttml);
        Assert.Equal(200.5, seconds);
        Assert.Equal([new("sale", 1), new("el", 1), new("sol", 1), new("duerme", 2), new("ya", 2), new("todos", 0)], words);
        Assert.Empty(AmllLyrics.Parse(Ttml.Replace("\"v2\"", "\"v1\"")).Words);      // one singer: nothing to say
        Assert.Empty(AmllLyrics.Parse("<tt><p>").Words);
        Assert.Empty(AmllLyrics.Parse("<!DOCTYPE a [<!ENTITY b \"c\">]><tt>&b;</tt>").Words);
    }

    [Fact]
    public async Task Only_the_song_that_is_in_the_index_is_asked_for_and_the_index_once_a_week()
    {
        var amll = Make();
        Assert.Empty(await amll.FindAsync("No está", ["Ana Sol"], 205, default));
        Assert.Equal(["metadata/raw-lyrics-index.jsonl"], _asked);
        Assert.Equal(2, (await amll.FindAsync("Río Claro", ["Ana Sol"], 205, default)).Count);
        Assert.Equal(["metadata/raw-lyrics-index.jsonl", "raw-lyrics/200-a.ttml", "raw-lyrics/100-a.ttml"], _asked);
        Assert.Empty(await amll.FindAsync("Río Claro", ["Ana Sol"], 150, default));      // another length: another version

        File.SetLastWriteTimeUtc(IndexFile, DateTime.UtcNow.AddDays(-8));
        Assert.Empty(await Make(online: false).FindAsync("No está", ["Ana Sol"], 205, default));     // the old one is still good
    }

    private static UrlSongRunner Runner(Func<CancellationToken, Task<List<List<ClueWord>>>> find)
        => new(new MainViewModel()) { FindClues = (_, _, _, ct) => find(ct) };

    [Fact]
    public async Task A_failure_leaves_the_song_as_without_the_search()
    {
        var amll = Make(online: false);
        var (found, problem) = await Runner(ct => amll.FindAsync("Río Claro", ["Ana Sol"], 0, ct)).SearchCluesAsync("", [], 0, default);
        Assert.Empty(found);
        Assert.NotEqual("", problem);
        (found, problem) = await Runner(_ => throw new InvalidOperationException("x")).SearchCluesAsync("", [], 0, default);
        Assert.Empty(found);
        Assert.NotEqual("", problem);
        using var stop = new CancellationTokenSource();
        var going = Runner(_ => new TaskCompletionSource<List<List<ClueWord>>>().Task).SearchCluesAsync("", [], 0, stop.Token);
        stop.Cancel();
        Assert.Empty((await going).Found);
    }
}
