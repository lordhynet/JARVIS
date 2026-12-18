using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Shifts;

namespace Jarvis.Api.Notifications;

// ADR 0091 §4: adds due training and shift reminders once a minute. Skipped while Core is erased.
public sealed class WorkoutReminderWorker(WorkoutService workouts, IPrivacyReader privacy, ILogger<WorkoutReminderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var invocation = CoreInvocationContext.Enter(InvocationOrigin.Agent);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                var status = await privacy.StatusAsync(stoppingToken); if (status.Erased) continue;
                using var scope = PrivacyContext.Enter(status.Epoch); await workouts.RemindAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning("Training reminder check failed ({Type}).", error.GetType().Name); }
    }
}
