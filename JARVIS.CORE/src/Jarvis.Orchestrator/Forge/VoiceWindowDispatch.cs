using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Forge;

// Marks a prepared voice window dispatched in one composite transaction together with its attribution check: a Forge window
// starts only while its frozen attribution still matches the conversation's desired binding and its programme is current, and
// a global window only while no Forge practice is desired. A refusal commits nothing; the window stays undispatched, so the
// existing undispatched accounting applies to its hold. Labels are never changed.
public sealed class VoiceWindowDispatch(ICoreTransaction transaction, IForgeAvailability feature)
{
    public Task MarkDispatchedAsync(Guid reservationId, CancellationToken ct) => transaction.ExecuteAsync(async writes =>
    {
        await ForgeRealtimeAdmission.RequireDispatchableAsync(writes, feature, reservationId);
        UsageBudget.MarkVoiceDispatched(writes.Runtime, reservationId);
        return true;
    }, ct);
}
