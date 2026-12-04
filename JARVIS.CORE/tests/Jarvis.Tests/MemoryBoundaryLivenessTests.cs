using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// Investigation witnesses for the in-memory privacy boundary (follow-up to the V12-12 review). They describe today's behaviour so a later
// fix can be checked against it. Every wait is bounded, and whatever a witness holds is released in a finally and its tasks drained, so
// nothing is left blocked when a test ends, including when an assertion fails (BND1).
public sealed class MemoryBoundaryLivenessTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    // Run holds the shared lock on the calling thread while it blocks on the operation. If the operation genuinely yields, its
    // continuation runs on another thread, which cannot take the lock: any boundary call made there would wait for ever while the
    // calling thread waits for it. TryEnter with no wait shows the lock is unavailable there, without deadlocking.
    [Fact]
    public async Task A_continuation_after_a_real_yield_inside_Run_cannot_take_the_boundary_lock()
    {
        var boundary = new MemoryPrivacyBoundary();
        int caller = 0, continuation = 0; bool? available = null;
        var run = Task.Run(() => boundary.Run(async () =>
        {
            caller = Environment.CurrentManagedThreadId;
            await Task.Yield();
            continuation = Environment.CurrentManagedThreadId;
            available = Monitor.TryEnter(boundary.Sync, 0);
            if (available == true) Monitor.Exit(boundary.Sync);
            return 0;
        }));
        Assert.True(await Task.WhenAny(run, Task.Delay(Bound)) == run, "Run did not return");
        Assert.Equal(0, await run);                                  // observe a fault, not only completion
        Assert.NotEqual(caller, continuation);
        Assert.False(available);
    }

    /// <summary>The tasks a held-boundary scenario started, kept by the test so it can check them after cleanup.</summary>
    private sealed class Started { public Task<int>? First; public Task<int>? Second; }

    /// <summary>
    /// Holds the boundary with a first operation, starts a second caller, and runs <paramref name="checks"/>. Whatever happens in the
    /// checks, the finally releases the first operation (idempotently) and waits, bounded, for every started task; it never throws, so the
    /// checks' own failure is the one reported.
    /// </summary>
    private static async Task HoldWithSecondCaller(MemoryPrivacyBoundary boundary, Started started, Func<Task<int>, Task> checks)
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            started.First = Task.Run(() => boundary.Run(async () => { inside.TrySetResult(); await release.Task; return 1; }));
            await inside.Task.WaitAsync(Bound);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            started.Second = Task.Run(() => { secondStarted.TrySetResult(); return boundary.Run(() => Task.FromResult(2)); });
            await secondStarted.Task.WaitAsync(Bound);
            await checks(started.Second);
        }
        finally
        {
            release.TrySetResult();
            var all = new Task?[] { started.First, started.Second }.OfType<Task>().ToArray();
            await Task.WhenAny(Task.WhenAll(all), Task.Delay(Bound));   // drain, bounded; WhenAny never throws
        }
    }

    // The same lock blocks a thread for as long as the operation runs: a second caller on another thread can't enter until the first
    // operation finishes, and it waits by blocking its thread, not by awaiting. With many callers this holds one pool thread each.
    [Fact]
    public async Task A_second_caller_blocks_its_thread_until_the_first_operation_completes()
    {
        var started = new Started();
        await HoldWithSecondCaller(new MemoryPrivacyBoundary(), started, async second =>
        {
            Assert.False(await Task.WhenAny(second, Task.Delay(300)) == second);   // still waiting while the first holds the lock
            Assert.False(second.IsCompleted);
        });
        Assert.Equal((1, 2), (await started.First!.WaitAsync(Bound), await started.Second!.WaitAsync(Bound)));
    }

    // BND1: when a witness's own check fails while the boundary is held, its cleanup still releases the holder and both callers finish;
    // the check's failure is the one reported, and nothing is left blocked.
    [Fact]
    public async Task A_failing_check_still_releases_the_boundary_and_finishes_both_callers()
    {
        var started = new Started();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HoldWithSecondCaller(new MemoryPrivacyBoundary(), started, _ => throw new InvalidOperationException("a witness check failed")));
        Assert.Equal("a witness check failed", failure.Message);
        Assert.True(started.First!.IsCompletedSuccessfully && started.Second!.IsCompletedSuccessfully);
        Assert.Equal((1, 2), (await started.First, await started.Second));
    }
}
