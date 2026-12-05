using Xunit.Abstractions;

namespace NoPlayer.Core.Tests;

public sealed class PlaybackRefreshTests(ITestOutputHelper output)
{
    [Fact]
    public async Task APositionEventReadsTheNativeStateOnce()
    {
        using var files = new TestFiles();
        var backend = new FakePlaybackBackend();
        using var player = new VlcPlayerEngine(backend);
        player.Open(files.Write("movie.mp4"));
        var reads = backend.SnapshotReads;
        var changed = Signal();
        player.StateChanged += (_, _) => changed.TrySetResult();
        backend.State = backend.State with { PositionMs = 1234 };

        backend.RaiseStateChanged();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1234, player.Snapshot.PositionMs);
        output.WriteLine("Native snapshot reads for one position event: {0}", backend.SnapshotReads - reads);
        Assert.Equal(1, backend.SnapshotReads - reads);
    }

    [Fact]
    public async Task ACallbackBurstDoesNotAllocateAWorkItemPerEventOrLoseTheLatestState()
    {
        using var files = new TestFiles();
        var backend = new FakePlaybackBackend();
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var player = new VlcPlayerEngine(backend);
        player.Open(files.Write("movie.mp4"));
        var changed = Signal();
        player.StateChanged += (_, _) => changed.TrySetResult();
        backend.BeforeSnapshotRead = () =>
        {
            reading.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)), "The blocked read was not released.");
        };
        backend.RaiseStateChanged();
        Assert.True(reading.Wait(TimeSpan.FromSeconds(5)), "The native read did not start.");
        long allocated;
        try
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                backend.RaiseStateChanged();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            backend.State = backend.State with { PositionMs = 4321 };
        }
        finally
        {
            release.Set();
        }
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4321, player.Snapshot.PositionMs);
        output.WriteLine("Bytes allocated on the callback thread for 1000 pending events: {0}", allocated);
        Assert.InRange(allocated, 0, 32_768);
    }

    [Fact]
    public async Task AFailureSurvivesCoalescingWithOrdinaryStateEvents()
    {
        using var files = new TestFiles();
        var backend = new FakePlaybackBackend();
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var player = new VlcPlayerEngine(backend);
        player.Open(files.Write("movie.mp4"));
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Error += (_, message) => failed.TrySetResult(message);
        backend.BeforeSnapshotRead = () =>
        {
            reading.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)), "The blocked read was not released.");
        };
        backend.RaiseStateChanged();
        Assert.True(reading.Wait(TimeSpan.FromSeconds(5)), "The native read did not start.");
        try
        {
            backend.RaiseError();
            for (var i = 0; i < 100; i++)
                backend.RaiseStateChanged();
        }
        finally
        {
            release.Set();
        }

        Assert.Contains("movie.mp4", await failed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
