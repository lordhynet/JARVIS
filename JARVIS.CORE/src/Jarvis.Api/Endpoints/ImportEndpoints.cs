using Jarvis.Contracts;
using Jarvis.Api.Integrations;
using Jarvis.Orchestrator.Cqrs;
using Jarvis.Orchestrator.Cqrs.Imports;
using Jarvis.Orchestrator.Cqrs.Coaching;

namespace Jarvis.Api.Endpoints;

public static class ImportEndpoints
{
    public static void MapImportEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/imports").WithTags("Imports").RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        group.MapPost("/{id:guid}/assess", (Guid id, AiAssessmentRequest request, ICommandHandler<RequestImportAiAssessment, AiCoachAssessment> handler, CancellationToken ct) => handler.HandleAsync(new(id, request), ct)).RequireRateLimiting("cloud");
        group.MapGet("/{id:guid}/assessments", (Guid id, IQueryHandler<ListImportAssessments, IReadOnlyList<AiCoachAssessment>> handler, CancellationToken ct) => handler.HandleAsync(new(id), ct));
        group.MapGet("/", (IQueryHandler<ListImports, IReadOnlyList<ImportedDocumentSummary>> handler, CancellationToken ct) => handler.HandleAsync(new(), ct));
        group.MapGet("/{id:guid}", (Guid id, IQueryHandler<GetImport, ImportedDocument> handler, CancellationToken ct) => handler.HandleAsync(new(id), ct));
        group.MapPost("/", (ImportDocumentRequest request, ICommandHandler<ImportDocument, ImportedDocument> handler, CancellationToken ct) => handler.HandleAsync(new(request), ct));
        // ADR 0083 slice 1: text from one Word file, returned for the owner to review. The extraction slot is taken before the body
        // is read (E370-2); the raw body is then read into owned memory (no form-file buffering, so nothing spills to disk). Nothing
        // is stored, logged or imported.
        group.MapPost("/extract", ExtractAsync);
        group.MapDelete("/{id:guid}", (Guid id, int revision, ICommandHandler<DeleteImport, bool> handler, CancellationToken ct) => handler.HandleAsync(new(id, revision), ct));
        group.MapPost("/{id:guid}/claims", (Guid id, AttachSourceClaimRequest request, ICommandHandler<AttachImportClaim, SourceClaim> handler, CancellationToken ct) => handler.HandleAsync(new(id, request), ct));
        group.MapGet("/{id:guid}/claims", (Guid id, IQueryHandler<ListImportClaims, IReadOnlyList<SourceClaim>> handler, CancellationToken ct) => handler.HandleAsync(new(id), ct));
        group.MapGet("/{id:guid}/review", (Guid id, IQueryHandler<GetImportReview, InterviewArchiveReview> handler, CancellationToken ct) => handler.HandleAsync(new(id), ct));
        // B3-5 v0: deterministic, read-only prep pack from a job advert; no AI, nothing stored.
        group.MapGet("/{id:guid}/prep-pack", (Guid id, IQueryHandler<GetImportPrepPack, InterviewPrepPack> handler, CancellationToken ct) => handler.HandleAsync(new(id), ct));
        // Owner action: selected prep-pack questions become review cards; repeats return the same cards.
        group.MapPost("/{id:guid}/prep-pack/cards", (Guid id, CreatePrepPackCardsRequest request, ICommandHandler<CreateImportPrepPackCards, PrepPackCards> handler, CancellationToken ct) => handler.HandleAsync(new(id, request), ct));
    }

    /// <summary>The extract route: admission first, then the body, then the parse, all under one extraction slot.</summary>
    internal static Task<ExtractedDocumentText> ExtractAsync(HttpRequest request, Jarvis.Orchestrator.Imports.DocumentExtraction extraction, CancellationToken ct) =>
        extraction.ExtractAsync(token => ReadBodyAsync(request, Jarvis.Orchestrator.Imports.ExtractionLimits.Default.MaxFileBytes, token), ct);

    /// <summary>Reads at most <paramref name="limit"/> bytes of the body; one byte more is 413, without reading further.</summary>
    internal static async Task<ReadOnlyMemory<byte>> ReadBodyAsync(HttpRequest request, int limit, CancellationToken ct)
    {
        Jarvis.Orchestrator.Runtime.Guard.Require(request.ContentLength is null || request.ContentLength <= limit, 413, Jarvis.Orchestrator.Imports.WordTextExtractor.TooLarge);
        var buffer = new byte[limit + 1]; var total = 0;
        while (total < buffer.Length)
        {
            var n = await request.Body.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0) break;
            total += n;
        }
        Jarvis.Orchestrator.Runtime.Guard.Require(total <= limit, 413, Jarvis.Orchestrator.Imports.WordTextExtractor.TooLarge);
        return buffer.AsMemory(0, total);
    }
}
