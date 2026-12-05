namespace NoPlayer.Core.Tests;

internal sealed class FakePlaybackBackend : IPlaybackBackend
{
    [ThreadStatic] private static bool _insideCallback;
    public object NativePlayer { get; } = new();
    public bool IsSeekable { get; set; } = true;
    public bool HasEnded { get; set; }
    internal bool InsideCallback => _insideCallback;
    internal bool PlaySucceeds { get; set; } = true;
    internal bool ControlsSucceed { get; set; } = true;
    internal bool DelaysAvailable { get; set; } = true;
    internal bool WaitForStopCallback { get; set; }
    internal bool ErrorOnStop { get; set; }
    internal int PlayCalls { get; private set; }
    internal int StopCalls { get; private set; }
    internal int DisposeCalls { get; private set; }
    internal int SnapshotReads { get; private set; }
    internal Action? BeforeSnapshotRead { get; set; }
    internal string? OpenedPath { get; private set; }
    internal string? SubtitlePath { get; private set; }
    internal List<long> Seeks { get; } = [];
    internal PlayerSnapshot State { get; set; } = new() { DurationMs = 60_000 };
    public event EventHandler? StateChanged;
    public event EventHandler? PlaybackError;

    public PlayerSnapshot ReadSnapshot()
    {
        ObjectDisposedException.ThrowIf(DisposeCalls != 0, this);
        SnapshotReads++;
        BeforeSnapshotRead?.Invoke();
        return State;
    }

    public void Open(string path)
    {
        OpenedPath = path;
        HasEnded = false;
        State = State with { PositionMs = 0, Volume = 100, IsMuted = false, Rate = 1, AudioDelayMs = 0, SubtitleDelayMs = 0 };
    }

    public bool Play()
    {
        PlayCalls++;
        State = State with { IsPlaying = PlaySucceeds };
        return PlaySucceeds;
    }

    public void Pause() => State = State with { IsPlaying = false };

    public void Stop()
    {
        StopCalls++;
        State = State with { IsPlaying = false, PositionMs = 0 };
        HasEnded = false;
        if (ErrorOnStop)
            RaiseError();
        if (WaitForStopCallback && !Task.Run(RaiseStateChanged).Wait(TimeSpan.FromSeconds(3)))
            throw new TimeoutException("The native stop callback was blocked by the engine.");
    }

    public void Seek(long milliseconds)
    {
        Seeks.Add(milliseconds);
        State = State with { PositionMs = milliseconds };
    }

    public void SetVolume(int volume) => State = State with { Volume = volume };
    public void SetMuted(bool muted) => State = State with { IsMuted = muted };

    public bool SetRate(float rate)
    {
        if (ControlsSucceed)
            State = State with { Rate = rate };
        return ControlsSucceed;
    }

    public bool SetAudioTrack(int id)
    {
        if (ControlsSucceed)
            State = State with { AudioTrackId = id };
        return ControlsSucceed;
    }

    public bool SetSubtitleTrack(int id)
    {
        if (ControlsSucceed)
            State = State with { SubtitleTrackId = id };
        return ControlsSucceed;
    }

    public bool SetAudioDelay(long milliseconds)
    {
        if (DelaysAvailable)
            State = State with { AudioDelayMs = milliseconds };
        return DelaysAvailable;
    }

    public bool SetSubtitleDelay(long milliseconds)
    {
        if (DelaysAvailable)
            State = State with { SubtitleDelayMs = milliseconds };
        return DelaysAvailable;
    }

    public bool AddSubtitle(string path)
    {
        SubtitlePath = path;
        return ControlsSucceed;
    }

    internal void RaiseStateChanged() => Raise(StateChanged);
    internal void RaiseError() => Raise(PlaybackError);

    private void Raise(EventHandler? handler)
    {
        _insideCallback = true;
        try
        {
            handler?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _insideCallback = false;
        }
    }

    public void Dispose() => DisposeCalls++;
}
