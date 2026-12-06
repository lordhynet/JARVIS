using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Endpoints;

// ADR 0056 slice 3: the owner's private interview page. Reads and edits are the owner's; every write carries the data epoch (checked by
// the privacy middleware), so nothing written before an erase can land after it. Deletion purges every copy and, like a recording's
// deletion, needs the owner's privacy step-up. No model is used.
public static class InterviewEndpoints
{
    private static void RequireEpoch(HttpContext context) =>
        Guard.Require(context.Request.Headers[CoreHeaders.DataEpoch].Count == 1, 428, "Send the current data epoch with interview changes.");

    public static void MapInterviewEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/interviews").WithTags("Remembered interviews").RequireAuthorization(CorePolicies.Owner);
        group.MapGet("/", (InterviewRecordService service, CancellationToken ct) => service.ListAsync(ct));
        group.MapGet("/{id:guid}", (Guid id, InterviewRecordService service, CancellationToken ct) => service.GetAsync(id, ct));
        group.MapGet("/history", (int? page, int? pageSize, InterviewRecordService service, CancellationToken ct) => service.HistoryAsync(page, pageSize, ct));
        group.MapPost("/", (CreateInterviewRecordRequest request, HttpContext context, InterviewRecordService service, CancellationToken ct) =>
        { RequireEpoch(context); return service.CreateAsync(request, ct); });
        group.MapPut("/{id:guid}", (Guid id, UpdateInterviewRecordRequest request, HttpContext context, InterviewRecordService service, CancellationToken ct) =>
        { RequireEpoch(context); return service.UpdateAsync(id, request, ct); });
        group.MapPut("/{id:guid}/questions/{questionId:guid}", (Guid id, Guid questionId, SaveInterviewQuestionRequest request, HttpContext context,
            InterviewRecordService service, CancellationToken ct) => { RequireEpoch(context); return service.SaveQuestionAsync(id, questionId, request, ct); });
        group.MapGet("/{id:guid}/comparison", (Guid id, InterviewRecordService service, CancellationToken ct) => service.CompareAsync(id, ct));
        group.MapPut("/{id:guid}/questions/{questionId:guid}/mark", (Guid id, Guid questionId, MarkInterviewQuestionRequest request, HttpContext context,
            InterviewRecordService service, CancellationToken ct) => { RequireEpoch(context); return service.MarkQuestionAsync(id, questionId, request, ct); });
        group.MapPut("/{id:guid}/questions/{questionId:guid}/links", (Guid id, Guid questionId, LinkInterviewQuestionRequest request, HttpContext context,
            InterviewRecordService service, CancellationToken ct) => { RequireEpoch(context); return service.LinkQuestionAsync(id, questionId, request, ct); });
        group.MapPost("/{id:guid}/debrief", (Guid id, StartInterviewDebriefRequest request, HttpContext context, Jarvis.Orchestrator.Interviews.InterviewDebrief debrief,
            CancellationToken ct) => { RequireEpoch(context); return debrief.StartAsync(id, request, ct); });
        group.MapPost("/{id:guid}/questions/{questionId:guid}/drill", (Guid id, Guid questionId, ApproveInterviewDrillRequest request, HttpContext context,
            InterviewRecordService service, CancellationToken ct) => { RequireEpoch(context); return service.ApproveDrillAsync(id, questionId, request, ct); });
        group.MapDelete("/{id:guid}", async (Guid id, int expectedRevision, HttpContext context, InterviewRecordPrivacy privacy, CancellationToken ct) =>
        {
            RequireEpoch(context); await privacy.DeleteRecordAsync(id, expectedRevision, ct); return Results.NoContent();
        }).RequireAuthorization(CorePolicies.PrivacyManage);
        group.MapDelete("/{id:guid}/questions/{questionId:guid}", async (Guid id, Guid questionId, HttpContext context, InterviewRecordPrivacy privacy, CancellationToken ct) =>
        {
            RequireEpoch(context); await privacy.DeleteQuestionAsync(id, questionId, ct); return Results.NoContent();
        }).RequireAuthorization(CorePolicies.PrivacyManage);
    }
}
