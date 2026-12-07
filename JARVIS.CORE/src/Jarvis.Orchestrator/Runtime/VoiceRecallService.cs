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
        // every card. The recall rows it needs are cold state. A card that changes between this read and the write is caught by the
        // recall fingerprint when the card is rated (under the store lock).
        var startKey = VoicePracticeService.Operation("recall-start", sessionId, sourceId);
        var needed = await store.ReadAsync(s =>
        {
            var active = Active(s, sessionId);
            var replay = s.VoiceRecalls.GetValueOrDefault(startKey);
            var rated = s.VoiceRecalls.Values.FirstOrDefault(r => r.SessionId == sessionId && r.RatingUtteranceId == sourceId);
            return (Ids: new[] { active?.CardId, replay?.CardId, rated?.CardId }.OfType<Guid>().ToArray(),
                NeedsNext: action == "start" && active is null && replay is null);
        }, ct);
        var next = needed.NeedsNext ? (await LearningContextReads.DueGeneralAsync(store, clock.GetUtcNow(), 1, ct)).FirstOrDefault() : null;
        var cards = needed.Ids.Length == 0 && next is null ? new Dictionary<Guid, LearningItem>()
            : (await store.ReadLearningItemsByIdsAsync(needed.Ids.Append(next?.Id ?? Guid.Empty).Where(id => id != Guid.Empty).ToArray(), ct)).ToDictionary(c => c.Id);
        return await store.UpdateAsync(s =>
        {
            // Rate decides its write from the card under the lock; every other action uses the cards read above.
            Func<Guid, LearningItem?> lookup = action == "rate" ? id => s.Learning.GetValueOrDefault(id) : id => cards.GetValueOrDefault(id);
            Guard.Require(!s.RetiredSessions.Contains(sessionId), 409, "This conversation was retired.");
            var now = clock.GetUtcNow(); var active = Active(s, sessionId);
            var startId = VoicePracticeService.Operation("recall-start", sessionId, sourceId);
            // Completed operations replay without advancing another card or scheduling twice.
            if (action == "start" && s.VoiceRecalls.TryGetValue(startId, out var started)) return View(s, started, lookup);
            if (action == "rate" && s.VoiceRecalls.Values.FirstOrDefault(r => r.SessionId == sessionId && r.RatingUtteranceId == sourceId) is { } rated)
            {
                Guard.Require(rated.Rating?.ToString() == rating, 409, "That utterance already recorded a different rating.");
                return View(s, rated, lookup);
            }
            if (action == "current") return active is null ? null : View(s, active, lookup);
            if (action == "start")
            {
                if (active is not null) return View(s, active, lookup);
                Guard.Require(s.VoiceRecalls.Count < 1000, 409, "Voice recall history is full; apply retention before starting more.");
                // The earliest general (not Lab, not private) due card, chosen by the paged read above.
                var card = next is null ? null : cards.GetValueOrDefault(next.Id);
                if (card is null) return null;
                var recall = new VoiceRecall(startId, sessionId, card.Id, Fingerprint(card), "Question", sourceId, now, now);
                s.VoiceRecalls.Add(recall.Id, recall); return View(s, recall, lookup);
            }
            if (action == "stop")
            {
                if (active is null) return null;
                var stopped = active with { Status = "Cancelled", UpdatedAt = now }; s.VoiceRecalls[stopped.Id] = stopped; return View(s, stopped, lookup);
            }
            Guard.Require(active is not null, 409, "Start a due-card review first.");
            var item = Card(lookup, active);
            if (action == "reveal")
            {
                if (active.Status == "Rating" && active.AnswerUtteranceId == sourceId) return View(s, active, lookup);
                Guard.Require(active.Status == "Question" && sourceId != active.StartUtteranceId && source!.At >= active.CreatedAt,
                    409, "Wait for the user to attempt the question before revealing its reference.");
                var revealed = active with { Status = "Rating", AnswerUtteranceId = sourceId, UpdatedAt = now };
                s.VoiceRecalls[revealed.Id] = revealed; return View(s, revealed, lookup);
            }
            Guard.Require(active.Status == "Rating" && sourceId != active.AnswerUtteranceId && source!.At >= active.UpdatedAt,
                409, "Reveal the reference, then ask the user for Again, Hard, Good or Easy.");
            var spoken = Regex.Match(source!.Text.Trim(), @"^(?:(?:I (?:would )?rate (?:that|it)(?: as)?|rate (?:that|it)|that was)\s+)?(again|hard|good|easy)[.!?]?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            Guard.Require(spoken.Success && Enum.TryParse<ReviewRating>(spoken.Groups[1].Value, true, out var parsed) && parsed.ToString() == rating,
                400, "Ask for one explicit rating: Again, Hard, Good or Easy. Do not infer a rating from conversation.");
            var chosen = Enum.Parse<ReviewRating>(rating);
            LearningService.Apply(s, item.Id, new(VoicePracticeService.Operation("recall-rate", sessionId, sourceId), chosen, 0), now, "not_measured");
            var complete = active with { Status = "Completed", RatingUtteranceId = sourceId, Rating = chosen, UpdatedAt = now };
            s.VoiceRecalls[complete.Id] = complete; return View(s, complete, lookup);
        }, ct);
    }
    private static LearningItem Card(Func<Guid, LearningItem?> lookup, VoiceRecall recall)
    {
        var card = lookup(recall.CardId);
        Guard.Require(card is not null && Fingerprint(card) == recall.CardFingerprint,
            409, "This card changed or was reviewed elsewhere. Stop this recall and start a fresh one.");
        return card!;
    }
    private static VoiceRecallView View(RuntimeState s, VoiceRecall recall, Func<Guid, LearningItem?> lookup)
    {
        var finished = recall.Status is "Completed" or "Cancelled";
        var card = finished ? lookup(recall.CardId) : Card(lookup, recall);
        // Only a rated recall reads its review (to show the next due time); that replay path still reads the review history.
        var due = recall.RatingUtteranceId is Guid rated ? s.Reviews.GetValueOrDefault(VoicePracticeService.Operation("recall-rate", recall.SessionId, rated))?.Result.DueAt : null;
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
