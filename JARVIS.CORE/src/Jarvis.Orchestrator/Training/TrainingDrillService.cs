using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;

namespace Jarvis.Orchestrator.Training;

public sealed class TrainingDrillService(IRuntimeStore store, ISessionReader sessions, TimeProvider clock)
{
    // The bound on stored drills, applied by every writer of a drill: authored, generated and language practice.
    public const int MaximumDrills = 1000;

    // Topics with authored technical QuestionBank content. Other LearningDomain values (e.g. French) are not practice topics here.
    public static IReadOnlySet<LearningDomain> Topics { get; } = QuestionBank.All.Select(q => q.Domain).ToHashSet();

    internal const int MaximumResumes = 200;

    private static bool SameInput(TrainingDrill drill, StartTrainingDrillRequest request) => drill.SessionId == request.SessionId &&
        drill.Mode == request.Mode && drill.RequestedQuestionId == request.QuestionId && drill.RequestedTopic == request.Topic &&
        (drill.Exam is not null) == (request.Exam == true);

    // Stable, culture-free fingerprint of everything a start request asks for, including an explicit null topic.
    // ADR 0052: the exam flag is part of the identity only when set, so every legacy key is unchanged.
    internal static string InputKey(StartTrainingDrillRequest r) => string.Join('|', r.SessionId.ToString("N"), (int)r.Mode,
        r.QuestionId?.ToString("N") ?? "-", r.Topic is { } topic ? ((int)topic).ToString(System.Globalization.CultureInfo.InvariantCulture) : "-")
        + (r.Exam == true ? "|exam" : "");

    // A request ID is bound to the drill it created or the drill it successfully resumed. A replay returns that drill in its
    // current state (even if cancelled or finished) and never creates new work; any changed input is a conflict.
    internal static TrainingDrill? Bound(RuntimeState s, StartTrainingDrillRequest request)
    {
        if (s.TrainingDrills.TryGetValue(request.RequestId, out var created))
        {
            Guard.Require(SameInput(created, request), 409, "Drill request ID was reused for different input.");
            return created;
        }
        var resumed = s.TrainingDrills.Values.FirstOrDefault(d => d.ResumedBy?.ContainsKey(request.RequestId) == true);
        if (resumed is null) return null;
        Guard.Require(resumed.ResumedBy![request.RequestId] == InputKey(request), 409, "Drill request ID was reused for different input.");
        return resumed;
    }

    // resumeActiveInSession: the voice path's one-active-drill policy, enforced inside the same update as creation so
    // concurrent conflicting starts cannot both create drills. A null topic resumes any active drill of the same mode
    // (legacy behaviour); an explicit topic resumes only an active drill started for that topic.
    public async Task<TrainingDrillView> StartAsync(StartTrainingDrillRequest request, CancellationToken ct, bool resumeActiveInSession = false)
    {
        Guard.Require(request.RequestId != Guid.Empty && Enum.IsDefined(request.Mode), 400, "Request identity and supported drill mode are required.");
        // ADR 0052: an exam is started on the screen only; the voice path (which resumes the session's active drill) can't start one.
        Guard.Require(request.Exam is null or true, 400, "Leave the exam flag out unless starting an exam.");
        Guard.Require(request.Exam != true || !resumeActiveInSession, 409, "An exam is started on the screen, not by voice.");
        if (request.Topic is { } requested)
        {
            Guard.Require(Enum.IsDefined(requested) && Topics.Contains(requested), 400, "There is no authored practice for that topic yet.");
            Guard.Require(request.Mode != TrainingMode.RandomMixedInterview, 400, "A mixed interview spans several topics; choose a single-topic style instead.");
            Guard.Require(request.QuestionId is not Guid pinned || QuestionBank.All.Any(q => q.Id == pinned && q.Domain == requested), 400,
                "The chosen question does not belong to that topic.");
        }
        var replay = await store.ReadAsync(s => Bound(s, request) is { } bound ? View(s, bound) : null, ct);
        if (replay is not null) return replay;
        Guard.Require(await sessions.GetAsync(request.SessionId, ct) is { Status: SessionStatus.Active }, 409, "Open an active session first.");
        var selection = await ReadSelectionAsync(store, ct);
        return await store.UpdateAsync(s =>
        {
            Guard.Require(!s.RetiredSessions.Contains(request.SessionId), 409, "This session was retired by retention.");
            if (Bound(s, request) is { } previous) return View(s, previous);
            if (resumeActiveInSession && s.TrainingDrills.Values.Where(d => d.SessionId == request.SessionId && d.Status == "Active")
                    .OrderByDescending(d => d.CreatedAt).ThenBy(d => d.Id).FirstOrDefault() is { } active)
            {
                Guard.Require(active.Mode == request.Mode && (request.Topic is null || active.RequestedTopic == request.Topic), 409,
                    "A different practice is active. Ask whether to stop it before starting another.");
                // An AI-generated drill resumes only through the generated path, which enforces current capture and audio
                // authority. Checked here, in the canonical write, so no caller (including a failed live-authority fallback, or
                // a drill that became active on another host) can resume it through the authored writer.
                Guard.Require(active.Generated is null, 409,
                    "This AI-generated practice can only continue from the current live voice session.");
                // A Forge drill continues only through the fenced Forge path (VC2), never through the authored resume.
                Guard.Require(active.Forge is null, 409, "This Forge practice can only continue from the live Forge voice session.");
                Guard.Require(active.Exam is null, 409, "This exam is on the screen.");
                // Bind this request to the drill it resumed, in the same update, so a later replay cannot start fresh work.
                // Revision is unchanged: the receipt is metadata, not a change to the drill's progress.
                var resumedBy = new Dictionary<Guid, string>(active.ResumedBy ?? new Dictionary<Guid, string>());
                Guard.Require(resumedBy.Count < MaximumResumes, 409, "This practice has been resumed too many times. Stop it and start a new one.");
                resumedBy[request.RequestId] = InputKey(request);
                var bound = active with { ResumedBy = resumedBy };
                s.TrainingDrills[active.Id] = bound;
                return View(s, bound);
            }
            var drill = Create(s, request, clock.GetUtcNow(), selection);
            if (request.Exam == true)
            {
                // ADR 0052: at most one open exam step per question version, so withholding has one clear end.
                var withheld = ExamPolicy.Withheld(s);
                Guard.Require(!drill.Steps.Any(st => withheld.Contains((st.QuestionId, st.QuestionVersion))), 409,
                    "That question is already in an unfinished exam. Finish or cancel it first.");
                drill = drill with { Exam = new TrainingDrillExam(drill.CreatedAt, []) };
            }
            s.TrainingDrills.Add(drill.Id, drill); return View(s, drill);
        }, ct);
    }

    /// <summary>
    /// ADR 0063 §4: what drill selection needs to know about the authored questions (their cards and whether each has a live
    /// attempt), read through the narrow ports before the write so selection never hydrates every card or attempt. A card that
    /// changes between this read and the write changes priority at most; the write re-checks only what it writes.
    /// </summary>
    public sealed record DrillSelection(IReadOnlyDictionary<Guid, LearningItem> Cards, IReadOnlySet<Guid> Attempted);

    public static async Task<DrillSelection> ReadSelectionAsync(IRuntimeReader reader, CancellationToken ct = default)
    {
        var ids = QuestionBank.All.Select(q => q.Id).ToArray();
        var cards = (await reader.ReadLearningItemsByIdsAsync(ids, ct)).ToDictionary(c => c.Id);
        var attempted = await reader.ReadAttemptedQuestionIdsAsync(ids, ct);
        return new(cards, attempted.ToHashSet());
    }

    // Builds a new authored drill for a validated request, without writing it. Shared by the authored start above and by callers
    // that create the drill inside their own canonical transaction (Forge consumption). With a selection read beforehand, it uses
    // only that; without one it reads the cards and attempts from state.
    internal static TrainingDrill Create(RuntimeState s, StartTrainingDrillRequest request, DateTimeOffset now, DrillSelection? selection = null)
    {
            LearningItem? CardOf(Guid id) => selection is not null ? selection.Cards.GetValueOrDefault(id) : s.Learning.GetValueOrDefault(id);
            bool Attempted(Guid id) => selection is not null ? selection.Attempted.Contains(id)
                : s.TrainingAttempts.Values.Any(a => a.QuestionId == id && a.DeletedAt is null && !a.Skipped);
            Guard.Require(s.TrainingDrills.Count < MaximumDrills, 409, "Drill history is full.");
            // ADR 0055 plan slice 3: a lab exercise is reached only here, pinned, as an exam rapid drill with no topic, so its worked
            // solution is withheld by the exam rule from the moment the task exists. It gets no card and no ordinary drill.
            if (request.QuestionId is Guid lab && Jarvis.Orchestrator.Lab.LabExercises.Contains(lab))
            {
                Guard.Require(request.Exam == true && request.Mode == TrainingMode.RapidDrill && request.Topic is null, 400, AuthoredQuestions.LabExamOnly);
                var question = AuthoredQuestions.Get(lab);
                return new TrainingDrill(request.RequestId, request.SessionId, request.Mode, lab, 1, "Active", now, DrillCatalog.Build(request.Mode, [question]), [], null);
            }
            // Topic filtering happens first, so priority, due ordering and shuffling only ever see that topic.
            var candidates = QuestionBank.All.Where(q => (request.Topic is null || q.Domain == request.Topic) && DrillCatalog.Supports(request.Mode, q)).ToList();
            if (request.Mode == TrainingMode.SpacedReview) candidates = candidates.Where(q => CardOf(q.Id) is { } card && card.DueAt <= now).ToList();
            if (request.QuestionId is Guid chosen)
            {
                Guard.Require(request.Mode != TrainingMode.RandomMixedInterview, 400, "Mixed interviews choose multiple domains; do not pin a question.");
                candidates = candidates.Where(q => q.Id == chosen).ToList();
            }
            Guard.Require(candidates.Count > 0, 409, request.Topic is not null
                ? request.Mode == TrainingMode.SpacedReview ? "No questions on that topic are due. Try another style for new practice on it."
                    : "That topic has no authored questions for this practice style. Try another style, such as a rapid drill."
                : request.Mode == TrainingMode.SpacedReview ? "No matching technical questions are due. Use another mode for new practice." : "No authored scenario supports this question and mode.");
            double Priority(TrainingQuestion q) => CardOf(q.Id) is { MasteryScore: double score } && score < 3 ? score - 10 :
                CardOf(q.Id) is { } item && item.DueAt <= now ? -1 : !Attempted(q.Id) ? 0 : 1;
            var ordered = candidates.OrderBy(Priority).ThenBy(q => CardOf(q.Id)?.DueAt ?? DateTimeOffset.MinValue).ThenBy(q => q.Id).ToList();
            if (request.Mode == TrainingMode.RandomMixedInterview)
            {
                var shuffled = ordered.ToArray(); Random.Shared.Shuffle(shuffled);
                ordered = shuffled.GroupBy(x => x.Domain).Select(g => g.OrderBy(Priority).First()).OrderBy(Priority).Take(3).ToList();
            }
            else ordered = ordered.Take(1).ToList();
            var drill = new TrainingDrill(request.RequestId, request.SessionId, request.Mode, request.QuestionId, 1, "Active", now,
                DrillCatalog.Build(request.Mode, ordered), [], request.Topic);
            return drill;
    }
    public Task<TrainingDrillView> CancelAsync(Guid id, int expectedRevision, CancellationToken ct) => store.UpdateAsync(s =>
    {
        Guard.Require(s.TrainingDrills.TryGetValue(id, out var drill), 404, "Drill not found.");
        if (drill.Status == "Cancelled") return View(s, drill);
        Guard.Require(drill.Revision == expectedRevision && drill.Status == "Active", 409, "Drill changed or is already finished.");
        // Shared with generated drills: also clears a pending need and records why it ended. Authored drills are unchanged.
        // ADR 0052: cancelling an exam closes every step, so nothing stays withheld; no attempt is created.
        var updated = ExamPolicy.Close(GeneratedDrillFlow.Cancel(drill), drill.Steps.Select(st => st.Index));
        s.TrainingDrills[id] = updated; return View(s, updated);
    }, ct);
    /// <summary>
    /// ADR 0052 §3: reveal one exam step's reference. The step joins AssistedSteps and ClosedSteps (both only grow); an attempt already
    /// saved for it is marked assisted and its card rebuilt in the same update, so the assisted score leaves the canonical evidence. The
    /// request id is bound to the step: a replay returns the current view, another step or drill is a 409. A stale revision is a 409.
    /// </summary>
    public Task<TrainingDrillView> RevealAsync(Guid id, int stepIndex, RevealExamStepRequest request, CancellationToken ct) => store.UpdateAsync(s =>
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request ID is required.");
        Guard.Require(s.TrainingDrills.TryGetValue(id, out var drill), 404, "Drill not found.");
        Guard.Require(drill!.Exam is not null, 409, "Only an exam step can be revealed.");
        if (drill.Exam.RevealedBy?.TryGetValue(request.RequestId, out var revealed) == true)
        {
            // Only the identical request replays: same step and the revision it originally expected (E206-1).
            Guard.Require(revealed.Step == stepIndex && revealed.ExpectedRevision == request.ExpectedRevision, 409,
                "That reveal request was used for different input.");
            return View(s, drill);
        }
        Guard.Require(s.TrainingDrills.Values.All(d => d.Exam?.RevealedBy?.ContainsKey(request.RequestId) != true), 409, "That reveal request was used for another exam.");
        Guard.Require(drill.Revision == request.ExpectedRevision, 409, "The exam changed. Reload it before revealing.");
        Guard.Require(drill.Status != "Cancelled", 409, "A cancelled exam can't be revealed.");
        Guard.Require(stepIndex >= 0 && stepIndex < drill.Steps.Count, 404, "That step isn't in this exam.");
        // A step is revealed once: a fresh request for it changes nothing, so it is refused and state stays bounded (E206-2).
        Guard.Require(drill.Exam.AssistedSteps?.Contains(stepIndex) != true, 409, "That step is already revealed. Reload the exam to see it.");
        var assisted = (drill.Exam.AssistedSteps ?? []).Append(stepIndex).Distinct().Order().ToArray();
        var reveals = new Dictionary<Guid, ExamRevealReceipt>(drill.Exam.RevealedBy ?? new Dictionary<Guid, ExamRevealReceipt>())
            { [request.RequestId] = new ExamRevealReceipt(stepIndex, request.ExpectedRevision) };
        var updated = ExamPolicy.Close(drill with { Revision = drill.Revision + 1, Exam = drill.Exam with { AssistedSteps = assisted, RevealedBy = reveals } }, [stepIndex]);
        s.TrainingDrills[id] = updated;
        // An answer already saved for this step becomes assisted, and its card is rebuilt without it.
        foreach (var attemptId in updated.AttemptIds)
            if (s.TrainingAttempts.GetValueOrDefault(attemptId) is { StepIndex: var index, Assisted: not true } attempt && index == stepIndex)
            {
                s.TrainingAttempts[attemptId] = attempt with { Assisted = true };
                if (s.TrainingBaselines.ContainsKey(attempt.QuestionId)) TrainingProjection.Rebuild(s, attempt.QuestionId);
            }
        return View(s, updated);
    }, ct);

    // ADR 0052: every drill view passes through the withholding rule, read from the same state.
    public static TrainingDrillView View(RuntimeState state, TrainingDrill drill)
    {
        var withheld = ExamPolicy.Withheld(state);
        return new(ExamPolicy.Project(drill, withheld),
            drill.AttemptIds.Select(id => state.TrainingAttempts[id]).Where(x => x.DeletedAt is null).Select(x => ExamPolicy.Project(x, withheld)).ToList());
    }
}
