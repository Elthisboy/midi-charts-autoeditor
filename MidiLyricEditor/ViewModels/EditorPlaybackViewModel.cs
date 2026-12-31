using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// Lightweight playback ViewModel for secondary editor windows (MIDI Editor, Instrument Editor).
///
/// Each secondary window receives one instance via <see cref="MainWindow"/> code-behind.
/// The VM owns its own <see cref="AudioPlaybackService"/> instance so its transport
/// position is independent of the Vocals Editor.  Both load the same audio file path
/// so the music is in sync when the user chooses to play from either window.
///
/// Registers itself with <see cref="PlaybackManager"/> on construction and unregisters
/// (and disposes the audio stream) when <see cref="Dispose"/> is called.
///
/// The hosting window or code-behind typically subscribes to <see cref="PositionChanged"/>
/// to forward the running playhead position to the note-editing ViewModel
/// (e.g. <c>PianoRollViewModel.CurrentTimeMs</c> or
/// <c>InstrumentEditorViewModel.CurrentTimeMs</c>).
/// </summary>
public sealed class EditorPlaybackViewModel : INotifyPropertyChanged, IPlaybackController, IDisposable
{
    // ── Audio + timer ─────────────────────────────────────────────────
    private readonly AudioPlaybackService _audio  = new();
    private readonly DispatcherTimer      _timer;

    // ── Backing fields ────────────────────────────────────────────────
    private bool   _isPlaying;
    private string _playPauseLabel = L.T("Reproducir");
    private double _currentTimeMs;
    private double _totalTimeMs;
    private bool   _isLoaded;

    // ── Public surface ────────────────────────────────────────────────

    /// <inheritdoc cref="IPlaybackController.EditorId"/>
    public string EditorId { get; }

    /// <summary>True after <see cref="LoadAudio"/> succeeds.</summary>
    public bool IsLoaded
    {
        get => _isLoaded;
        private set { _isLoaded = value; OnPropertyChanged(); RefreshCommands(); }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set { _isPlaying = value; OnPropertyChanged(); }
    }

    /// <summary>Button label that toggles between "Reproducir" and "Pausar".</summary>
    public string PlayPauseLabel
    {
        get => _playPauseLabel;
        private set { _playPauseLabel = value; OnPropertyChanged(); }
    }

    /// <summary>Current playback position in milliseconds.</summary>
    public double CurrentTimeMs
    {
        get => _currentTimeMs;
        private set { _currentTimeMs = value; OnPropertyChanged(); }
    }

    /// <summary>Total audio duration in milliseconds.</summary>
    public double TotalTimeMs
    {
        get => _totalTimeMs;
        private set { _totalTimeMs = value; OnPropertyChanged(); }
    }

    public ICommand PlayPauseCommand { get; }
    public ICommand StopCommand      { get; }

    /// <summary>
    /// Fired on every timer tick while playing.
    /// Subscribers use this to keep the note-editor's playhead in sync.
    /// </summary>
    public event Action<double>? PositionChanged;

    // ── Construction / teardown ───────────────────────────────────────

    public EditorPlaybackViewModel(string editorId)
    {
        EditorId = editorId;
        _audio.Owner = editorId;

        PlayPauseCommand = new RelayCommand(TogglePlayPause, () => _isLoaded);
        StopCommand      = new RelayCommand(DoStop,          () => _isLoaded);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += OnTimerTick;

        // When the hardware buffer runs out (end of file or error) → reset UI state
        _audio.PlaybackStopped += (_, _) =>
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                IsPlaying      = false;
                PlayPauseLabel = L.T("Reproducir");
                _timer.Stop();
                CurrentTimeMs = _audio.CurrentTime.TotalMilliseconds;
                PositionChanged?.Invoke(CurrentTimeMs);
            });

        PlaybackManager.Instance.Register(this);
    }

    // ── Audio loading ─────────────────────────────────────────────────

    /// <summary>
    /// Loads the audio file at <paramref name="path"/> into the private audio service.
    /// Returns true on success.  The file is expected to already exist (validated by caller).
    /// </summary>
    public bool LoadAudio(string path) => LoadAudio([path]);

    /// <summary>The notes the synth plays along with the song (a voice of the piano roll); empty = silent.</summary>
    public void SetSynthNotes(IEnumerable<SynthNote> notes) => _audio.SetSynthNotes(notes);

    /// <summary>Playing speed without changing the pitch (1 = normal).</summary>
    public float PlaybackSpeed
    {
        get => _audio.PlaybackSpeed;
        set { _audio.PlaybackSpeed = value; OnPropertyChanged(); }
    }

    /// <summary>Beats for the metronome (ms, and whether each one starts a bar).</summary>
    public void SetBeats(IEnumerable<(double Ms, bool Bar)> beats) => _audio.SetBeats(beats);

    /// <summary>Metronome level (0 = off).</summary>
    public float ClickVolume
    {
        get => _audio.ClickVolume;
        set { _audio.ClickVolume = value; OnPropertyChanged(); }
    }

    /// <summary>Synth fader, linear 0–1.</summary>
    public float SynthVolume
    {
        get => _audio.SynthVolume;
        set { _audio.SynthVolume = value; OnPropertyChanged(); }
    }

    /// <summary>Loads one file or a set of stems mixed together (same as the main window).</summary>
    public bool LoadAudio(string[] paths)
    {
        if (paths.Length == 0) return false;
        try
        {
            if (paths.Length == 1) _audio.Load(paths[0]);
            else                   _audio.LoadStems(paths);
            TotalTimeMs = _audio.TotalTime.TotalMilliseconds;
            IsLoaded    = true;
            return true;
        }
        catch
        {
            IsLoaded = false;
            return false;
        }
    }

    // ── Transport ─────────────────────────────────────────────────────

    private void TogglePlayPause()
    {
        if (_audio.IsPlaying)
        {
            _audio.Pause();
            IsPlaying      = false;
            PlayPauseLabel = L.T("Reproducir");
            _timer.Stop();
        }
        else
        {
            // Pause all other editors BEFORE starting so there is no brief overlap
            PlaybackManager.Instance.NotifyPlay(EditorId);
            _audio.Play();
            IsPlaying      = true;
            PlayPauseLabel = L.T("Pausar");
            _timer.Start();
        }
    }

    private void DoStop()
    {
        _audio.Stop();
        IsPlaying      = false;
        PlayPauseLabel = L.T("Reproducir");
        _timer.Stop();
        CurrentTimeMs = 0;
        PositionChanged?.Invoke(0);
    }

    private void OnTimerTick(object? s, EventArgs e)
    {
        CurrentTimeMs = _audio.CurrentTime.TotalMilliseconds;
        PositionChanged?.Invoke(CurrentTimeMs);
    }

    // ── IPlaybackController ───────────────────────────────────────────

    void IPlaybackController.Play()
    {
        if (!_isLoaded || _audio.IsPlaying) return;
        TogglePlayPause();
    }

    void IPlaybackController.Pause()
    {
        if (_audio.IsPlaying)
            TogglePlayPause();
    }

    void IPlaybackController.Stop() => DoStop();

    void IPlaybackController.SetPosition(double ms)
    {
        _audio.Seek(TimeSpan.FromMilliseconds(ms));
        CurrentTimeMs = ms;
        PositionChanged?.Invoke(ms);
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private void RefreshCommands()
    {
        (PlayPauseCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (StopCommand      as RelayCommand)?.RaiseCanExecuteChanged();
    }

    // ── IDisposable ───────────────────────────────────────────────────

    public void Dispose()
    {
        _timer.Stop();
        PlaybackManager.Instance.Unregister(EditorId);
        _audio.Dispose();
    }

    // ── INPC ─────────────────────────────────────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
