using MidiLyricEditor.Services.VocalAi;
using Xunit;

namespace MidiLyricEditor.Tests;

public class DownloaderRetryTests
{
    private int _updates;
    private DateTime _now = new(2026, 12, 26);
    private readonly List<bool> _calls = [];

    private DownloaderRetry Make(Exception? updateFails = null) => new(
        (_, _) => { _updates++; return updateFails is null ? Task.CompletedTask : Task.FromException(updateFails); },
        _ => Task.FromResult(_updates == 0 ? "2026.01.01" : "2026.12.12"), () => _now);

    /// <summary>Turned away until the last try.</summary>
    private Task<string> Blocked(bool lastTry)
    {
        _calls.Add(lastTry);
        return lastTry ? Task.FromResult("ok") : Task.FromException<string>(new DownloaderOutdatedException("HTTP Error 403"));
    }

    [Fact]
    public async Task Updates_and_tries_again()
    {
        Assert.Equal("ok", await Make().RunAsync(Blocked, null, null, default));
        Assert.Equal(1, _updates);
        Assert.Equal([false, true], _calls);
    }

    [Fact]
    public async Task Leaves_other_errors_and_good_calls_alone()
    {
        var r = Make();
        Assert.Equal(7, await r.RunAsync(_ => Task.FromResult(7), null, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => r.RunAsync<int>(_ => throw new InvalidOperationException("Private video"), null, null, default));
        Assert.Equal(0, _updates);
    }

    [Fact]
    public async Task A_list_that_fails_updates_once_an_hour()
    {
        var r = Make();
        for (int i = 0; i < 3; i++) await r.RunAsync(Blocked, null, null, default);
        Assert.Equal(1, _updates);
        _now += TimeSpan.FromHours(2);
        await r.RunAsync(Blocked, null, null, default);
        Assert.Equal(2, _updates);
    }

    [Fact]
    public async Task Goes_on_when_the_update_fails()
        => Assert.Equal("ok", await Make(new InvalidOperationException("sin conexión")).RunAsync(Blocked, null, null, default));

    [Fact]
    public async Task The_last_try_failing_is_the_error_shown()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Make().RunAsync<int>(
            last => throw (last ? new InvalidOperationException("sigue sin poder") : new DownloaderOutdatedException("403")), null, null, default));
        Assert.Equal("sigue sin poder", ex.Message);
        Assert.Equal(1, _updates);
    }

    [Fact]
    public async Task Cancelling_does_not_try_again()
    {
        var r = new DownloaderRetry((_, _) => throw new OperationCanceledException(), _ => Task.FromResult(""));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.RunAsync(Blocked, null, null, default));
        Assert.Equal([false], _calls);
    }
}
