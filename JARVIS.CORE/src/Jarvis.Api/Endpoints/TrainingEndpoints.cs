using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs;
using Jarvis.Orchestrator.Cqrs.Training;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Api.Endpoints;

public static class TrainingEndpoints
{
    public static void MapTrainingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/training").WithTags("Training").RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        // ADR 0052: the bank withholds a question version that is open in an exam.
        group.MapGet("/questions", (IRuntimeReader reader, CancellationToken ct) => reader.ReadAsync(s =>
        {
            var withheld = ExamPolicy.Withheld(s);
            return QuestionBank.All.Select(q => ExamPolicy.Project(q, withheld)).ToArray();
        }, ct));
        group.MapGet("/modes", () => DrillCatalog.Modes);
        group.MapPost("/drills", (StartTrainingDrillRequest r, ICommandHandler<StartTrainingDrill, TrainingDrillView> h, CancellationToken ct) => h.HandleAsync(new(r), ct));
        group.MapGet("/drills/{id:guid}", (Guid id, IQueryHandler<GetTrainingDrill, TrainingDrillView> h, CancellationToken ct) => h.HandleAsync(new(id), ct));
        group.MapGet("/sessions/{id:guid}/drills", (Guid id, IQueryHandler<ListTrainingDrills, IReadOnlyList<TrainingDrillView>> h, CancellationToken ct) => h.HandleAsync(new(id), ct));
        // ADR 0052 §3: reveal one exam step (marks it, and any answer to it, assisted for good).
        group.MapPost("/drills/{id:guid}/steps/{index:int}/reveal", (Guid id, int index, RevealExamStepRequest r, TrainingDrillService drills, CancellationToken ct) =>
            drills.RevealAsync(id, index, r, ct));
        group.MapPost("/drills/{id:guid}/cancel", (Guid id, CancelTrainingDrillRequest r, ICommandHandler<CancelTrainingDrill, TrainingDrillView> h, CancellationToken ct) => h.HandleAsync(new(id, r.ExpectedRevision), ct));
        // PF-04: hard removal of all language practice rows. Owner step-up; refused while the language practice switch is on.
        group.MapPost("/language-practice/remove", (LanguagePracticeHistory history, CancellationToken ct) => history.RemoveAsync(ct))
            .RequireAuthorization(Jarvis.Api.Security.CorePolicies.PrivacyManage);
        group.MapGet("/learning", (IQueryHandler<ListTrainingCards, IReadOnlyList<LearningItem>> h, CancellationToken ct) => h.HandleAsync(new(), ct));
        group.MapGet("/learning/assistance", (IQueryHandler<ListCardAssistance, IReadOnlyList<CardAssistance>> h, CancellationToken ct) => h.HandleAsync(new(), ct));
        group.MapGet("/dashboard", (string? timeZone, IQueryHandler<GetTrainingDashboard, TrainingDashboard> h, CancellationToken ct) => h.HandleAsync(new(timeZone ?? "Europe/London"), ct));
        group.MapGet("/sessions/{id:guid}/attempts", (Guid id, IQueryHandler<ListTraining, IReadOnlyList<TrainingAttemptSummary>> h, CancellationToken ct) => h.HandleAsync(new(id), ct));
        group.MapGet("/attempts/{id:guid}", (Guid id, IQueryHandler<GetTraining, TrainingAttempt> h, CancellationToken ct) => h.HandleAsync(new(id), ct));
        // ADR 0052: every attempt these return is projected with the withheld set read after the write.
        group.MapPost("/attempts", (SubmitTrainingAnswerRequest request, ICommandHandler<SubmitTraining, TrainingAttempt> h, IRuntimeReader reader, CancellationToken ct) =>
            Projected(h.HandleAsync(new(request), ct), reader, ct));
        group.MapPost("/attempts/{id:guid}/assessments", (Guid id, SelfAssessmentRequest request, ICommandHandler<AssessTraining, TrainingAttempt> h, IRuntimeReader reader, CancellationToken ct) =>
            Projected(h.HandleAsync(new(id, request), ct), reader, ct));
        group.MapPatch("/attempts/{id:guid}/answer", (Guid id, CorrectTrainingAnswerRequest request, ICommandHandler<CorrectTraining, TrainingAttempt> h, IRuntimeReader reader, CancellationToken ct) =>
            Projected(h.HandleAsync(new(id, request), ct), reader, ct));
        group.MapDelete("/attempts/{id:guid}", (Guid id, int expectedRevision, ICommandHandler<DeleteTraining, bool> h, CancellationToken ct) => h.HandleAsync(new(id, expectedRevision), ct));
    }

    private static async Task<TrainingAttempt> Projected(Task<TrainingAttempt> write, IRuntimeReader reader, CancellationToken ct)
    {
        var attempt = await write;
        return ExamPolicy.Project(attempt, await reader.ReadExamWithheldAsync(ct));
    }
}
