using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Api.Security;

/// <summary>
/// ADR 0073: the two owner-run protected-record modes. Allow-listed protected-key consumer, so Program.cs holds no key access.
/// Each prints one content-free JSON line and returns the process exit code.
/// </summary>
public static class ProtectedMarkersCli
{
    /// <summary>Writes the next marker revision with the configured (live) keys.</summary>
    public static async Task<int> WriteAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var written = await ProtectedMarkers.WriteAsync(services.GetRequiredService<IDbContextFactory<SessionDbContext>>(),
            services.GetRequiredService<IProtectedRecordProtector>(), TimeProvider.System, ct);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(written));
        return 0;
    }

    /// <summary>Read-only verification of a restored copy with only the named retained keys file's ProtectedRecords section.</summary>
    public static async Task<int> VerifyAsync(SessionDbContext db, string retainedKeysPath, CancellationToken ct = default)
    {
        var retained = new ConfigurationBuilder().AddJsonFile(retainedKeysPath, optional: false).Build()
            .GetSection(ConfigKeys.ProtectedRecords).Get<ProtectedRecordKeyOptions>() ?? new();
        var result = await ProtectedMarkers.VerifyAsync(db, new ProtectedRecordProtector(() => retained), ct);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result));
        return result.Passed ? 0 : 2;
    }
}
