namespace MidiLyricEditor.Services.VocalAi;

/// <summary>YouTube turned the download away in the way it does with an old yt-dlp.</summary>
public sealed class DownloaderOutdatedException(string message) : InvalidOperationException(message);

/// <summary>
/// YouTube changes often and old versions of yt-dlp stop working: when a call fails for that reason, yt-dlp is
/// updated and the call made again, once. In a list of songs that all fail, it is updated only the first time.
/// </summary>
public sealed class DownloaderRetry(Func<IProgress<string>?, CancellationToken, Task> update,
                                    Func<CancellationToken, Task<string>> version, Func<DateTime>? clock = null)
{
    public static readonly TimeSpan Pause = TimeSpan.FromHours(1);

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime? _tried;

    /// <param name="call">Gets whether it is the last try: then it must do what it can with the yt-dlp there is.</param>
    public async Task<T> RunAsync<T>(Func<bool, Task<T>> call, IProgress<VocalAiProgress>? progress, IProgress<string>? log, CancellationToken ct)
    {
        try { return await call(false); }
        catch (DownloaderOutdatedException ex)
        {
            AppLog.Write("yt-dlp outdated? " + ex.Message);
        }
        await UpdateAsync(progress, log, ct);
        return await call(true);
    }

    private async Task UpdateAsync(IProgress<VocalAiProgress>? progress, IProgress<string>? log, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_tried is { } t && _clock() - t < Pause) return;
            log?.Report(L.T("   YouTube rechaza la descarga: se actualiza yt-dlp y se prueba otra vez…"));
            progress?.Report(new VocalAiProgress("fetch", 1, L.T("Actualizando el descargador…")));
            var before = await version(ct);
            await update(null, ct);
            var after = await version(ct);
            log?.Report(before == after ? L.F($"   yt-dlp ya estaba al día ({after}).") : L.F($"   yt-dlp actualizado: {before} → {after}."));
            _tried = _clock();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)      // no connection, no uv…: the song may still come from another upload
        {
            _tried = _clock();
            log?.Report(L.X("   AVISO: no se pudo actualizar yt-dlp ({0}): se sigue con el que hay.", ex.Message));
            AppLog.Error("yt-dlp update", ex);
        }
        finally { _gate.Release(); }
    }
}
