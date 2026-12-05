namespace NoPlayer.Core;

/// <summary>A local-file player backed by LibVLC. The instance owns its native resources.</summary>
public sealed class VlcPlayerEngine : IPlayerEngine
{
    private readonly object _gate = new();
    private readonly object _refreshGate = new();
    private readonly IPlaybackBackend _backend;
    private PlayerSnapshot _snapshot = new();
    private string? _path;
    private long _durationMs;
    private long? _pendingSeek;
    private int _volume = 100;
    private bool _muted;
    private float _rate = 1f;
    private bool _audioSettingsPending;
    private long _audioDelayMs;
    private long _subtitleDelayMs;
    private bool _audioDelayPending;
    private bool _subtitleDelayPending;
    private int _generation;
    private int _refreshGeneration;
    private bool _refreshQueued;
    private bool _refreshPending;
    private bool _refreshFailed;
    private bool _disposed;

    public VlcPlayerEngine() : this(new VlcPlaybackBackend()) { }

    internal VlcPlayerEngine(IPlaybackBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _backend.StateChanged += BackendChanged;
        _backend.PlaybackError += BackendFailed;
    }

    public object NativePlayer
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _backend.NativePlayer;
            }
        }
    }

    public PlayerSnapshot Snapshot => Volatile.Read(ref _snapshot);
    public event EventHandler? StateChanged;
    public event EventHandler<string>? Error;

    public void Open(string path)
    {
        string? error;
        lock (_gate)
        {
            ThrowIfDisposed();
            var normalized = LocalFile.RequireExisting(path);
            if (_path is not null)
                _backend.Stop();
            _generation++;
            _pendingSeek = null;
            _audioSettingsPending = true;
            if (!LocalFile.Comparer.Equals(_path, normalized))
                _audioDelayMs = _subtitleDelayMs = 0;
            _audioDelayPending = _subtitleDelayPending = true;
            _durationMs = 0;
            _path = normalized;
            _backend.Open(normalized);
            error = _backend.Play() ? null : PlaybackErrorMessage();
            ApplySettings();
            RefreshSnapshot();
        }
        Notify(error);
    }

    public void Play()
    {
        string? error;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_path is null)
                return;
            if (_backend.HasEnded)
            {
                _backend.Stop();
                _generation++;
            }
            _audioSettingsPending = true;
            _audioDelayPending = _subtitleDelayPending = true;
            error = _backend.Play() ? null : PlaybackErrorMessage();
            ApplySettings();
            ApplyPendingSeek();
            RefreshSnapshot();
        }
        Notify(error);
    }

    public void Pause()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_path is null)
                return;
            _backend.Pause();
            RefreshSnapshot();
        }
        Notify();
    }

    public void Stop()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_path is null)
                return;
            _backend.Stop();
            _generation++;
            _pendingSeek = null;
            _audioSettingsPending = false;
            _audioDelayPending = _subtitleDelayPending = false;
            RefreshSnapshot();
            _snapshot = _snapshot with { IsPlaying = false, PositionMs = 0 };
        }
        Notify();
    }

    public void Seek(long milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        lock (_gate)
        {
            ThrowIfDisposed();
            RequireMedia();
            _pendingSeek = ClampPosition(milliseconds);
            ApplyPendingSeek();
            RefreshSnapshot();
        }
        Notify();
    }

    public void SetVolume(int volume)
    {
        if (volume is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(volume), "Volume must be between 0 and 100.");
        lock (_gate)
        {
            ThrowIfDisposed();
            _volume = volume;
            _backend.SetVolume(volume);
            RefreshSnapshot();
        }
        Notify();
    }

    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _muted = muted;
            _backend.SetMuted(muted);
            RefreshSnapshot();
        }
        Notify();
    }

    public void SetRate(float rate)
    {
        if (!float.IsFinite(rate) || rate is < 0.25f or > 4f)
            throw new ArgumentOutOfRangeException(nameof(rate), "Playback speed must be between 0.25 and 4.");
        string? error = null;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_backend.SetRate(rate))
                _rate = rate;
            else
                error = "This media cannot play at the selected speed.";
            RefreshSnapshot();
        }
        Notify(error);
    }

    public void SetAudioTrack(int id) => SetTrack(id, subtitle: false);
    public void SetSubtitleTrack(int id) => SetTrack(id, subtitle: true);
    public void SetAudioDelay(long milliseconds) => SetDelay(milliseconds, subtitle: false);
    public void SetSubtitleDelay(long milliseconds) => SetDelay(milliseconds, subtitle: true);

    public void AddSubtitle(string path)
    {
        string? error;
        lock (_gate)
        {
            ThrowIfDisposed();
            var normalized = LocalFile.RequireExisting(path);
            RequireMedia();
            error = _backend.AddSubtitle(normalized) ? null : "The subtitle file could not be loaded.";
            RefreshSnapshot();
        }
        Notify(error);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _generation++;
            _backend.StateChanged -= BackendChanged;
            _backend.PlaybackError -= BackendFailed;
            _backend.Dispose();
            _snapshot = _snapshot with { IsPlaying = false };
        }
    }

    private void SetTrack(int id, bool subtitle)
    {
        string? error = null;
        lock (_gate)
        {
            ThrowIfDisposed();
            var state = _backend.ReadSnapshot();
            var tracks = subtitle ? state.SubtitleTracks : state.AudioTracks;
            if (id != -1 && !tracks.Any(track => track.Id == id))
                throw new ArgumentOutOfRangeException(nameof(id), "The selected track is not available.");
            if (_path is null)
                return;
            if (!(subtitle ? _backend.SetSubtitleTrack(id) : _backend.SetAudioTrack(id)))
                error = subtitle ? "The subtitle track could not be selected." : "The audio track could not be selected.";
            RefreshSnapshot();
        }
        Notify(error);
    }

    private void ApplySettings()
    {
        _backend.SetRate(_rate);
        ApplyAudioSettings();
        ApplyPendingDelays();
    }

    private void SetDelay(long milliseconds, bool subtitle)
    {
        if (milliseconds is < -60_000 or > 60_000)
            throw new ArgumentOutOfRangeException(nameof(milliseconds), "Delay must be between -60000 and 60000 milliseconds.");
        lock (_gate)
        {
            ThrowIfDisposed();
            RequireMedia();
            if (subtitle)
            {
                _subtitleDelayMs = milliseconds;
                _subtitleDelayPending = true;
            }
            else
            {
                _audioDelayMs = milliseconds;
                _audioDelayPending = true;
            }
            ApplyPendingDelays();
            RefreshSnapshot();
        }
        Notify();
    }

    private void ApplyPendingDelays()
    {
        // VLC rejects delay changes until its input exists. Retry after a playback state callback.
        if (_audioDelayPending && _backend.SetAudioDelay(_audioDelayMs))
            _audioDelayPending = false;
        if (_subtitleDelayPending && _backend.SetSubtitleDelay(_subtitleDelayMs))
            _subtitleDelayPending = false;
    }

    private void ApplyAudioSettings()
    {
        _backend.SetVolume(_volume);
        _backend.SetMuted(_muted);
    }

    private bool ApplyPendingSeek()
    {
        if (_pendingSeek is not { } position || !_backend.IsSeekable)
            return false;
        _backend.Seek(ClampPosition(position));
        _pendingSeek = null;
        return true;
    }

    private void RefreshSnapshot(PlayerSnapshot? state = null)
    {
        state ??= _backend.ReadSnapshot();
        if (state.DurationMs > 0)
            _durationMs = state.DurationMs;
        _snapshot = state with
        {
            Path = _path,
            PositionMs = ClampPosition(_pendingSeek ?? Math.Max(0, state.PositionMs)),
            DurationMs = _durationMs,
            Volume = _volume,
            IsMuted = _muted,
            Rate = _rate,
            AudioDelayMs = _audioDelayMs,
            SubtitleDelayMs = _subtitleDelayMs
        };
    }

    private long ClampPosition(long position) =>
        _durationMs > 0 ? Math.Min(position, _durationMs) : position;

    private void BackendChanged(object? sender, EventArgs args) => QueueRefresh(failed: false);
    private void BackendFailed(object? sender, EventArgs args) => QueueRefresh(failed: true);

    private void QueueRefresh(bool failed)
    {
        // Never call VLC, take the player lock, or invoke UI subscribers on a VLC callback thread.
        var generation = Volatile.Read(ref _generation);
        lock (_refreshGate)
        {
            if (generation != Volatile.Read(ref _generation))
                return;
            if (_refreshGeneration != generation)
            {
                _refreshGeneration = generation;
                _refreshFailed = false;
            }
            _refreshPending = true;
            _refreshFailed |= failed;
            if (_refreshQueued)
                return;
            _refreshQueued = true;
        }
        ThreadPool.QueueUserWorkItem(static state => ((VlcPlayerEngine)state!).DrainRefresh(), this);
    }

    private void DrainRefresh()
    {
        while (true)
        {
            int generation;
            bool failed;
            lock (_refreshGate)
            {
                if (!_refreshPending)
                {
                    _refreshQueued = false;
                    return;
                }
                generation = _refreshGeneration;
                failed = _refreshFailed;
                _refreshPending = _refreshFailed = false;
            }
            string? error = null;
            lock (_gate)
            {
                if (_disposed || generation != _generation)
                    continue;
                var state = _backend.ReadSnapshot();
                // VLC reports volume -1 until an audio output exists; early writes are ignored.
                if (_audioSettingsPending && state.Volume >= 0)
                {
                    _audioSettingsPending = false;
                    ApplyAudioSettings();
                }
                if (state.IsPlaying)
                    ApplyPendingDelays();
                RefreshSnapshot(state);
                if (ApplyPendingSeek())
                    RefreshSnapshot();
                if (failed)
                {
                    _pendingSeek = null;
                    _snapshot = _snapshot with { IsPlaying = false };
                    error = PlaybackErrorMessage();
                }
            }
            Notify(error);
        }
    }

    private void Notify(string? error = null)
    {
        StateChanged?.Invoke(this, EventArgs.Empty);
        if (error is not null)
            Error?.Invoke(this, error);
    }

    private string PlaybackErrorMessage() =>
        $"Cannot play \"{System.IO.Path.GetFileName(_path)}\". The file may be damaged or use an unsupported format.";

    private void RequireMedia()
    {
        if (_path is null)
            throw new InvalidOperationException("Open a media file first.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
