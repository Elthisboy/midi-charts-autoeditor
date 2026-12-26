namespace MidiLyricEditor.Services;

/// <summary>
/// Implemented by every editor that owns audio playback (Vocals, MIDI, Instrument).
/// Registered with <see cref="PlaybackManager"/> so the manager can pause/stop
/// other editors when one starts playing.
/// </summary>
public interface IPlaybackController
{
    /// <summary>Unique identifier for this editor ("vocals" | "midi" | "instrument").</summary>
    string EditorId { get; }

    /// <summary>Start or resume playback.</summary>
    void Play();

    /// <summary>Pause playback, preserving the current position.</summary>
    void Pause();

    /// <summary>Stop playback and rewind to the beginning.</summary>
    void Stop();

    /// <summary>Seek to <paramref name="ms"/> without changing play/pause state.</summary>
    void SetPosition(double ms);
}

/// <summary>
/// Application-wide singleton that enforces the "only one editor plays at a time" rule.
///
/// Usage:
///   1. Each editor calls <see cref="Register"/> on creation and <see cref="Unregister"/> on close.
///   2. Before starting playback an editor calls <see cref="NotifyPlay"/>; the manager
///      immediately pauses every other registered editor.
///   3. <see cref="PauseAll"/> is called when a secondary editor window opens, so the
///      Vocals Editor is paused before the new window appears.
/// </summary>
public sealed class PlaybackManager
{
    // ── Singleton ─────────────────────────────────────────────────────
    public static PlaybackManager Instance { get; } = new();
    private PlaybackManager() { }

    // ── State ─────────────────────────────────────────────────────────
    private readonly object _lock = new();
    private readonly Dictionary<string, IPlaybackController> _controllers = new();

    // ── Registration ──────────────────────────────────────────────────

    /// <summary>Register (or replace) an editor controller.</summary>
    public void Register(IPlaybackController controller)
    {
        lock (_lock) _controllers[controller.EditorId] = controller;
    }

    /// <summary>Remove an editor controller (call when the editor window closes).</summary>
    public void Unregister(string editorId)
    {
        lock (_lock) _controllers.Remove(editorId);
    }

    // ── Coordination ──────────────────────────────────────────────────

    /// <summary>
    /// Called by <paramref name="activeEditorId"/> just before it begins playing.
    /// Pauses every other registered controller so only one editor plays at a time.
    /// </summary>
    public void NotifyPlay(string activeEditorId)
    {
        List<IPlaybackController> others;
        lock (_lock)
            others = _controllers.Values
                .Where(c => c.EditorId != activeEditorId)
                .ToList();

        foreach (var c in others)
            c.Pause();
    }

    /// <summary>Pause every registered editor unconditionally.</summary>
    public void PauseAll()
    {
        List<IPlaybackController> all;
        lock (_lock) all = [.. _controllers.Values];
        foreach (var c in all) c.Pause();
    }

    /// <summary>Stop every registered editor unconditionally.</summary>
    public void StopAll()
    {
        List<IPlaybackController> all;
        lock (_lock) all = [.. _controllers.Values];
        foreach (var c in all) c.Stop();
    }
}
