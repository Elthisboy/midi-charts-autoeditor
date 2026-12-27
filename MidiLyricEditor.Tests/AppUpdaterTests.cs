using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

public sealed class AppUpdaterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mle_update_").FullName;
    private readonly byte[] _zip;
    private int _downloads;

    public AppUpdaterTests()
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, text) in new[] { (AppUpdater.ExeName, "exe 2"), ("tools/vocalai/a.py", "a 2"), ("LEEME.txt", "léeme 2") })
                using (var w = new StreamWriter(z.CreateEntry("MidiChartsAutoEditor/" + name).Open())) w.Write(text);
        _zip = ms.ToArray();
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Web(Func<string, byte[]?> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => Task.FromResult(answer(r.RequestUri!.ToString()) is { } b
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(b) } : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static string Json(string version, long size, string? digest, string extra = "", string? url = null) => $$"""
        {"tag_name":"v{{version}}","draft":false,"prerelease":false{{extra}},"assets":[
         {"name":"MidiChartsAutoEditor-{{version}}-win64.zip.sha256","size":1,"browser_download_url":"x"},
         {"name":"MidiChartsAutoEditor-{{version}}-win64.zip","size":{{size}},"digest":{{(digest is null ? "null" : $"\"sha256:{digest}\"")}},
          "browser_download_url":"{{url ?? $"https://github.com/{AppUpdater.Repo}/releases/download/v{version}/a.zip"}}"}]}
        """;

    private AppUpdater Make(string current = "1.20.3.0", string published = "1.21.0", string? digest = null)
        => new(new HttpClient(new Web(u =>
        {
            if (u.EndsWith("/latest")) return Encoding.UTF8.GetBytes(Json(published, _zip.Length, digest ?? Convert.ToHexString(SHA256.HashData(_zip)).ToLower()));
            _downloads++;
            return _zip;
        })), _dir, Version.Parse(current));

    [Theory]
    [InlineData("1.20.3.0", true)]
    [InlineData("1.21.0.0", false)]
    [InlineData("1.22.0.0", false)]
    [InlineData("1.9.9.0", true)]
    public async Task Only_a_newer_version_counts(string current, bool newer)
        => Assert.Equal(newer, await Make(current).CheckAsync(default) is not null);

    [Fact]
    public void Drafts_other_sites_and_missing_zips_are_ignored()
    {
        Assert.NotNull(AppUpdater.Parse(Json("1.21.0", 5, "aa")));
        Assert.Null(AppUpdater.Parse(Json("1.21.0", 5, "aa").Replace("\"draft\":false", "\"draft\":true")));
        Assert.Null(AppUpdater.Parse(Json("1.21.0", 5, "aa", url: "https://example.com/a.zip")));
        Assert.Null(AppUpdater.Parse("""{"tag_name":"v1.21.0","assets":[]}"""));
        Assert.Null(AppUpdater.Parse("""{"message":"Not Found"}"""));
    }

    [Fact]
    public async Task Downloads_checks_and_unpacks_once()
    {
        var u = Make();
        var r = (await u.CheckAsync(default))!;
        Assert.Null(u.Ready());
        await u.DownloadAsync(r, null, default);
        await u.DownloadAsync(r, null, default);
        Assert.Equal(new Version(1, 21, 0), u.Ready());
        Assert.Equal(1, _downloads);
        Assert.Equal("a 2", File.ReadAllText(Path.Combine(_dir, AppUpdater.FolderName, "nueva", "tools", "vocalai", "a.py")));
        Assert.False(File.Exists(Path.Combine(_dir, AppUpdater.FolderName, "descarga.zip")));
        // the new version, once it runs, removes everything
        Make("1.21.0.0").CleanUp();
        Assert.False(Directory.Exists(Path.Combine(_dir, AppUpdater.FolderName)));
    }

    [Theory]
    [InlineData("00000000000000000000000000000000000000000000000000000000000000ff")]     // another file
    [InlineData("")]                                                                       // GitHub gives no sum
    public async Task A_download_that_cannot_be_checked_is_not_used(string digest)
    {
        var u = Make(digest: digest);
        var r = (await u.CheckAsync(default))!;
        await Assert.ThrowsAsync<InvalidDataException>(() => u.DownloadAsync(r, null, default));
        Assert.Null(u.Ready());
    }

    private (string Src, string Dst, string Old) Folders()
    {
        void W(string p, string t) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, t); }
        var (src, dst) = (Path.Combine(_dir, "src"), Path.Combine(_dir, "dst"));
        W(Path.Combine(src, AppUpdater.ExeName), "exe 2"); W(Path.Combine(src, "tools", "a.py"), "a 2"); W(Path.Combine(src, "nuevo.txt"), "n");
        W(Path.Combine(src, "data", "settings.json"), "{}");
        W(Path.Combine(dst, AppUpdater.ExeName), "exe 1"); W(Path.Combine(dst, "tools", "a.py"), "a 1"); W(Path.Combine(dst, "tools", "viejo.py"), "v");
        W(Path.Combine(dst, "data", "settings.json"), "mis ajustes"); W(Path.Combine(dst, "mi cancion.txt"), "mía");
        return (src, dst, Path.Combine(dst, AppUpdater.FolderName, "anterior"));
    }

    [Fact]
    public void The_swap_replaces_the_program_and_keeps_the_users_files()
    {
        var (src, dst, old) = Folders();
        AppUpdater.Swap(src, dst, old);
        Assert.Equal("exe 2", File.ReadAllText(Path.Combine(dst, AppUpdater.ExeName)));
        Assert.Equal("a 2", File.ReadAllText(Path.Combine(dst, "tools", "a.py")));
        Assert.False(File.Exists(Path.Combine(dst, "tools", "viejo.py")));
        Assert.Equal("mis ajustes", File.ReadAllText(Path.Combine(dst, "data", "settings.json")));
        Assert.Equal("mía", File.ReadAllText(Path.Combine(dst, "mi cancion.txt")));
        Assert.Equal("exe 1", File.ReadAllText(Path.Combine(old, AppUpdater.ExeName)));
        Assert.Empty(Directory.GetFileSystemEntries(dst, "*.nuevo"));
    }

    [Fact]
    public void A_swap_that_fails_puts_everything_back()
    {
        var (src, dst, old) = Folders();
        using (File.Open(Path.Combine(dst, AppUpdater.ExeName), FileMode.Open, FileAccess.Read, FileShare.Read))      // in use
            Assert.ThrowsAny<IOException>(() => AppUpdater.Swap(src, dst, old));
        Assert.Equal("exe 1", File.ReadAllText(Path.Combine(dst, AppUpdater.ExeName)));
        Assert.Equal("a 1", File.ReadAllText(Path.Combine(dst, "tools", "a.py")));
        Assert.True(File.Exists(Path.Combine(dst, "tools", "viejo.py")));
        Assert.False(File.Exists(Path.Combine(dst, "nuevo.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(dst, "*.nuevo"));
    }

    [Fact]
    public async Task The_strip_installs_in_the_public_edition_and_only_tells_in_the_personal_one()
    {
        var personal = new UpdateViewModel(Make(), installs: false);
        await personal.CheckAsync(asked: false);
        Assert.True(personal.IsVisible && personal.HasPage && !personal.IsReady);
        Assert.Equal(0, _downloads);

        var pub = new UpdateViewModel(Make(), installs: true);
        await pub.CheckAsync(asked: false);
        Assert.True(pub.IsReady);
        Assert.Contains("1.21.0", pub.Text);

        var same = new UpdateViewModel(Make("1.21.0.0"), installs: true);
        await same.CheckAsync(asked: false);
        Assert.False(same.IsVisible);
        await same.CheckAsync(asked: true);
        Assert.Contains("última", same.Text);
    }

    [Fact]
    public void The_program_opened_normally_is_not_an_installer()
    {
        Assert.False(AppUpdater.RunInstaller([]));
        Assert.False(AppUpdater.RunInstaller([@"C:\canciones\una"]));
    }
}
