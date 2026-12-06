using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Interviews;

/// <summary>
/// ADR 0056 slice 3: creating and editing remembered interviews on the owner's private page. Every change is one core transaction that
/// checks and advances the record revision, so a stale page is refused rather than overwriting newer content. Deletion stays with
/// <see cref="InterviewRecordPrivacy"/>, which purges every copy. No model is used.
/// </summary>
public sealed class InterviewRecordService(ICoreTransaction transaction, TimeProvider clock)
{
    private const string Owner = InterviewRecords.OwnerScope;

    public Task<IReadOnlyList<InterviewRecord>> ListAsync(CancellationToken ct) => transaction.ExecuteAsync<IReadOnlyList<InterviewRecord>>(async w =>
        (await w.ListInterviewRecordsAsync(Owner)).Where(r => r.DeletedAt is null).ToArray(), ct);

    public const int HistoryPageMax = 50, HistoryPageDefault = 20;

    /// <summary>
    /// ADR 0056 §5: the performance history, newest interview first (by date, then creation), paged. Counts come from the live questions and
    /// the record's live drill cards; a card counts as recalled when its latest review was Good or Easy. The outcome is only ever the owner's.
    /// </summary>
    public Task<InterviewHistoryPage> HistoryAsync(int? page, int? pageSize, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var number = page ?? 1; var size = pageSize ?? HistoryPageDefault;
        Guard.Require(number >= 1 && size is >= 1 and <= HistoryPageMax, 400, $"Choose a page from 1 and a page size from 1 to {HistoryPageMax}.");
        var records = (await w.ListInterviewRecordsAsync(Owner)).Where(r => r.DeletedAt is null)
            .OrderByDescending(r => r.Date).ThenByDescending(r => r.CreatedAt).ThenBy(r => r.Id).ToArray();
        var state = w.Runtime;
        var latest = state.Reviews.Values.GroupBy(r => r.Event.LearningItemId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Event.ReviewedAt).ThenByDescending(r => r.Event.Id).First().Event.Rating);   // IHIST-L1
        var items = new List<InterviewHistoryItem>();
        // IHIST-1: the offset in long, so a large page can never wrap round to an earlier slice; a page past the end is empty.
        var offset = (long)(number - 1) * size;
        foreach (var record in offset < records.Length ? records.Skip((int)offset).Take(size) : [])
        {
            var questions = (await w.ListInterviewQuestionsAsync(Owner, record.Id)).Where(q => q.DeletedAt is null).ToArray();
            var cards = state.Learning.Values.Where(c => c.InterviewRecordId == record.Id).Select(c => c.Id).ToArray();
            items.Add(new InterviewHistoryItem(record, questions.Length, questions.Count(q => q.AnswerTurnId is not null || q.AnswerText is not null),
                questions.Count(q => q.Weak is not null), cards.Length, cards.Count(c => latest.TryGetValue(c, out var rating) && rating >= ReviewRating.Good)));
        }
        return new InterviewHistoryPage(items, number, size, records.Length);
    }, ct);

    public Task<InterviewRecordView> GetAsync(Guid id, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var record = Live(await w.ReadInterviewRecordAsync(Owner, id));
        return new InterviewRecordView(record, (await w.ListInterviewQuestionsAsync(Owner, id)).Where(q => q.DeletedAt is null).ToArray());
    }, ct);

    /// <summary>Creates a record. Replaying the same request returns it while it still holds what was asked; anything else is a 409.</summary>
    public Task<InterviewRecord> CreateAsync(CreateInterviewRecordRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request id is required.");
        var company = request.Company?.Trim() ?? ""; var role = request.Role?.Trim() ?? ""; var note = Blank(request.Note);
        if (await w.ReadInterviewRecordByRequestAsync(Owner, request.RequestId) is { } previous)
        {
            var record = Live(previous);
            Guard.Require((record.Company, record.Role, record.Date, record.Stage, record.Note, record.Outcome) == (company, role, request.Date, request.Stage, note, request.Outcome),
                409, "That request was used for a different interview, or the interview has changed since.");
            return record;
        }
        var now = clock.GetUtcNow();
        var created = new InterviewRecord(Owner, Guid.NewGuid(), request.RequestId, company, role, request.Date, request.Stage, note, request.Outcome, now, now, 1);
        InterviewRecords.Validate(created);
        await w.SaveInterviewRecordAsync(created);
        return created;
    }, ct);

    public Task<InterviewRecord> UpdateAsync(Guid id, UpdateInterviewRecordRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var current = Current(await w.ReadInterviewRecordAsync(Owner, id), request.ExpectedRevision);
        var updated = current with
        {
            Company = request.Company?.Trim() ?? "", Role = request.Role?.Trim() ?? "", Date = request.Date, Stage = request.Stage, Note = Blank(request.Note),
            Outcome = request.Outcome, UpdatedAt = clock.GetUtcNow(), Revision = current.Revision + 1,
        };
        InterviewRecords.Validate(updated);
        await w.SaveInterviewRecordAsync(updated);
        return updated;
    }, ct);

    /// <summary>
    /// Adds or edits one question by its caller-chosen id, at the expected record revision. A new id adds the question at the end (or the
    /// given position); an existing id is revised by the version rule (a text or answer change advances its version; a move doesn't). A
    /// deleted question's id is never reused. The record revision advances with every change.
    /// </summary>
    public Task<InterviewRecordView> SaveQuestionAsync(Guid recordId, Guid questionId, SaveInterviewQuestionRequest request, CancellationToken ct) =>
        transaction.ExecuteAsync(async w =>
        {
            Guard.Require(questionId != Guid.Empty, 400, "A question id is required.");
            var record = Current(await w.ReadInterviewRecordAsync(Owner, recordId), request.ExpectedRecordRevision);
            var questions = await w.ListInterviewQuestionsAsync(Owner, recordId);
            var now = clock.GetUtcNow(); var text = request.Text?.Trim() ?? ""; var answer = Blank(request.AnswerText);
            var existing = questions.SingleOrDefault(q => q.Id == questionId);
            InterviewQuestion saved;
            if (existing is null)
            {
                var position = request.Position ?? (questions.Where(q => q.DeletedAt is null).Select(q => q.Position).DefaultIfEmpty(-1).Max() + 1);
                saved = new InterviewQuestion(Owner, recordId, questionId, 1, position, text, null, answer, null, null, false, now);
                InterviewRecords.Validate(saved);
            }
            else
            {
                Guard.Require(existing.AnswerTurnId is null || answer is null, 409, "That answer was captured by voice; edit it there, not as text.");
                saved = InterviewRecords.Revise(existing, existing with
                {
                    Text = text, AnswerText = existing.AnswerTurnId is null ? answer : null, Position = request.Position ?? existing.Position,
                }, now);
                // ADR 0056 §4: a text or answer change retires the drill cards approved for earlier versions (their review history goes
                // with them) and nothing is rebound to the new text; the owner can approve the new version. A move changes nothing.
                if (saved.Version != existing.Version)
                {
                    RetireDrills(w.Runtime, questionId, saved.Version, now);
                    saved = saved with { Drill = false };
                }
            }
            await w.SaveInterviewQuestionAsync(saved);
            var revised = record with { UpdatedAt = now, Revision = record.Revision + 1 };
            await w.SaveInterviewRecordAsync(revised);
            return new InterviewRecordView(revised, (await w.ListInterviewQuestionsAsync(Owner, recordId)).Where(q => q.DeletedAt is null).ToArray());
        }, ct);

    /// <summary>ADR 0056 §3: the deterministic comparison of the record's questions against the owner's current stories and CV claims.</summary>
    public Task<InterviewComparisonView> CompareAsync(Guid id, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var record = Live(await w.ReadInterviewRecordAsync(Owner, id));
        var state = w.Runtime;
        // IDEB-L2: a voice answer is compared by its canonical captured turn: the owner's unrestricted speech in one of this record's debriefs.
        var sessions = state.VoiceCoachings.Values.Where(p => p.InterviewRecordId == id).Select(p => p.SessionId).ToHashSet();
        string? Spoken(Guid turn) => state.VoiceTurns.TryGetValue(turn, out var v) && v.Role == ChatRoles.User && !v.Restricted && sessions.Contains(v.SessionId) ? v.Text : null;
        return InterviewComparison.For(record, await w.ListInterviewQuestionsAsync(Owner, id), state.Stories.Values, Spoken);
    }, ct);

    /// <summary>The owner confirms a weak or generic mark, or clears it (null), at the expected record revision. A mark isn't content.</summary>
    public Task<InterviewRecordView> MarkQuestionAsync(Guid recordId, Guid questionId, MarkInterviewQuestionRequest request, CancellationToken ct) =>
        transaction.ExecuteAsync(async w =>
        {
            var record = Current(await w.ReadInterviewRecordAsync(Owner, recordId), request.ExpectedRecordRevision);
            var question = (await w.ListInterviewQuestionsAsync(Owner, recordId)).SingleOrDefault(q => q.Id == questionId);
            Guard.Require(question is not null, 404, "There's no question with that id.");
            var now = clock.GetUtcNow();
            await w.SaveInterviewQuestionAsync(InterviewRecords.Revise(question!, question! with { Weak = request.Weak }, now));
            var revised = record with { UpdatedAt = now, Revision = record.Revision + 1 };
            await w.SaveInterviewRecordAsync(revised);
            return new InterviewRecordView(revised, (await w.ListInterviewQuestionsAsync(Owner, recordId)).Where(q => q.DeletedAt is null).ToArray());
        }, ct);

    /// <summary>
    /// ADR 0056 §3: the owner confirms which stories and CV claims a question draws on, replacing its links, at the expected record revision.
    /// Each link is bound to the story's current version; a claim must be in the story now. A link isn't content (the version stays).
    /// </summary>
    public Task<InterviewRecordView> LinkQuestionAsync(Guid recordId, Guid questionId, LinkInterviewQuestionRequest request, CancellationToken ct) =>
        transaction.ExecuteAsync(async w =>
        {
            var record = Current(await w.ReadInterviewRecordAsync(Owner, recordId), request.ExpectedRecordRevision);
            var question = (await w.ListInterviewQuestionsAsync(Owner, recordId)).SingleOrDefault(q => q.Id == questionId);
            Guard.Require(question is not null, 404, "There's no question with that id.");
            Guard.Require(request.Links is not null && request.Links.All(l => l is not null), 400, "Give the links (an empty list clears them).");
            var links = request.Links!.Select(choice =>
            {
                Guard.Require(w.Runtime.Stories.TryGetValue(choice.StoryId, out var story), 404, "There's no story with that id.");
                Guard.Require(choice.Kind != InterviewRecords.LinkClaim || choice.ClaimHash is { } hash && Coaching.CvClaims.Hashes(story!).Contains(hash), 409,
                    "That claim is no longer in the story.");
                return new InterviewLink(choice.Kind, story!.Id, story.Version, choice.ClaimHash);
            }).ToArray();
            var now = clock.GetUtcNow();
            await w.SaveInterviewQuestionAsync(InterviewRecords.Revise(question!, question! with { Links = links.Length == 0 ? null : links }, now));
            var revised = record with { UpdatedAt = now, Revision = record.Revision + 1 };
            await w.SaveInterviewRecordAsync(revised);
            return new InterviewRecordView(revised, (await w.ListInterviewQuestionsAsync(Owner, recordId)).Where(q => q.DeletedAt is null).ToArray());
        }, ct);

    /// <summary>The fixed, neutral text of every remembered-interview card (§1a): no company, role, question or answer.</summary>
    public const string DrillPrompt = "A question from a real interview";
    public const string DrillAnswer = "Open it in your private interview page and answer it again, using your own evidence.";
    public const string DrillAnswerNoStory = "Open it in your private interview page and answer it again. Your answer had no linked story: link one first.";

    /// <summary>The stable card id for one approved question version, so a replayed approval finds the same card.</summary>
    public static Guid DrillCardId(Guid questionId, int version) => AgentRuntime.StableId($"interview-drill-v1:{questionId}:{version}");

    /// <summary>
    /// ADR 0056 §4: the owner approves a private drill card for a question they marked weak or generic, at the record revision and the
    /// question version shown. The card is ADR 0021's private card: the neutral text, the record, question and approved version, left out of
    /// every general reader by the classifier, and due through the existing scheduler. Replaying an approval returns the same card; a
    /// changed question can't reuse an older approval.
    /// </summary>
    public Task<InterviewDrillResult> ApproveDrillAsync(Guid recordId, Guid questionId, ApproveInterviewDrillRequest request, CancellationToken ct) =>
        transaction.ExecuteAsync(async w =>
        {
            var record = Live(await w.ReadInterviewRecordAsync(Owner, recordId));
            var question = (await w.ListInterviewQuestionsAsync(Owner, recordId)).SingleOrDefault(q => q.Id == questionId);
            Guard.Require(question is { DeletedAt: null }, 404, "There's no question with that id.");
            Guard.Require(question!.Version == request.ExpectedQuestionVersion, 409, "That question changed. Reload it and approve the current version.");
            var cardId = DrillCardId(questionId, question.Version);
            var state = w.Runtime;
            if (state.Learning.ContainsKey(cardId))                                                 // a replay: the same card, whatever the record revision now
                return new InterviewDrillResult(new InterviewRecordView(record, (await w.ListInterviewQuestionsAsync(Owner, recordId)).Where(q => q.DeletedAt is null).ToArray()), cardId);
            Guard.Require(record.Revision == request.ExpectedRecordRevision, 409, "That interview changed. Reload it and try again.");
            Guard.Require(question.Weak is not null, 409, "Mark the question weak or generic before making a drill from it.");
            Guard.Require(state.Learning.Count < 10000, 409, "Learning capacity reached.");
            var now = clock.GetUtcNow();
            // IDRILL-L1: only a current link counts (a story edited or deleted since doesn't); a legacy story id counts while the story exists.
            var linked = (question.Links ?? []).Any(l => InterviewComparison.IsCurrent(l, state.Stories.GetValueOrDefault(l.StoryId))) ||
                (question.StoryIds ?? []).Any(state.Stories.ContainsKey);
            state.Learning.Add(cardId, new LearningItem(cardId, LearningDomain.InterviewStory, DrillPrompt, linked ? DrillAnswer : DrillAnswerNoStory, 1, 5, now, now,
                InterviewRecordId: recordId, InterviewQuestionId: questionId, InterviewQuestionVersion: question.Version));
            await w.SaveInterviewQuestionAsync(InterviewRecords.Revise(question, question with { Drill = true }, now));
            var revised = record with { UpdatedAt = now, Revision = record.Revision + 1 };
            await w.SaveInterviewRecordAsync(revised);
            return new InterviewDrillResult(new InterviewRecordView(revised, (await w.ListInterviewQuestionsAsync(Owner, recordId)).Where(q => q.DeletedAt is null).ToArray()), cardId);
        }, ct);

    // Removes the drill cards of earlier versions of a question, through the shared card removal (reviews, recalls, receipts and attempts).
    internal static void RetireDrills(RuntimeState state, Guid questionId, int currentVersion, DateTimeOffset at)
    {
        var cards = state.Learning.Values.Where(c => c.InterviewQuestionId == questionId && c.InterviewQuestionVersion != currentVersion).Select(c => c.Id).ToHashSet();
        if (cards.Count > 0) LearningCardRemoval.Remove(state, cards, at);
    }

    private static InterviewRecord Live(InterviewRecord? record)
    {
        Guard.Require(record is { DeletedAt: null }, 404, "There's no interview with that id.");
        return record!;
    }

    private static InterviewRecord Current(InterviewRecord? record, int expectedRevision)
    {
        var live = Live(record);
        Guard.Require(live.Revision == expectedRevision, 409, "The interview changed. Reload it and try again.");
        return live;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
