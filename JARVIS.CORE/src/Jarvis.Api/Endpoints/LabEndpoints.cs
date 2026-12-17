using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Api.Endpoints;

// Engineering Lab (ADR 0041-0044). Every route in the group requires CorePolicies.LabDevice (owner, or a device with a current
// Lab grant reporting itself unlocked). Notebook mutations also require the data-epoch header, so a Core erase fences them,
// and the notebook service re-reads the device's current credential and grant inside its transaction.
public static class LabEndpoints
{
    public const string Prefix = "/api/lab/v1";

    public sealed record LabAccessView(bool Granted, string Actor);

    private static LabActor Actor(HttpContext context)
    {
        var actor = context.Items[ApiKeyMiddleware.ActorItem] as CoreActor;
        var reported = context.Request.Headers[LabProtocol.DeviceLockHeader];
        return new(context.User.HasClaim("jarvis_actor", "owner"), actor?.DeviceId, actor?.CredentialHash, reported.Count == 1 ? reported[0] : null);
    }

    private static void RequireEpoch(HttpContext context) =>
        Guard.Require(context.Request.Headers[CoreHeaders.DataEpoch].Count == 1, 428, "Send the current data epoch with Lab changes.");

    public static void MapLabEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Prefix).WithTags("Engineering Lab").RequireAuthorization(CorePolicies.LabDevice);
        group.MapGet("/access", (HttpContext context) =>
            new LabAccessView(true, context.User.HasClaim("jarvis_actor", "owner") ? "owner" : "device"));
        // ADR 0055 §3a and §4: free calculators and the exercise catalogue, for the owner and a granted Lab device. Calculators return
        // the full result and store nothing; exercises show the task and fixed inputs, never a solution. No AI call.
        // ADR 0055 §3: the result is computed only after the open-task check, so an open exam task's exact inputs are never answered.
        group.MapPost("/labs/capacity", async (CapacityInput input, IRuntimeReader reader, CancellationToken ct) =>
        { await reader.ReadAsync(s => { LabCalculators.RequireNotOpenTask(s, input); return 0; }, ct); return CapacityLab.Estimate(input); });
        group.MapPost("/labs/algorithm", async (LabAlgorithmRequest request, IRuntimeReader reader, CancellationToken ct) =>
        {
            var trace = LabCalculators.Algorithm(request);                                         // validates the shape; stores nothing
            await reader.ReadAsync(s => { LabCalculators.RequireNotOpenTask(s, request); return 0; }, ct);
            return trace;
        });
        group.MapPost("/labs/data-model", async (DataModel model, IRuntimeReader reader, CancellationToken ct) =>
        {
            var report = DataModelLab.Check(model);                                                // validates the shape; stores nothing
            await reader.ReadAsync(s => { LabCalculators.RequireNotOpenTask(s, model); return 0; }, ct);
            return report;
        });
        group.MapGet("/labs/exercises", (IRuntimeReader reader, CancellationToken ct) => reader.ReadAsync(s =>
        { var withheld = ExamPolicy.Withheld(s); return LabExercises.All.Select(e => LabCalculators.View(e, withheld)).ToArray(); }, ct));
        group.MapGet("/labs/exercises/{key}", (string key, IRuntimeReader reader, CancellationToken ct) => reader.ReadAsync(s =>
            LabExercises.All.SingleOrDefault(x => x.Key == key) is { } e ? LabCalculators.View(e, ExamPolicy.Withheld(s)) : throw new DomainException(404, "There's no exercise with that key."), ct));
        // ADR 0055 plan D55-I1: the Lab attempt list and replay, over the same canonical attempts the interview readers leave out.
        group.MapGet("/labs/attempts", (IRuntimeReader reader, CancellationToken ct) => reader.ReadAsync(LabAttempts.List, ct));
        group.MapGet("/labs/attempts/{id:guid}", (Guid id, IRuntimeReader reader, CancellationToken ct) => reader.ReadAsync(s => LabAttempts.Replay(s, id), ct));
        // ADR 0087: criteria still to put right, derived from those attempts. No solution or prediction; nothing is stored.
        group.MapGet("/labs/mistakes", (IRuntimeReader reader, CancellationToken ct) => reader.ReadAsync(LabMistakes.List, ct));
        // Public authored examples only. This does not read a notebook, generate paid content or record a learning attempt.
        group.MapGet("/explanations", () => LabExplanationCatalog.Build());
        group.MapGet("/notebooks", (HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
            notebooks.ListAsync(Actor(context), ct));
        group.MapGet("/notebooks/{id:guid}", (Guid id, HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
            notebooks.GetAsync(Actor(context), id, ct));
        group.MapPost("/notebooks", (CreateLabNotebookRequest request, HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
        { RequireEpoch(context); return notebooks.CreateAsync(Actor(context), request, ct); });
        group.MapPut("/notebooks/{id:guid}/canvas", (Guid id, SaveLabCanvasRequest request, HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
        { RequireEpoch(context); return notebooks.SaveCanvasAsync(Actor(context), id, request, ct); });
        group.MapPost("/notebooks/{id:guid}/delete", (Guid id, DeleteLabNotebookRequest request, HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
        { RequireEpoch(context); return notebooks.DeleteAsync(Actor(context), id, request, ct); });
        // ADR 0050 §3: a notebook's AI notes, and the owner's accept, reject or undo on one.
        // ADR 0050 §1: one explicit question about part of a notebook. The phone needs only its Lab grant (owner answer 2).
        group.MapPost("/notebooks/{id:guid}/ask", (Guid id, Jarvis.Api.Ingestion.LabAskInput request, HttpContext context,
            Jarvis.Api.Ingestion.LabAskService asks, CancellationToken ct) =>
        { RequireEpoch(context); return asks.AskAsync(Actor(context), id, request, ct); });
        group.MapGet("/notebooks/{id:guid}/notes", (Guid id, HttpContext context, LabNoteService notes, CancellationToken ct) =>
            notes.ListAsync(Actor(context), id, ct));
        group.MapPost("/notebooks/{id:guid}/notes/{noteId:guid}/decision", (Guid id, Guid noteId, LabNoteDecisionRequest request, HttpContext context,
            LabNoteService notes, CancellationToken ct) =>
        { RequireEpoch(context); return notes.DecideAsync(Actor(context), id, noteId, request.OperationId, request.Decision, request.ExpectedRevision, ct); });

        // The source registry's owner controls (ADR 0045): the owner's authenticated session only. A Lab device grant is not owner
        // authority, and phone controls wait for their own step-up design. Changes carry the data epoch like notebook changes.
        var owner = app.MapGroup(Prefix + "/sources").WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.Owner);
        owner.MapGet("", (HttpContext context, LabSourceService sources, CancellationToken ct) => sources.ListAsync(Actor(context), ct));
        owner.MapPost("", (AddLabSourceRequest request, HttpContext context, LabSourceService sources, CancellationToken ct) =>
        {
            RequireEpoch(context);
            Guard.Require(Uri.TryCreate(request.Root, UriKind.Absolute, out var root), 400, "The root must be an absolute address.");
            Guard.Require(!string.IsNullOrWhiteSpace(request.Key) && !string.IsNullOrWhiteSpace(request.Name), 400, "A key and a name are required.");
            return sources.AddAsync(Actor(context),
                new SourceEntry(request.Key!, request.Name!, root!, SourceState.Proposed, request.Requested, request.Terms?.ToTerms()), ct);
        });
        // What has been fetched, per source, and whether fetching is switched on (supplement §3). Counts only.
        owner.MapGet("/summary", async (HttpContext context, LabSourceService sources, IConfiguration configuration, CancellationToken ct) =>
            new LabIngestionSummaryView(
                bool.TryParse(configuration[Jarvis.Api.Ingestion.LabIngestionService.EnabledKey], out var enabled) && enabled,
                await sources.IngestionSummaryAsync(Actor(context), ct)));
        // What has been fetched and stored for a source (ADR 0047): manifests only, never the page text.
        owner.MapGet("/{key}/versions", (string key, HttpContext context, LabSourceService sources, CancellationToken ct) =>
            sources.VersionsAsync(Actor(context), key, ct));
        owner.MapPost("/{key}/actions", (string key, LabSourceActionRequest request, HttpContext context, LabSourceService sources, CancellationToken ct) =>
        {
            RequireEpoch(context);
            return sources.ApplyAsync(Actor(context), key, new LabSourceCommand(request.Action, request.BaseRevision, request.Terms?.ToTerms(), request.Requested, request.PracticeDomain), ct);
        });

        // ADR 0054: owner notes on sources. Excerpts and links are computed per read from the current permission; no AI call.
        owner.MapGet("/{key}/notes", (string key, string? after, int? limit, HttpContext context, LabSourceNoteService notes, CancellationToken ct) =>
            notes.ListAsync(Actor(context), key, after, limit, ct));
        owner.MapPost("/{key}/notes", (string key, CreateLabSourceNoteRequest request, HttpContext context, LabSourceNoteService notes, CancellationToken ct) =>
        {
            RequireEpoch(context);
            return notes.CreateAsync(Actor(context), key, request, ct);
        });
        app.MapPut(Prefix + "/notes/{id:guid}", (Guid id, EditLabSourceNoteRequest request, HttpContext context, LabSourceNoteService notes, CancellationToken ct) =>
        {
            RequireEpoch(context);
            return notes.EditAsync(Actor(context), id, request, ct);
        }).WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.Owner);
        app.MapPost(Prefix + "/notes/{id:guid}/delete", async (Guid id, HttpContext context, LabSourceNoteService notes, CancellationToken ct) =>
        {
            RequireEpoch(context);
            await notes.DeleteAsync(Actor(context), id, ct);
            return Results.NoContent();
        }).WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.Owner);

        // Fetch one page of an approved source and store it as a version (ADR 0047). Owner step-up, because it causes outbound network
        // use and storage; the data epoch like every other Lab change. The service refuses (503) unless the operator switched
        // fetching on, and it decides everything else.
        app.MapPost(Prefix + "/sources/{key}/fetch", (string key, FetchLabSourceRequest request, HttpContext context,
                Jarvis.Api.Ingestion.LabIngestionService ingestion, CancellationToken ct) =>
            {
                RequireEpoch(context);
                return ingestion.FetchAsync(Actor(context), request.RequestId, key, request.Url ?? "", ct);
            })
            .WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.LabIngestionFetch);

        // A cited lesson and one original question from one stored page (ADR 0048). Owner step-up with its own scope, because it
        // spends money; the data epoch like every other Lab change. The service refuses (503) unless the operator switched lessons on.
        app.MapPost(Prefix + "/sources/{key}/versions/{sequence:int}/lesson", (string key, int sequence, DeriveLabLessonRequest request, HttpContext context,
                Jarvis.Api.Ingestion.LabDerivationService lessons, CancellationToken ct) =>
            {
                RequireEpoch(context);
                return lessons.DeriveAsync(Actor(context), request.RequestId, key, sequence, ct);
            })
            .WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.LabDerive);
        owner.MapGet("/{key}/lessons", (string key, HttpContext context, Jarvis.Api.Ingestion.LabDerivationService lessons, CancellationToken ct) =>
            lessons.ListAsync(Actor(context), key, ct));
        app.MapPost(Prefix + "/lessons/{id:guid}/review", (Guid id, ReviewLabLessonRequest request, HttpContext context,
                Jarvis.Api.Ingestion.LabDerivationService lessons, CancellationToken ct) =>
            {
                RequireEpoch(context);
                return lessons.ReviewAsync(Actor(context), id, request.ExpectedRevision, request.Accept, ct);
            })
            .WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.Owner);
        // ADR 0049 §3: put an accepted lesson's question into practice. Owner, no step-up (it spends nothing), with the epoch.
        app.MapPost(Prefix + "/lessons/{id:guid}/publish", (Guid id, PublishLabLessonRequest request, HttpContext context,
                Jarvis.Api.Ingestion.LabPracticeService practice, CancellationToken ct) =>
            {
                RequireEpoch(context);
                return practice.PublishAsync(Actor(context), id, request.RequestId, request.ExpectedRevision, ct);
            })
            .WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.Owner);
        // ADR 0049 §2: take a lesson out of practice. Owner, with the epoch.
        app.MapPost(Prefix + "/lessons/{id:guid}/retire", (Guid id, RetireLabLessonRequest request, HttpContext context,
                Jarvis.Api.Ingestion.LabPracticeService practice, CancellationToken ct) =>
            {
                RequireEpoch(context);
                return practice.RetireAsync(Actor(context), id, request.ExpectedRevision, ct);
            })
            .WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.Owner);

        // ADR 0053 §1–§2: the Lab recall queue sized to a session, and per-topic evidence as counts. Owner only, read-only: the topic
        // order is computed from the evidence and marked not saved until plan revisions exist. Nothing is written, generated or paid.
        var recall = app.MapGroup(Prefix + "/recall").WithTags("Engineering Lab recall").RequireAuthorization(CorePolicies.Owner);
        recall.MapGet("", (int? minutes, LabPlanService plans, CancellationToken ct) => plans.QueueAsync(minutes ?? 30, ct));
        // ADR 0053 §3: the saved plan and its history, and replanning (one atomic revision per request).
        recall.MapGet("/plan", (LabPlanService plans, CancellationToken ct) => plans.ReadAsync(ct));
        // ADR 0053 §3: a diagnostic records its chosen cards, so it is a Lab change with the data epoch too.
        recall.MapPost("/diagnostic", (LabDiagnosticRequest request, HttpContext context, LabPlanService plans, CancellationToken ct) =>
        {
            RequireEpoch(context);
            return plans.DiagnosticAsync(request, ct);
        });
        // E205-1: a replan is a Lab change, so it carries the data epoch the client saw, like every other Lab mutation.
        recall.MapPost("/plan", (LabPlanRequest request, HttpContext context, LabPlanService plans, CancellationToken ct) =>
        {
            RequireEpoch(context);
            return plans.ReplanAsync(request, ct);
        });
        recall.MapGet("/evidence", async (IRuntimeReader reader, TimeProvider clock, CancellationToken ct) =>
            LabRecall.Evidence(await reader.ReadLabLearningAsync(ct), clock.GetUtcNow()));

        // The source registry on the phone (ADR 0045 and 0046): a granted Lab device may read it, and may apply one owner action
        // per verified PIN. Two requests per action: a challenge for the exact action, then the action with that challenge and
        // the PIN. The device never becomes the owner; Core re-checks its grant, credential and unlocked report at each step.
        var phone = app.MapGroup(PhoneSources).WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.LabDevice);
        phone.MapGet("", (HttpContext context, LabSourceService sources, CancellationToken ct) => sources.ListForDeviceAsync(Actor(context), ct));
        // ADR 0054: a granted phone may read and create notes (never edit or delete). The grant is re-checked in the transaction.
        phone.MapGet("/{key}/notes", (string key, string? after, int? limit, HttpContext context, LabSourceNoteService notes, CancellationToken ct) =>
            notes.ListAsync(Actor(context), key, after, limit, ct));
        phone.MapPost("/{key}/notes", (string key, CreateLabSourceNoteRequest request, HttpContext context, LabSourceNoteService notes, CancellationToken ct) =>
        {
            RequireEpoch(context);
            return notes.CreateAsync(Actor(context), key, request, ct);
        });
        // What has been stored for a source (ADR 0047), for a granted phone: manifests only, never the page text. No PIN to read.
        phone.MapGet("/{key}/versions", (string key, HttpContext context, LabSourceService sources, CancellationToken ct) =>
            sources.VersionsForDeviceAsync(Actor(context), key, ct));
        phone.MapPost("/{key}/challenge", (string key, LabSourceActionRequest request, HttpContext context, LabPhoneSourceActions actions, CancellationToken ct) =>
        {
            RequireEpoch(context);
            return actions.ChallengeAsync(Actor(context), key, new LabSourceCommand(request.Action, request.BaseRevision, request.Terms?.ToTerms(), request.Requested, request.PracticeDomain), ct);
        });
        phone.MapPost("/{key}/actions", (string key, PhoneSourceActionRequest request, HttpContext context, LabPhoneSourceActions actions, CancellationToken ct) =>
        {
            RequireEpoch(context);
            return actions.ApplyAsync(Actor(context), key, new LabSourceCommand(request.Action, request.BaseRevision, request.Terms?.ToTerms(), request.Requested, request.PracticeDomain),
                request.Challenge, request.Pin, ct);
        });

        // The Lab-sources PIN (ADR 0046, option C), managed by the owner in the browser only. Reading the status needs the owner;
        // every change needs owner step-up with its own scope and the data epoch. The PIN is only ever sent to set it; no route
        // returns it, its hash or its salt. Checking a PIN from the phone is not here.
        app.MapGet(SourcePin, (HttpContext context, LabSourcePinService pins, CancellationToken ct) => pins.StatusAsync(Actor(context), ct))
            .WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.Owner);
        var pin = app.MapGroup(SourcePin).WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.LabSourcePinManage);
        pin.MapPost("", (SetLabSourcePinRequest request, HttpContext context, LabSourcePinService pins, CancellationToken ct) =>
        { RequireEpoch(context); return pins.SetAsync(Actor(context), request.Pin, ct); });
        pin.MapPost("/disable", (HttpContext context, LabSourcePinService pins, CancellationToken ct) =>
        { RequireEpoch(context); return pins.DisableAsync(Actor(context), ct); });
        pin.MapPost("/reenable", (HttpContext context, LabSourcePinService pins, CancellationToken ct) =>
        { RequireEpoch(context); return pins.ReenableAsync(Actor(context), ct); });
        pin.MapDelete("", (HttpContext context, LabSourcePinService pins, CancellationToken ct) =>
        { RequireEpoch(context); return pins.RemoveAsync(Actor(context), ct); });
    }

    public const string PhoneSources = LabProtocol.PhoneSourcesRoute;
    /// <summary>A source action from the phone with its one-time challenge and the PIN. The PIN is used once and never stored or echoed.</summary>
    public sealed record PhoneSourceActionRequest(LabSourceAction Action, long BaseRevision, TermsCheckRequest? Terms = null, SourceOperation? Requested = null,
        string? Challenge = null, string? Pin = null, LearningDomain? PracticeDomain = null);
    /// <summary>Whether real fetching is switched on for this Core, and the per-source tallies.</summary>
    public sealed record LabIngestionSummaryView(bool FetchingEnabled, IReadOnlyList<LabSourceIngestionTally> Sources);
    public const string SourcePin = Prefix + "/source-pin";
    public sealed record SetLabSourcePinRequest(string? Pin);

    // ENDPT1: wire shapes with nullable text, so an omitted or null field becomes a clear 400 here rather than a crash deeper in.

    /// <summary>A source the owner adds. It always starts proposed; the requested operations and an optional terms check come with it.</summary>
    public sealed record AddLabSourceRequest(string? Key, string? Name, string? Root, SourceOperation Requested, TermsCheckRequest? Terms = null);

    /// <summary>One owner request to fetch a page: a fresh request ID (a repeat returns the first outcome) and the page's address.</summary>
    public sealed record FetchLabSourceRequest(Guid RequestId, string? Url);

    /// <summary>One owner request for a lesson from a stored page: a fresh request ID (a repeat returns the first outcome).</summary>
    public sealed record DeriveLabLessonRequest(Guid RequestId);

    /// <summary>The owner accepts (true) or rejects (false) a lesson, against the revision last seen.</summary>
    public sealed record ReviewLabLessonRequest(int ExpectedRevision, bool Accept);
    public sealed record LabNoteDecisionRequest(Guid OperationId, LabOverlayDecision Decision, int ExpectedRevision);
    public sealed record PublishLabLessonRequest(Guid RequestId, int ExpectedRevision);
    public sealed record RetireLabLessonRequest(int ExpectedRevision);

    /// <summary>One owner action on a source, against the revision the owner last saw.</summary>
    public sealed record LabSourceActionRequest(LabSourceAction Action, long BaseRevision, TermsCheckRequest? Terms = null, SourceOperation? Requested = null,
        LearningDomain? PracticeDomain = null);

    /// <summary>A terms check as sent. Missing text is treated as empty (and then refused by the registry rules); the address must parse.</summary>
    public sealed record TermsCheckRequest(string? TermsUrl, DateOnly CheckedOn, string? Reviewer, string? Licence, string? Evidence,
        SourceOperation Allowed, bool PrivateUseOnly)
    {
        public TermsCheck ToTerms()
        {
            Guard.Require(Uri.TryCreate(TermsUrl, UriKind.Absolute, out var url), 400, "The terms address must be an absolute address.");
            return new(url!, CheckedOn, Reviewer ?? "", Licence ?? "", Evidence ?? "", Allowed, PrivateUseOnly);
        }
    }
}
