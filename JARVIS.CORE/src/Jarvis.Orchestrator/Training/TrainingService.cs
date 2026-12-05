using System.Security.Cryptography;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;

namespace Jarvis.Orchestrator.Training;

public sealed class TrainingService(IRuntimeStore store, ISessionReader sessions, TimeProvider clock)
{
    private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // A validated answer submission, ready to apply inside whichever canonical write runs it.
    internal sealed record PreparedSubmit(SubmitTrainingAnswerRequest Request, TrainingQuestion Question, string Text, string Fingerprint,
        LabAttemptPayload? Lab = null, bool IsLab = false);

    internal static PreparedSubmit Prepare(SubmitTrainingAnswerRequest request)
    {
        Guard.Require(request.RequestId != Guid.Empty && request.SessionId != Guid.Empty, 400, "RequestId and SessionId are required.");
        Guard.Require(Enum.IsDefined(request.Mode), 400, "Unknown training mode.");
        Guard.Require(request.DrillId.HasValue || request.StepIndex is null, 400, "A step index requires a drill.");
        Guard.Require(request.DrillId.HasValue || request.Mode is TrainingMode.RapidDrill or TrainingMode.ExplainSimply or TrainingMode.SpacedReview,
            400, "Start a guided drill for this mode so its authored scenario and progress are preserved.");
        var isLab = Lab.LabExercises.Contains(request.QuestionId);
        var question = AuthoredQuestions.Get(request.QuestionId);
        Guard.Require(question.Version == request.QuestionVersion, 409, "Question version changed. Reload the question.");
        Guard.Require(request.Confidence is null or (>= 1 and <= 5), 400, "Confidence is from 1 to 5.");
        if (isLab)
        {
            // ADR 0055 plan slice 3: a lab answer is the typed prediction, in its exam step only. Core grades it here with the pinned
            // calculator; the answer text is the prediction's canonical text.
            Guard.Require(request.DrillId.HasValue, 400, "Answer a lab exercise in its exam.");
            Guard.Require(string.IsNullOrWhiteSpace(request.Text), 400, "A lab answer is a prediction, not text.");
            Guard.Require(request.Skipped == (request.Prediction is null), 400, request.Skipped ? "A skipped attempt cannot include a prediction." : "A lab answer needs a prediction.");
            var exercise = Lab.LabExercises.Find(question.Id, question.Version)!;
            var payload = request.Prediction is null ? null : Lab.LabExercises.Grade(exercise, request.Prediction);
            var labText = payload?.Prediction ?? "";
            return new(request, question, labText, LabFingerprint(SubmitFingerprint(request.SessionId, question.Id, question.Version, request.Mode, labText,
                request.Skipped, request.DrillId, request.StepIndex, request.Confidence), request.Prediction is null ? null : Lab.LabExercises.Normalized(exercise, request.Prediction)),
                payload, true);
        }
        Guard.Require(request.Prediction is null, 400, "Only a lab exercise takes a prediction.");
        var text = request.Skipped ? "" : Guard.Text(request.Text, "Answer", 20000);
        Guard.Require(!request.Skipped || string.IsNullOrWhiteSpace(request.Text), 400, "A skipped attempt cannot include an answer.");
        return new(request, question, text, SubmitFingerprint(request.SessionId, question.Id, question.Version, request.Mode, text, request.Skipped, request.DrillId, request.StepIndex,
            request.Confidence));
    }

    // The fingerprint stored on a "submit" receipt. The property names and their order are part of stored data: receipts written
    // by earlier builds must keep matching, so this shape must never change.
    // A confidence, when given, wraps the unchanged shape, so receipts without one keep their exact fingerprint.
    public static string SubmitFingerprint(Guid sessionId, Guid questionId, int questionVersion, TrainingMode mode, string text, bool skipped,
        Guid? drillId, int? stepIndex, int? confidence = null)
    {
        var shape = drillId.HasValue
            ? Hash(new { SessionId = sessionId, Id = questionId, Version = questionVersion, Mode = mode, text, Skipped = skipped, DrillId = drillId, StepIndex = stepIndex })
            : Hash(new { SessionId = sessionId, Id = questionId, Version = questionVersion, Mode = mode, text, Skipped = skipped });
        return confidence is null ? shape : Hash(new { Shape = shape, Confidence = confidence });
    }

    // A lab prediction wraps the unchanged shape, so other receipts keep their fingerprint. E224-2: it binds the normalized structured
    // prediction (Normalized), not its display text, so two predictions that render alike but grade differently never share a request.
    private static string LabFingerprint(string shape, object? normalized) => normalized is null ? shape : Hash(new { Shape = shape, Lab = "lab-prediction-v2", Prediction = normalized });

    public async Task<TrainingAttempt> SubmitAsync(SubmitTrainingAnswerRequest request, CancellationToken ct)
    {
        var prepared = Prepare(request);
        var session = await sessions.GetAsync(request.SessionId, ct);
        Guard.Require(session is not null, 404, "Session not found.");
        return await store.UpdateAsync(state => Apply(state, prepared, session!.Status, clock.GetUtcNow(), forge: false), ct);
    }

    // The canonical answer write, shared by the ordinary path and the fenced Forge path (VC2). A Forge drill continues only
    // through the Forge path (forge: true), which runs this inside its composite transaction after the Forge fences; the
    // ordinary path refuses it, so no caller can continue Forge work outside those fences.
    internal static TrainingAttempt Apply(RuntimeState state, PreparedSubmit prepared, SessionStatus sessionStatus, DateTimeOffset now, bool forge)
    {
        var request = prepared.Request; var question = prepared.Question; var text = prepared.Text; var fingerprint = prepared.Fingerprint;
        if (Replay(state, request.RequestId, "submit", request.RequestId, fingerprint) is { } replay) return replay;
        Guard.Require(!state.RetiredSessions.Contains(request.SessionId), 409, "This session was retired by retention.");
        TrainingDrill? drill = null;
        if (request.DrillId is Guid drillId)
        {
            Guard.Require(sessionStatus == SessionStatus.Active, 409, "Resume the session before submitting another guided stage.");
            Guard.Require(state.TrainingDrills.TryGetValue(drillId, out drill) && drill.Status == "Active" && drill.SessionId == request.SessionId && drill.Mode == request.Mode,
                409, "Guided drill changed, was cancelled, or belongs to another session.");
            Guard.Require(forge || drill!.Forge is null, 409, "This Forge practice can only continue from the live Forge voice session.");
            Guard.Require(request.StepIndex == drill!.AttemptIds.Count && drill.AttemptIds.Count < drill.Steps.Count, 409, "Drill step changed. Reload before saving.");
            var step = drill.Steps[drill.AttemptIds.Count];
            Guard.Require(step.QuestionId == question.Id && step.QuestionVersion == question.Version, 409, "Question does not match the current drill step.");
        }
        Guard.Require(!forge || drill?.Forge is not null, 409, "This is not a Forge practice drill.");
        Guard.Require(!prepared.IsLab || drill?.Exam is not null, 400, "Answer a lab exercise in its exam.");
        Guard.Require(state.TrainingAttempts.Count < 10000, 409, "Training history is full. Additional attempts are unavailable in this personal test build.");
        // ADR 0055 §2: lab grades are diagnostic, so a lab attempt never creates or changes a card or a baseline.
        if (!prepared.IsLab && !request.Skipped)
        {
            if (!state.Learning.TryGetValue(question.Id, out var card))
            {
                card = new(question.Id, question.Domain, question.Prompt, question.Reference, 0, 5, now, now);
                state.Learning.Add(card.Id, card);
            }
            // (Skipping a previously unseen question adds no due card and doesn't reduce mastery.)
            Guard.Require(card.Domain == question.Domain && card.Prompt == question.Prompt, 409, "Question card conflicts with existing content.");
            if (state.TrainingBaselines.TryAdd(question.Id, card))
                state.TrainingBaselineReviews[question.Id] = state.Reviews.Values.Where(x => x.Event.LearningItemId == question.Id).Select(x => x.RequestId).ToHashSet();
        }
        var sequence = state.NextTrainingSequence;
        state.NextTrainingSequence = checked(sequence + 1);
        var attempt = new TrainingAttempt(request.RequestId, request.SessionId, question.Id, question.Version, request.Mode,
            sequence, 1, request.Skipped, now, request.Skipped ? [] : [new(1, text, "text_only", now)], [], DrillId: request.DrillId, StepIndex: request.StepIndex,
            // ADR 0052: an answer to a step revealed first is saved assisted.
            Assisted: drill?.Exam?.AssistedSteps?.Contains(request.StepIndex!.Value) == true ? true : null, Confidence: request.Confidence, Lab: prepared.Lab);
        state.TrainingAttempts.Add(attempt.Id, attempt);
        state.TrainingOperations.Add(request.RequestId, new("submit", attempt.Id, fingerprint));
        // ADR 0052: saving (or skipping) an exam step closes it, so its reference can be shown.
        if (drill is not null) state.TrainingDrills[drill.Id] = ExamPolicy.Close(drill with { Revision = drill.Revision + 1,
            AttemptIds = [..drill.AttemptIds, attempt.Id], Status = drill.AttemptIds.Count + 1 == drill.Steps.Count ? "Completed" : "Active" },
            [request.StepIndex!.Value]);
        return attempt;
    }
    public Task<TrainingAttempt> AssessAsync(Guid id, SelfAssessmentRequest request, CancellationToken ct)
        => AssessCoreAsync(id, request, "self", ct);
    public Task<TrainingAttempt> AssessAiAsync(Guid id, SelfAssessmentRequest request, string model, CancellationToken ct)
        => AssessCoreAsync(id, request, "ai:" + model, ct);
    private Task<TrainingAttempt> AssessCoreAsync(Guid id, SelfAssessmentRequest request, string source, CancellationToken ct)
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "RequestId is required.");
        var zone = TrainingProjection.Zone(request.TimeZone);
        Guard.Require(request.Scores is { Count: > 0 and <= 7 }, 400, "Provide one to seven dimension entries.");
        var scores = request.Scores.Select(x =>
        {
            Guard.Require(x is not null && Enum.IsDefined(x.Dimension) && (x.Value is null || x.Value is >= 0 and <= 4), 400, "Invalid assessment dimension or score.");
            var evidence = string.IsNullOrWhiteSpace(x.Evidence) ? "" : Guard.Text(x.Evidence, "Evidence", 512);
            var rationale = x.Value is null ? "" : Guard.Text(x.Rationale, "Self-assessment rationale", 512);
            return new DimensionScore(x.Dimension, x.Value, evidence, rationale);
        }).OrderBy(x => x.Dimension).ToList();
        Guard.Require(scores.Select(x => x.Dimension).Distinct().Count() == scores.Count, 400, "A dimension can appear only once.");
        var fingerprint = Hash(new { request.ExpectedRevision, request.TextRevision, scores, zone.Id });
        return store.UpdateAsync(state =>
        {
            var kind = source == "self" ? "assessment" : "assessment:" + source;
            if (Replay(state, request.RequestId, kind, id, fingerprint) is { } replay) return replay;
            var attempt = Current(state, id, request.ExpectedRevision);
            // PF-04: a practice turn is never assessed. Checked first, so the refusal names the real reason.
            Guard.Require(attempt.Practice is null, 409, PracticeTurns.NotAssessed, PracticeTurns.Code);
            // ADR 0055 (plan D55-I2): the lab criteria are the grade; no self or AI assessment, before any write or card rebuild.
            Guard.Require(TrainingProjection.InterviewEvidence(attempt), 409, TrainingCorrection.LabNotAssessed, TrainingCorrection.LabCode);
            Guard.Require(!attempt.Skipped && request.TextRevision == attempt.TextRevision, 409, "Only the current non-skipped answer can be assessed.");
            Guard.Require(attempt.Assessments.Count < 5, 409, "Assessment history is full. Start a fresh practice attempt.");
            foreach (var score in scores)
            {
                Guard.Require(string.IsNullOrEmpty(score.Evidence) || attempt.CurrentAnswer.Contains(score.Evidence, StringComparison.Ordinal), 400, "Evidence must quote the current answer.");
                Guard.Require(score.Value is not (3 or 4) || !string.IsNullOrWhiteSpace(score.Evidence), 400, "A strong score requires an answer excerpt.");
            }
            var content = scores.Where(x => x.Dimension != AssessmentDimension.CommunicationStructure && x.Value.HasValue).Select(x => x.Value!.Value).ToList();
            var assessment = new TrainingAssessment(request.RequestId, attempt.Assessments.Count + 1, attempt.TextRevision,
                source, source == "self" ? "self-rubric-v1" : "ai-rubric-v1", scores, content.Count == 0 ? null : content.Average(), zone.Id, clock.GetUtcNow());
            var updated = attempt with { Revision = checked(attempt.Revision + 1), Assessments = [..attempt.Assessments, assessment], CanonicalAssessmentId = assessment.Id };
            state.TrainingAttempts[id] = updated;
            state.TrainingOperations.Add(request.RequestId, new(kind, id, fingerprint));
            TrainingProjection.Rebuild(state, attempt.QuestionId);
            return updated;
        }, ct);
    }

    public Task<TrainingAttempt> CorrectAsync(Guid id, CorrectTrainingAnswerRequest request, CancellationToken ct)
        => store.CorrectTrainingAnswerAsync(id, request, clock, ct);

    public Task<bool> DeleteAsync(Guid id, int expectedRevision, CancellationToken ct)
        => store.DeleteTrainingAttemptAsync(id, expectedRevision, clock, ct);

    private static TrainingAttempt Current(RuntimeState state, Guid id, int revision)
    {
        Guard.Require(state.TrainingAttempts.TryGetValue(id, out var attempt) && attempt.DeletedAt is null, 404, "Training attempt not found.");
        Guard.Require(revision > 0 && attempt.Revision == revision, 409, "Training attempt changed. Reload before editing.");
        return attempt;
    }

    private static TrainingAttempt? Replay(RuntimeState state, Guid operation, string kind, Guid id, string fingerprint)
    {
        if (!state.TrainingOperations.TryGetValue(operation, out var prior)) return null;
        Guard.Require(!string.IsNullOrEmpty(prior.Fingerprint), 409, "This training operation was purged; start a new practice request.", "training_operation_purged");
        Guard.Require(prior.Kind == kind && prior.AttemptId == id && prior.Fingerprint == fingerprint, 409, "RequestId was used for different training input.");
        var attempt = state.TrainingAttempts[id];
        Guard.Require(attempt.DeletedAt is null, 409, "This training attempt was deleted; use a new RequestId for new practice.");
        return attempt;
    }
}
