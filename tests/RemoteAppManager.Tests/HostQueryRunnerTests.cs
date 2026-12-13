using RemoteAppManager.Core.Helpers;
using Xunit;

namespace RemoteAppManager.Tests;

public class HostQueryRunnerTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Timeout_KeepsActualWorkerSlotUntilWorkFinishes()
    {
        var runner = new HostQueryRunner(1, TimeSpan.Zero);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        var first = runner.RunAsync("wts:a", "a", () =>
        {
            started.Set();
            release.Wait();
            finished.Set();
            return 1;
        }, TimeSpan.FromMilliseconds(200), CancellationToken.None);

        try
        {
            Assert.True(started.Wait(WaitLimit));
            await Assert.ThrowsAsync<TimeoutException>(() => first);
            Assert.False(finished.IsSet);
            int rejectedCalls = 0;
            await Assert.ThrowsAsync<HostQuerySkippedException>(() => runner.RunAsync(
                "wts:b", "b", () => Interlocked.Increment(ref rejectedCalls), WaitLimit, CancellationToken.None));
            Assert.Equal(0, rejectedCalls);
        }
        finally
        {
            release.Set();
            Assert.True(finished.Wait(WaitLimit));
        }

        Assert.Equal(2, await RunAfterSlotReleased(runner, "wts:b", "b", () => 2));
    }

    [Fact]
    public async Task Cancellation_KeepsActualWorkerSlotUntilWorkFinishes()
    {
        var runner = new HostQueryRunner(1, TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        var first = runner.RunAsync("wts:a", "a", () =>
        {
            started.Set();
            release.Wait();
            finished.Set();
            return 1;
        }, WaitLimit, cancellation.Token);

        try
        {
            Assert.True(started.Wait(WaitLimit));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.False(finished.IsSet);
            await Assert.ThrowsAsync<HostQuerySkippedException>(() => runner.RunAsync(
                "wts:b", "b", () => 2, WaitLimit, CancellationToken.None));
        }
        finally
        {
            release.Set();
            Assert.True(finished.Wait(WaitLimit));
        }

        Assert.Equal(2, await RunAfterSlotReleased(runner, "wts:b", "b", () => 2));
    }

    [Fact]
    public async Task SameKey_JoinsExistingWorkerWithoutCallingSecondDelegate()
    {
        var runner = new HostQueryRunner(2, TimeSpan.Zero);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var first = runner.RunAsync("wts:a", "a", () =>
        {
            Interlocked.Increment(ref calls);
            started.Set();
            release.Wait();
            return 42;
        }, WaitLimit, CancellationToken.None);

        try
        {
            Assert.True(started.Wait(WaitLimit));
            var second = runner.RunAsync("wts:a", "a", () =>
            {
                Interlocked.Increment(ref calls);
                return -1;
            }, WaitLimit, CancellationToken.None);
            Assert.False(second.IsCompleted);
            release.Set();
            Assert.Equal(42, await first);
            Assert.Equal(42, await second);
            Assert.Equal(1, calls);
        }
        finally
        {
            release.Set();
            await first;
        }
    }

    [Fact]
    public async Task TimedOutKey_CanStillJoinItsRunningWorkerDuringCooldown()
    {
        var runner = new HostQueryRunner(1, TimeSpan.FromMinutes(1));
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        int duplicateCalls = 0;
        var first = runner.RunAsync("wts:a", "a", () =>
        {
            started.Set();
            release.Wait();
            finished.Set();
            return 42;
        }, TimeSpan.FromMilliseconds(200), CancellationToken.None);

        try
        {
            Assert.True(started.Wait(WaitLimit));
            await Assert.ThrowsAsync<TimeoutException>(() => first);
            var joined = runner.RunAsync("wts:a", "a", () => Interlocked.Increment(ref duplicateCalls),
                WaitLimit, CancellationToken.None);
            Assert.False(joined.IsCompleted);
            release.Set();
            Assert.Equal(42, await joined);
            Assert.Equal(0, duplicateCalls);
        }
        finally
        {
            release.Set();
            Assert.True(finished.Wait(WaitLimit));
        }
    }

    [Fact]
    public async Task DifferentQueryOnSameHost_IsRejectedEvenWithFreeGlobalSlot()
    {
        var runner = new HostQueryRunner(2, TimeSpan.Zero);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = runner.RunAsync("wts:HOST", "HOST", () =>
        {
            started.Set();
            release.Wait();
            return 1;
        }, WaitLimit, CancellationToken.None);

        try
        {
            Assert.True(started.Wait(WaitLimit));
            int rejectedCalls = 0;
            await Assert.ThrowsAsync<HostQuerySkippedException>(() => runner.RunAsync(
                "metrics:host", "host", () => Interlocked.Increment(ref rejectedCalls), WaitLimit, CancellationToken.None));
            Assert.Equal(0, rejectedCalls);
            Assert.Equal(3, await runner.RunAsync("wts:other", "other", () => 3, WaitLimit, CancellationToken.None));
        }
        finally
        {
            release.Set();
            await first;
        }
    }

    [Fact]
    public async Task GlobalLimit_RejectsThirdHostWithoutStartingOrQueuingItsWork()
    {
        var runner = new HostQueryRunner(2, TimeSpan.Zero);
        using var started = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        int rejectedCalls = 0;
        int Work()
        {
            started.Signal();
            release.Wait();
            return 1;
        }
        var first = runner.RunAsync("wts:a", "a", Work, WaitLimit, CancellationToken.None);
        var second = runner.RunAsync("wts:b", "b", Work, WaitLimit, CancellationToken.None);

        try
        {
            Assert.True(started.Wait(WaitLimit));
            await Assert.ThrowsAsync<HostQuerySkippedException>(() => runner.RunAsync(
                "wts:c", "c", () => Interlocked.Increment(ref rejectedCalls), WaitLimit, CancellationToken.None));
            Assert.Equal(0, rejectedCalls);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(first, second);
        }

        Assert.Equal(2, await RunAfterSlotReleased(runner, "wts:d", "d", () => 2));
        Assert.Equal(0, rejectedCalls);
    }

    [Fact]
    public async Task TimedOutWmiLeavesRoomForWtsAndSkippedWmiCanRetry()
    {
        var runner = new HostQueryRunner(2, TimeSpan.FromMinutes(1));
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        int skippedCalls = 0;

        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => runner.RunAsync("1c:a", "a", () =>
            {
                release.Wait();
                finished.Set();
                return 1;
            }, TimeSpan.FromMilliseconds(20), CancellationToken.None, isolateFailure: true, background: true));

            var skipped = await Assert.ThrowsAsync<HostQuerySkippedException>(() => runner.RunAsync(
                "1c:b", "b", () => Interlocked.Increment(ref skippedCalls), WaitLimit, CancellationToken.None,
                isolateFailure: true, background: true));
            Assert.Contains("1c:a (", skipped.Message);
            Assert.Contains(" с)", skipped.Message);
            Assert.Equal(0, skippedCalls);

            Assert.Equal(2, await runner.RunAsync("wts:a", "a", () => 2, WaitLimit, CancellationToken.None));
            Assert.Equal(3, await runner.RunAsync("wts:b", "b", () => 3, WaitLimit, CancellationToken.None));

            var running = runner.RunAsync("1c:a", "a", () => 1, WaitLimit, CancellationToken.None,
                isolateFailure: true, background: true);
            release.Set();
            await running;
            Assert.Equal(1, await runner.RunAsync("1c:b", "b", () => Interlocked.Increment(ref skippedCalls),
                WaitLimit, CancellationToken.None, isolateFailure: true, background: true));
        }
        finally
        {
            release.Set();
            Assert.True(finished.Wait(WaitLimit));
        }
    }

    [Fact]
    public async Task Fault_BacksOffWholeHostAndRecoversAfterRetryDelay()
    {
        var clock = new ManualClock();
        var runner = new HostQueryRunner(2, TimeSpan.FromMinutes(1), clock);

        await Assert.ThrowsAsync<ApplicationException>(() => runner.RunAsync<int>(
            "wts:a", "a", () => throw new ApplicationException("simulated RPC failure"), WaitLimit, CancellationToken.None));

        int rejectedCalls = 0;
        await Assert.ThrowsAsync<HostQueryCooldownException>(() => runner.RunAsync(
            "1c:A", "A", () => Interlocked.Increment(ref rejectedCalls), WaitLimit, CancellationToken.None));
        Assert.Equal(0, rejectedCalls);
        Assert.Equal(2, await runner.RunAsync("wts:b", "b", () => 2, WaitLimit, CancellationToken.None));

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(3, await runner.RunAsync("1c:a", "a", () => 3, WaitLimit, CancellationToken.None));
    }

    [Fact]
    public async Task IsolatedProcessFailure_DoesNotBlockSessionReads()
    {
        var runner = new HostQueryRunner(1, TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<ApplicationException>(() => runner.RunAsync<int>(
            "1c:a", "a", () => throw new ApplicationException("simulated WMI failure"),
            WaitLimit, CancellationToken.None, isolateFailure: true));

        await Assert.ThrowsAsync<HostQueryCooldownException>(() => runner.RunAsync(
            "1c:a", "a", () => 1, WaitLimit, CancellationToken.None, isolateFailure: true));
        Assert.Equal(2, await runner.RunAsync("wts:a", "a", () => 2, WaitLimit, CancellationToken.None));
    }

    [Fact]
    public async Task AlreadyCancelled_DoesNotStartWorkOrConsumeSlot()
    {
        var runner = new HostQueryRunner(1, TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        int calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(
            "wts:a", "a", () => Interlocked.Increment(ref calls), WaitLimit, cancellation.Token));

        Assert.Equal(0, calls);
        Assert.Equal(2, await runner.RunAsync("wts:b", "b", () => 2, WaitLimit, CancellationToken.None));
    }

    // The delegate finishing and the runner releasing its slot are adjacent but distinct events.
    private static async Task<T> RunAfterSlotReleased<T>(HostQueryRunner runner, string key, string host, Func<T> work)
    {
        using var deadline = new CancellationTokenSource(WaitLimit);
        while (true)
        {
            try
            {
                return await runner.RunAsync(key, host, work, WaitLimit, deadline.Token);
            }
            catch (InvalidOperationException) when (!deadline.IsCancellationRequested)
            {
                await Task.Delay(10, deadline.Token);
            }
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now += amount;
    }
}
