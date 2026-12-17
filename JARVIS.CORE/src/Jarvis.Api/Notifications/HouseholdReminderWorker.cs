using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Notifications;

// ADR 0086 §4: adds due household routine reminders once a minute. Skipped while Core is erased.
public sealed class HouseholdReminderWorker(HouseholdRoutineService routines, IPrivacyReader privacy, ILogger<HouseholdReminderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var invocation = CoreInvocationContext.Enter(InvocationOrigin.Agent);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                var status = await privacy.StatusAsync(stoppingToken); if (status.Erased) continue;
                using var scope = PrivacyContext.Enter(status.Epoch); await routines.RemindAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning("Household reminder check failed ({Type}).", error.GetType().Name); }
    }
}
