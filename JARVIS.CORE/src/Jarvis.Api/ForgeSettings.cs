using System.Globalization;
using Jarvis.Orchestrator.Forge;
using Microsoft.Extensions.Primitives;

namespace Jarvis.Api;

// Forge availability with a continuity proof. The supported ways to change availability are observable: a configuration
// source that publishes the root reload token, or a process restart (a new HostInstance). The generation increments on
// every reload callback, whatever the resulting value, so a disable then enable coalesced into one reload is still visible;
// and on any read that observes a different value, as defence in depth. Reads of value and generation are coherent.
public sealed class ForgeSettings : IForgeAvailability, IDisposable
{
    private readonly IConfiguration configuration;
    private readonly IDisposable reloads;
    private readonly Lock gate = new();
    private long generation;
    private (bool Enabled, bool LanguagePractice)? lastObserved;

    public ForgeSettings(IConfiguration configuration)
    {
        this.configuration = configuration;
        reloads = ChangeToken.OnChange(configuration.GetReloadToken, () => { lock (gate) generation++; });
    }

    public Guid HostInstance { get; } = Guid.NewGuid();

    public bool Enabled => Snapshot.Enabled;

    public ForgeAvailabilitySnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                var enabled = configuration.GetValue(ConfigKeys.ForgeEnabled, false);
                // Language practice is part of Forge: it is never on while Forge is off.
                // A missing, blank or malformed value is off; it never throws.
                var languagePractice = enabled && bool.TryParse(configuration[ConfigKeys.ForgeLanguagePracticeEnabled], out var asked) && asked;
                // Both switches are watched, so a change to either that arrives without a reload still changes the generation.
                var observed = (enabled, languagePractice);
                if (lastObserved is { } previous && previous != observed) generation++;
                lastObserved = observed;
                return new(enabled, HostInstance, generation, languagePractice);
            }
        }
    }

    public void Dispose() => reloads.Dispose();

    // Owner-set sub-allowance inside the global GBP ceiling. Missing or malformed means no paid Forge work,
    // because UsageBudget refuses Forge-attributed reservations without a positive allowance.
    public static decimal? MonthlyAllowanceGbp(IConfiguration configuration) =>
        decimal.TryParse(configuration[ConfigKeys.ForgeMonthlyAllowanceGbp], NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var allowance) ? allowance : null;
}
