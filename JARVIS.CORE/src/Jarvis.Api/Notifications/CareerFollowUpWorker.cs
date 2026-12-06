using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Notifications;

// ADR 0057 §2: checks for due job application follow-ups every few minutes and raises their generic notices. Skipped while Core is erased.
public sealed class CareerFollowUpWorker(JobApplicationService applications, IPrivacyReader privacy, ILogger<CareerFollowUpWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var invocation = CoreInvocationContext.Enter(InvocationOrigin.Agent);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                var status = await privacy.StatusAsync(stoppingToken); if (status.Erased) continue;
                using var scope = PrivacyContext.Enter(status.Epoch); await applications.RaiseDueNoticesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning("Career follow-up check failed ({Type}).", error.GetType().Name); }
    }
}
