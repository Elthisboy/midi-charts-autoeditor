using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MidiLyricEditor.Services.VocalAi;

/// <summary>
/// AMLL TTML DB (github.com/amll-dev/amll-ttml-db, CC0): lyrics whose lines say which of two singers has them. The index of
/// the collection is kept for a week, so that the site does not see which songs are looked for: only the file of a song
/// that is in it is downloaded. The names are compared here and the lyrics are not written to disk.
/// </summary>
public sealed class AmllLyrics(HttpClient http, string indexFile)
{
    public const string Root = "https://raw.githubusercontent.com/amll-dev/amll-ttml-db/main/";
    private static readonly TimeSpan IndexLasts = TimeSpan.FromDays(7);
    private const int MaxIndex = 30 << 20, MaxLyrics = 2 << 20, MaxFiles = 3;

    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    public static AmllLyrics Default { get; } = new(Http, Path.Combine(AppPaths.DataDir, "amll-indice.jsonl"));

    /// <summary>What the collection has of the song with two singers (usually nothing), the newest first.</summary>
    /// <param name="artists">Everyone who may be credited: one of them is enough.</param>
    /// <param name="seconds">Length of the audio; 0: not known.</param>
    public async Task<List<List<ClueWord>>> FindAsync(string title, IEnumerable<string> artists, double seconds, CancellationToken ct)
    {
        var found = new List<List<ClueWord>>();
        foreach (var file in Pick(await IndexAsync(ct), title, artists).Take(MaxFiles))
        {
            var (words, length) = Parse(Encoding.UTF8.GetString(await GetAsync("raw-lyrics/" + file, MaxLyrics, ct)));
            if (words.Count > 0 && SameLength(length, seconds)) found.Add(words);
        }
        return found;
    }

    /// <summary>The lyrics end inside the song and do not leave out half of it: another length is another version.</summary>
    internal static bool SameLength(double lyrics, double song) => lyrics <= 0 || song <= 0 || lyrics <= song + 5 && lyrics >= 0.6 * song;

    private async Task<string> IndexAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            bool have = File.Exists(indexFile);
            if (have && DateTime.UtcNow - File.GetLastWriteTimeUtc(indexFile) < IndexLasts) return await File.ReadAllTextAsync(indexFile, ct);
            try
            {
                var bytes = await GetAsync("metadata/raw-lyrics-index.jsonl", MaxIndex, ct);
                Directory.CreateDirectory(Path.GetDirectoryName(indexFile)!);
                await File.WriteAllBytesAsync(indexFile + ".tmp", bytes, ct);
                File.Move(indexFile + ".tmp", indexFile, overwrite: true);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (Exception ex) when (have && !ct.IsCancellationRequested)
            {
                AppLog.Write("amll index: " + ex.Message);
                return await File.ReadAllTextAsync(indexFile, ct);      // last week's is good enough
            }
        }
        finally { Gate.Release(); }
    }

    private async Task<byte[]> GetAsync(string path, int max, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Root + path);
        req.Headers.UserAgent.ParseAdd("MidiChartsAutoEditor");
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        await using var from = await res.Content.ReadAsStreamAsync(ct);
        using var to = new MemoryStream();
        var buffer = new byte[81920];
        for (int n; (n = await from.ReadAsync(buffer, ct)) > 0;)
        {
            if (to.Length + n > max) throw new InvalidDataException(L.T("respuesta demasiado grande"));
            to.Write(buffer, 0, n);
        }
        return to.ToArray();
    }

    // ── which file ──

    private static readonly Regex FileName = new(@"^[\w\-]+\.ttml$", RegexOptions.CultureInvariant);
    private static readonly Regex Brackets = new(@"\s*[\(\[（【][^\)\]）】]*[\)\]）】]", RegexOptions.CultureInvariant);
    private static readonly Regex AfterDash = new(@"\s+[-–—]\s+.*$", RegexOptions.CultureInvariant);
    private static readonly Regex Guests = new(@"\s+(?:feat|ft|featuring)\b.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Version = new(
        @"\b(remix|live|en vivo|en directo|acoustic|ac[uú]stic[ao]|unplugged|instrumental|karaoke|sped up|slowed|nightcore|cover|demo|orchestral|sinf[oó]nic[ao])\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Artists = new(@"\s*(?:,|;|&|\+|/|\bfeat\.?|\bft\.?|\band\b|\by\b|\bwith\b|\bcon\b|\bx\b)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Key(string s) => string.Concat(s.Split((char[]?)null).Select(SingerClues.Norm));
    private static string Bare(string title)
    {
        var t = Guests.Replace(AfterDash.Replace(Brackets.Replace(title, ""), ""), "");
        return Key(t.Length > 0 ? t : title);
    }
    private static string VersionOf(string title) => string.Join("|", Version.Matches(title).Select(m => SingerClues.Norm(m.Value)).Distinct().Order());

    /// <summary>The files of the index with this title (and the same version: remix, live…) and one of the artists, the newest first.</summary>
    internal static List<string> Pick(string index, string title, IEnumerable<string> artists)
    {
        var name = Bare(title);
        var version = VersionOf(title);
        var who = artists.SelectMany(a => Artists.Split(a).Append(a)).Select(Key).Where(k => k.Length > 1).ToHashSet();
        if (name.Length == 0 || who.Count == 0) return [];
        var files = new List<string>();
        foreach (var line in index.Split('\n'))
        {
            if (line.Trim().Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var file = doc.RootElement.GetProperty("rawLyricFile").GetString() ?? "";
                if (!FileName.IsMatch(file)) continue;
                List<string> names = [], singers = [];
                foreach (var pair in doc.RootElement.GetProperty("metadata").EnumerateArray())
                    (pair[0].GetString() switch { "musicName" => names, "artists" => singers, _ => null })?
                        .AddRange(pair[1].EnumerateArray().Select(v => v.GetString() ?? ""));
                if (names.Any(n => Bare(n) == name && VersionOf(n) == version) &&
                    singers.SelectMany(a => Artists.Split(a).Append(a)).Any(a => who.Contains(Key(a)))) files.Add(file);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException) { /* a line of another shape */ }
        }
        return files.OrderByDescending(f => f, StringComparer.Ordinal).ToList();      // they begin with the date
    }

    // ── the file ──

    /// <summary>The words and who sings each one (nothing unless both singers appear), and where the lyrics end (s).</summary>
    internal static (List<ClueWord> Words, double Seconds) Parse(string ttml)
    {
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(new StringReader(ttml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException) { return ([], 0); }
        static string Attr(XElement e, string name) => e.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value ?? "";
        var words = new List<ClueWord>();
        foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "p"))
        {
            int singer = Attr(p, "agent") switch { "v1" => 1, "v2" => 2, _ => 0 };
            var text = new StringBuilder();
            void Read(XElement e)
            {
                if (Attr(e, "role").StartsWith("x-", StringComparison.Ordinal)) return;     // backing vocals, translations
                foreach (var node in e.Nodes())
                    if (node is XText t) text.Append(t.Value);
                    else if (node is XElement child) Read(child);
            }
            Read(p);
            foreach (var w in text.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                if (SingerClues.Norm(w) is { Length: > 0 } n) words.Add(new(n, singer));
        }
        var body = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "body");
        bool both = words.Any(w => w.Singer == 1) && words.Any(w => w.Singer == 2);
        return (both && words.Count <= SingerClues.MostWords ? words : [], body is null ? 0 : Seconds(Attr(body, "dur")));
    }

    /// <summary>«03:26.028», «1:02:03.4» or «206.03» in seconds; 0 when it is something else.</summary>
    internal static double Seconds(string time)
    {
        double s = 0;
        foreach (var part in time.TrimEnd('s').Split(':'))
        {
            if (!double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return 0;
            s = s * 60 + v;
        }
        return s;
    }
}
