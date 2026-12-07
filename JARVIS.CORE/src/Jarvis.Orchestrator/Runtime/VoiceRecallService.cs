using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Runtime;

public sealed class VoiceRecallService(IRuntimeStore store, ISessionReader sessions, TimeProvider clock)
{
    private static string Fingerprint(LearningItem card) => PrivacyData.Hash(JsonSerializer.Serialize(card));
    private static VoiceRecall? Active(RuntimeState s, Guid session) => s.VoiceRecalls.Values
        .Where(r => r.SessionId == session && r.Status is "Question" or "Rating").OrderByDescending(r => r.CreatedAt).FirstOrDefault();
    public async Task<VoiceRecallView?> RunAsync(Guid sessionId, string action, Guid sourceId, string rating, CancellationToken ct)
    {
        Guard.Require(action is "start" or "current" or "reveal" or "rate" or "stop", 400, "Unsupported recall action.");
        Guard.Require(action == "rate" || rating == "None", 400, "A rating is only valid after recall and reference reveal.");
        var session = await sessions.GetAsync(sessionId, ct);
        Guard.Require(session is { Status: SessionStatus.Active }, 409, "Resume the conversation before reviewing cards.");
        var source = session.Messages?.LastOrDefault(m => m.Role == ChatRoles.User);
        if (action != "current") Guard.Require(source is not null && !source.Restricted && source.RequestId == sourceId, 409, "Use the latest unrestricted captured user speech for that review action.");
        // ADR 0063 slice 3a: every action except rate reads its cards through the narrow ports before the write, so it never hydrates
        // every card. Slice 3b: rate decides and writes in one store operation that locks only the recalled card's rows.
        if (action == "rate") return await RateAsync(sessionId, sourceId, rating, source, ct);
        // VRLP-M1: the recall rows can change between the pre-read and the write (a concurrent start, stop or reveal). The write
        // detects a pre-read that no longer matches and changes nothing; the read then repeats, a bounded number of times.
        var startKey = VoicePracticeService.Operation("recall-start", sessionId, sourceId);
        for (var pass = 1; pass <= MaximumPasses; pass++)
        {
            var needed = await store.ReadAsync(s =>
            {
                var active = Active(s, sessionId);
                var replay = s.VoiceRecalls.GetValueOrDefault(startKey);
                return (Ids: new[] { active?.CardId, replay?.CardId }.OfType<Guid>().ToArray(),
                    NeedsNext: action == "start" && active is null && replay is null);
            }, ct);
            // VRLP-L1: a new start uses the card the paged due read returned; it isn't read twice.
            var next = needed.NeedsNext ? (await LearningContextReads.DueGeneralAsync(store, clock.GetUtcNow(), 1, ct)).FirstOrDefault() : null;
            var cards = needed.Ids.Length == 0 ? new Dictionary<Guid, LearningItem>()
                : (await store.ReadLearningItemsByIdsAsync(needed.Ids, ct)).ToDictionary(c => c.Id);
            if (next is not null) cards[next.Id] = next;
            var outcome = await AttemptAsync(sessionId, action, sourceId, rating, source, new PreRead(needed.Ids.ToHashSet(), needed.NeedsNext, next, cards), ct);
            if (!outcome.Stale) return outcome.View;
        }
        throw new DomainException(409, "The review changed while it was being read. Try again.");
    }

    public const int MaximumPasses = 3;
    private sealed record PreRead(IReadOnlySet<Guid> Queried, bool NeedsNext, LearningItem? Next, IReadOnlyDictionary<Guid, LearningItem> Cards);
    private sealed record Outcome(bool Stale, VoiceRecallView? View);
    private static readonly Outcome Stale = new(true, null);

    private Task<Outcome> AttemptAsync(Guid sessionId, string action, Guid sourceId, string rating, ChatMessage? source,
        PreRead pre, CancellationToken ct) =>
        store.UpdateAsync(s => Decide(s, sessionId, action, sourceId, rating, source, pre, null, null), ct);

    // ADR 0063 §3: the recall row names the card (cold state); the one-card operation then locks that card's rows, checks the recall
    // fingerprint under that lock, schedules through the shared decision and records the review and the completed recall together.
    private async Task<VoiceRecallView?> RateAsync(Guid sessionId, Guid sourceId, string rating, ChatMessage? source, CancellationToken ct)
    {
        var reviewId = VoicePracticeService.Operation("recall-rate", sessionId, sourceId);
        for (var pass = 1; pass <= MaximumPasses; pass++)
        {
            var cardId = await store.ReadAsync(s => (s.VoiceRecalls.Values.FirstOrDefault(r => r.SessionId == sessionId && r.RatingUtteranceId == sourceId)
                ?? Active(s, sessionId))?.CardId, ct);
            var outcome = await store.UpdateWithLearningCardAsync(cardId ?? Guid.Empty, reviewId,
                (s, unit) => Decide(s, sessionId, "rate", sourceId, rating, source, null, unit, cardId), ct);
            if (!outcome.Stale) return outcome.View;
        }
        throw new DomainException(409, "The review changed while it was being read. Try again.");
    }

    private Outcome Decide(RuntimeState s, Guid sessionId, string action, Guid sourceId, string rating, ChatMessage? source,
        PreRead? pre, LearningCardUnit? unit, Guid? expectedCard)
    {
        {
            // Rate uses only the locked card; every other action uses the cards read before the write.
            Func<Guid, LearningItem?> lookup = unit is not null ? id => id == expectedCard ? unit.Card : null : id => pre!.Cards.GetValueOrDefault(id);
            Outcome Done(VoiceRecallView? view) => new(false, view);
            Guard.Require(!s.RetiredSessions.Contains(sessionId), 409, "This conversation was retired.");
            var now = clock.GetUtcNow(); var active = Active(s, sessionId);
            var startId = VoicePracticeService.Operation("recall-start", sessionId, sourceId);
            // Completed operations replay without advancing another card or scheduling twice.
            if (pre is not null) {
                // The pre-read must still describe the recall rows; otherwise change nothing and read again.
                var replay = s.VoiceRecalls.GetValueOrDefault(startId);
                if (active is not null && !pre.Queried.Contains(active.CardId)) return Stale;
                if (action == "start" && replay is not null && !pre.Queried.Contains(replay.CardId)) return Stale;
                if (action == "start" && active is null && replay is null && !pre.NeedsNext) return Stale;
            }
            // The recall the pre-read named must still be the one this rating applies to; otherwise write nothing and read again.
            if (unit is not null && (s.VoiceRecalls.Values.FirstOrDefault(r => r.SessionId == sessionId && r.RatingUtteranceId == sourceId) ?? active)?.CardId != expectedCard)
                return Stale;
            if (action == "start" && s.VoiceRecalls.TryGetValue(startId, out var started)) return Done(View(s, started, lookup));
            if (action == "rate" && s.VoiceRecalls.Values.FirstOrDefault(r => r.SessionId == sessionId && r.RatingUtteranceId == sourceId) is { } rated)
            {
                Guard.Require(rated.Rating?.ToString() == rating, 409, "That utterance already recorded a different rating.");
                return Done(View(s, rated, lookup, unit?.Replay?.Result.DueAt, readReviews: unit is null));
            }
            if (action == "current") return Done(active is null ? null : View(s, active, lookup));
            if (action == "start")
            {
                if (active is not null) return Done(View(s, active, lookup));
                Guard.Require(s.VoiceRecalls.Count < 1000, 409, "Voice recall history is full; apply retention before starting more.");
                // The earliest general (not Lab, not private) due card, as the paged due read returned it; rechecked here.
                var card = pre!.Next;
                if (card is null || !LearningOverviewBuilder.General(card) || card.DueAt > now) return Done(null);
                var recall = new VoiceRecall(startId, sessionId, card.Id, Fingerprint(card), "Question", sourceId, now, now);
                s.VoiceRecalls.Add(recall.Id, recall); return Done(View(s, recall, lookup));
            }
            if (action == "stop")
            {
                if (active is null) return Done(null);
                var stopped = active with { Status = "Cancelled", UpdatedAt = now }; s.VoiceRecalls[stopped.Id] = stopped; return Done(View(s, stopped, lookup));
            }
            Guard.Require(active is not null, 409, "Start a due-card review first.");
            var item = Card(lookup, active);
            if (action == "reveal")
            {
                if (active.Status == "Rating" && active.AnswerUtteranceId == sourceId) return Done(View(s, active, lookup));
                Guard.Require(active.Status == "Question" && sourceId != active.StartUtteranceId && source!.At >= active.CreatedAt,
                    409, "Wait for the user to attempt the question before revealing its reference.");
                var revealed = active with { Status = "Rating", AnswerUtteranceId = sourceId, UpdatedAt = now };
                s.VoiceRecalls[revealed.Id] = revealed; return Done(View(s, revealed, lookup));
            }
            Guard.Require(active.Status == "Rating" && sourceId != active.AnswerUtteranceId && source!.At >= active.UpdatedAt,
                409, "Reveal the reference, then ask the user for Again, Hard, Good or Easy.");
            var spoken = Regex.Match(source!.Text.Trim(), @"^(?:(?:I (?:would )?rate (?:that|it)(?: as)?|rate (?:that|it)|that was)\s+)?(again|hard|good|easy)[.!?]?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            Guard.Require(spoken.Success && Enum.TryParse<ReviewRating>(spoken.Groups[1].Value, true, out var parsed) && parsed.ToString() == rating,
                400, "Ask for one explicit rating: Again, Hard, Good or Easy. Do not infer a rating from conversation.");
            var chosen = Enum.Parse<ReviewRating>(rating);
            var scheduled = unit!.Review(new(VoicePracticeService.Operation("recall-rate", sessionId, sourceId), chosen, 0), now, "not_measured");
            var complete = active with { Status = "Completed", RatingUtteranceId = sourceId, Rating = chosen, UpdatedAt = now };
            s.VoiceRecalls[complete.Id] = complete; return Done(View(s, complete, lookup, scheduled.DueAt, readReviews: false));
        }
    }
    private static LearningItem Card(Func<Guid, LearningItem?> lookup, VoiceRecall recall)
    {
        var card = lookup(recall.CardId);
        Guard.Require(card is not null && Fingerprint(card) == recall.CardFingerprint,
            409, "This card changed or was reviewed elsewhere. Stop this recall and start a fresh one.");
        return card!;
    }
    // VRRS-M1: the rate path (readReviews false) never falls back to the review store; its due time comes from the locked unit.
    private static VoiceRecallView View(RuntimeState s, VoiceRecall recall, Func<Guid, LearningItem?> lookup, DateTimeOffset? knownDue = null,
        bool readReviews = true)
    {
        var finished = recall.Status is "Completed" or "Cancelled";
        var card = finished ? lookup(recall.CardId) : Card(lookup, recall);
        // Only a rated recall reads its review (to show the next due time); that replay path still reads the review history.
        var due = knownDue ?? (readReviews && recall.RatingUtteranceId is Guid rated ? s.Reviews.GetValueOrDefault(VoicePracticeService.Operation("recall-rate", recall.SessionId, rated))?.Result.DueAt : null);
        return new(recall.Id, recall.CardId, recall.Status, card?.Domain.ToString(), finished ? null : card?.Prompt,
            // ADR 0052: a card whose question is open in an exam never reveals its answer by voice.
            recall.Status == "Rating" && card is not null ? Jarvis.Orchestrator.Training.ExamPolicy.Project(card, Jarvis.Orchestrator.Training.ExamPolicy.Withheld(s)).Answer : null,
            recall.Rating?.ToString(), due, "not_measured",
            card?.GeneratedQuestionId is not null ? VoiceRecallView.GeneratedOrigin : null);
    }
}
public sealed record VoiceRecallView(Guid RecallId, Guid CardId, string Status, string? Domain, string? Prompt,
    string? Reference, string? Rating, DateTimeOffset? NextDueAt, string TimingSource, string? Origin = null)
{
    // Trusted origin of an AI-generated card: its reference is AI-written and not verified.
    public const string GeneratedOrigin = Jarvis.Orchestrator.Training.TrainingProjection.GeneratedOrigin;
}
