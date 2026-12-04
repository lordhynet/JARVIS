using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// Investigation witnesses for the in-memory privacy boundary (follow-up to the V12-12 review). They describe today's behaviour so a later
// fix can be checked against it; nothing here waits on a lock without a bound, and nothing is left blocked when a test ends.
public sealed class MemoryBoundaryLivenessTests
{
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
        Assert.True(await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))) == run, "Run did not return");
        Assert.NotEqual(caller, continuation);
        Assert.False(available);
    }

    // The same lock blocks a thread for as long as the operation runs: a second caller on another thread can't enter until the first
    // operation finishes, and it waits by blocking its thread, not by awaiting. With many callers this holds one pool thread each.
    [Fact]
    public async Task A_second_caller_blocks_its_thread_until_the_first_operation_completes()
    {
        var boundary = new MemoryPrivacyBoundary();
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => boundary.Run(async () => { inside.SetResult(); await release.Task; return 1; }));
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = Task.Run(() => { secondStarted.SetResult(); return boundary.Run(() => Task.FromResult(2)); });
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(await Task.WhenAny(second, Task.Delay(300)) == second);   // still waiting while the first holds the lock
        Assert.False(second.IsCompleted);
        release.SetResult();                                                   // the first finishes; both complete, nothing is left blocked
        Assert.Equal((1, 2), (await first.WaitAsync(TimeSpan.FromSeconds(20)), await second.WaitAsync(TimeSpan.FromSeconds(20))));
    }
}
