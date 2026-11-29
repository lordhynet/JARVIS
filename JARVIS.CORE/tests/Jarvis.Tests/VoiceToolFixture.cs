using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Direct tool fixtures bypass the socket, but still model its canonical audio lease.
internal static class VoiceToolFixture
{
    public static Task OpenAsync(IServiceProvider services, Guid session) => services.GetRequiredService<IRuntimeStore>().UpdateAsync(state => {
        if (state.AudioLease?.SessionId != session)
            state.AudioLease = new(session, "tool-fixture", (state.AudioLease?.Fence ?? 0) + 1, DateTimeOffset.UtcNow.AddMinutes(5));
        return true;
    });
    // The lease a live session holds, for tools that bind generated practice to current audio authority.
    public static AudioLease Lease(IServiceProvider services) =>
        services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.AudioLease).GetAwaiter().GetResult()
        ?? throw new InvalidOperationException("Open the fixture lease first.");
    public static readonly Func<CancellationToken, Task<bool>> CurrentAudio = _ => Task.FromResult(true);
}
