using System.Runtime.ExceptionServices;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// Investigation witnesses for the in-memory privacy boundary (follow-up to the V12-12 review). They describe today's behaviour so a later
// fix can be checked against it. Every wait is bounded. Whatever a witness holds is released whatever happens, every started task is
// drained within a bound, and the drain's outcome (pending work, faults) is reported rather than discarded (BND1).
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

    /// <summary>
    /// Waits, bounded, for every started task. Returns null only when all of them completed successfully; otherwise says how many are
    /// still pending at the deadline, or which faulted or were cancelled. A deadline bounds the wait; it is never taken as a drain.
    /// </summary>
    private static async Task<string?> Drain(IEnumerable<Task?> tasks, TimeSpan bound)
    {
        var all = tasks.OfType<Task>().ToArray();
        if (all.Length == 0) return null;
        var everything = Task.WhenAll(all);
        if (await Task.WhenAny(everything, Task.Delay(bound)) != everything)
            return $"{all.Count(t => !t.IsCompleted)} of {all.Length} started tasks still pending after {bound.TotalSeconds:0.###} s";
        var failed = all.Where(t => t.IsFaulted || t.IsCanceled).ToArray();
        _ = everything.Exception;                                    // observed: no unobserved-task fault later
        return failed.Length == 0 ? null : $"{failed.Length} of {all.Length} started tasks failed: " +
            string.Join("; ", failed.Select(t => t.IsCanceled ? "cancelled" : t.Exception!.GetBaseException().Message));
    }

    /// <summary>The tasks a held-boundary scenario started, and its cleanup report (null when everything drained successfully).</summary>
    private sealed class Started { public Task<int>? First; public Task<int>? Second; public string? Cleanup; }

    /// <summary>
    /// Holds the boundary with a first operation, starts a second caller, and runs <paramref name="checks"/>. Whatever happens, the first
    /// operation and the second caller's start gate are released and both tasks drained within the bound. A failing wait or check stays
    /// the reported failure, with the cleanup report attached to it; with no such failure, an incomplete or faulted cleanup fails the test.
    /// <paramref name="startWait"/> bounds the wait for the second caller to start (a test can make it fail on purpose).
    /// </summary>
    private static async Task HoldWithSecondCaller(MemoryPrivacyBoundary boundary, Started started, Func<Task<int>, Task> checks,
        TimeSpan? startWait = null, bool holdSecondStart = false)
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!holdSecondStart) startGate.TrySetResult();
        Exception? primary = null;
        try
        {
            started.First = Task.Run(() => boundary.Run(async () => { inside.TrySetResult(); await release.Task; return 1; }));
            await inside.Task.WaitAsync(Bound);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            started.Second = Task.Run(async () =>
            {
                await startGate.Task;
                secondStarted.TrySetResult();
                return await boundary.Run(() => Task.FromResult(2));
            });
            await secondStarted.Task.WaitAsync(startWait ?? Bound);
            await checks(started.Second);
        }
        catch (Exception error) { primary = error; }
        release.TrySetResult();
        startGate.TrySetResult();
        started.Cleanup = await Drain([started.First, started.Second], Bound);
        if (primary is not null)
        {
            if (started.Cleanup is not null) primary.Data["cleanup"] = started.Cleanup;
            ExceptionDispatchInfo.Capture(primary).Throw();
        }
        if (started.Cleanup is not null) Assert.Fail("Cleanup did not drain: " + started.Cleanup);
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
        Assert.Null(started.Cleanup);
        Assert.Equal((1, 2), (await started.First!, await started.Second!));
    }

    // BND1: a witness's check fails while the boundary is held. Its failure is the one reported, and cleanup still released the holder
    // and drained both callers successfully.
    [Fact]
    public async Task A_failing_check_still_releases_the_boundary_and_finishes_both_callers()
    {
        var started = new Started();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HoldWithSecondCaller(new MemoryPrivacyBoundary(), started, _ => throw new InvalidOperationException("a witness check failed")));
        Assert.Equal("a witness check failed", failure.Message);
        Assert.Null(started.Cleanup); Assert.False(failure.Data.Contains("cleanup"));
        Assert.Equal((1, 2), (await started.First!, await started.Second!));
    }

    // BND1: a bounded wait fails before the release (the second caller is held back from starting, and its start wait times out). The
    // timeout is the one reported, and cleanup still released the holder and the gate and drained both started tasks successfully.
    [Fact]
    public async Task A_failing_bounded_wait_still_releases_and_drains_everything_started()
    {
        var started = new Started();
        await Assert.ThrowsAsync<TimeoutException>(() => HoldWithSecondCaller(new MemoryPrivacyBoundary(), started,
            _ => throw new InvalidOperationException("checks must not run"), startWait: TimeSpan.FromMilliseconds(100), holdSecondStart: true));
        Assert.Null(started.Cleanup);
        Assert.Equal((1, 2), (await started.First!, await started.Second!));
    }

    // BND1: the drain reports what it found instead of discarding it: pending work at the deadline is reported as pending, not as a
    // drain, and a faulted task is reported with its message. Test doubles only; each is released in its own finally.
    [Fact]
    public async Task The_drain_reports_pending_and_faulted_work()
    {
        Assert.Null(await Drain([Task.CompletedTask, null], Bound));
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var report = await Drain([Task.CompletedTask, never.Task], TimeSpan.FromMilliseconds(100));
            Assert.Equal("1 of 2 started tasks still pending after 0.1 s", report);
        }
        finally { never.TrySetResult(); }
        Assert.Equal("1 of 2 started tasks failed: a worker failed",
            await Drain([Task.CompletedTask, Task.FromException(new InvalidOperationException("a worker failed"))], Bound));
        Assert.Equal("1 of 1 started tasks failed: cancelled", await Drain([Task.FromCanceled(new CancellationToken(true))], Bound));
    }
}
