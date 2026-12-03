using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Ingestion;

/// <summary>What publishing returns: the lesson as it now stands and the practice card made from it.</summary>
public sealed record LabPublishResult(LabDerivedItemRecord Item, LearningItem Card);

/// <summary>
/// ADR 0049 §3: the owner puts an accepted lesson's question into practice as one recall card in the existing card store, in one
/// Core transaction with the lesson's change. Owner only, no step-up (it spends nothing), fenced by the data epoch. Nothing here
/// calls a model.
/// <list type="number">
/// <item>Replay: the same request id returns the same card while it is published; after removal it is refused (410), never re-created.</item>
/// <item>The lesson is Accepted at the expected revision; the source is still approved for lessons, the version still stored under the
/// current terms (the ADR 0048 eligibility); the source has a practice topic (owner answer 2).</item>
/// <item>No other published card has the same normalised prompt; at most <see cref="LabPracticeLimits.PublishedPerOwner"/> are published.</item>
/// <item>The card is made by <see cref="LearningService.ApplyCreate"/> with the publish request id, then given its provenance.</item>
/// </list>
/// </summary>
public sealed class LabPracticeService(ICoreTransaction transaction, TimeProvider clock)
{
    public const string OwnerScope = LabNotebookService.OwnerScope;

    public Task<LabPublishResult> PublishAsync(LabActor actor, Guid itemId, Guid requestId, int expectedRevision, CancellationToken ct = default)
    {
        Guard.Require(actor.Owner, 403, "Only the owner can put a lesson into practice.");
        Guard.Require(requestId != Guid.Empty, 400, "A request ID is required.");
        return transaction.ExecuteAsync(async writes =>
        {
            // Replay first, so a retried request gets its outcome whatever has changed since.
            if (await writes.FindLabItemByPublishRequestAsync(OwnerScope, requestId) is { } earlier)
            {
                Guard.Require(earlier.Id == itemId, 409, "That request was used for another lesson.");
                Guard.Require(earlier.Status == LabDerivedItemStatus.Published && earlier.CardId is { } cardId &&
                    writes.Runtime.Learning.TryGetValue(cardId, out _), 410, "That lesson has been taken out of practice.");
                return new LabPublishResult(earlier, writes.Runtime.Learning[earlier.CardId!.Value]);
            }

            var item = await writes.ReadLabDerivedItemAsync(OwnerScope, itemId);
            Guard.Require(item is not null, 404, "There's no lesson with that ID.");
            Guard.Require(item!.Status != LabDerivedItemStatus.Published, 409, "That lesson is already in practice.");
            Guard.Require(item.Status == LabDerivedItemStatus.Accepted, 409, "Only an accepted lesson can be put into practice.");
            Guard.Require(item.Revision == expectedRevision, 409, "That lesson changed. Reload it.");

            var source = (await writes.ListLabSourcesAsync(OwnerScope)).SingleOrDefault(x => x.Key == item.SourceKey);
            Guard.Require(source is not null, 409, "That lesson's source no longer exists.");
            var terms = await writes.ReadCurrentLabSourceTermsAsync(OwnerScope, item.SourceKey);
            var entry = LabSourceService.EntryOf(source!, terms);
            Guard.Require(entry.State == SourceState.Approved && terms is not null &&
                (SourceRegistryPolicy.Permitted(entry) & SourceOperation.DeriveExercise) != 0, 409, "That lesson's source isn't approved for lessons.");
            var version = await writes.ReadLabSourceVersionTextAsync(OwnerScope, item.SourceKey, item.VersionSequence);
            Guard.Require(version is { Status: LabSourceVersionStatus.Stored } && version.TermsSequence == terms!.Sequence && item.TermsSequence == terms.Sequence,
                409, "That lesson's page isn't stored under the current terms.");
            Guard.Require(source!.PracticeDomain is not null, 409, "Set this source's practice topic first.");

            var question = Question(item);
            var hash = PromptHash(question.Prompt);
            Guard.Require(!await writes.PublishedLabPromptExistsAsync(OwnerScope, hash), 409, "That question is already in practice.");
            Guard.Require(await writes.CountPublishedLabItemsAsync(OwnerScope) < LabPracticeLimits.PublishedPerOwner, 409,
                $"There are already {LabPracticeLimits.PublishedPerOwner} lessons in practice. Take one out first.");

            // LPUB-L1: a request id already used to create any card is refused, so an ordinary card is never replayed and relabelled.
            Guard.Require(!writes.Runtime.CreationReceipts.ContainsKey(requestId), 409, "That request ID was already used.");
            var request = new CreateLearningRequest(source.PracticeDomain!.Value, question.Prompt, Answer(question), requestId);
            var created = LearningService.ApplyCreate(writes.Runtime, request, clock, LearningService.CreationEpoch(request));
            var card = created with { LabProvenance = new LabProvenance(item.Id, source.Name, item.Attribution, item.Licence, item.PrivateUseOnly) };
            writes.Runtime.Learning[card.Id] = card;
            // The receipt holds a copy of the card; it carries the same provenance so removal finds every copy through it.
            if (writes.Runtime.CreationReceipts.TryGetValue(requestId, out var receipt)) writes.Runtime.CreationReceipts[requestId] = receipt with { Result = card };

            var published = item with
            {
                Status = LabDerivedItemStatus.Published, Revision = item.Revision + 1, CardId = card.Id, PublishRequestId = requestId,
                PublishedDomain = source.PracticeDomain, PromptHash = hash, PublishedAt = clock.GetUtcNow(),
            };
            await writes.SaveLabDerivedItemAsync(published);
            return new LabPublishResult(published, card);
        }, ct);
    }

    /// <summary>
    /// ADR 0049 §2 and §6: the owner takes a lesson out of practice. Published only, at the expected revision. Every copy of its card
    /// is removed in the same transaction (owner answer 3: its review history too), and it can't be published again.
    /// </summary>
    public Task<LabDerivedItemRecord> RetireAsync(LabActor actor, Guid itemId, int expectedRevision, CancellationToken ct = default)
    {
        Guard.Require(actor.Owner, 403, "Only the owner can take a lesson out of practice.");
        return transaction.ExecuteAsync(async writes =>
        {
            var item = await writes.ReadLabDerivedItemAsync(OwnerScope, itemId);
            Guard.Require(item is not null, 404, "There's no lesson with that ID.");
            Guard.Require(item!.Status == LabDerivedItemStatus.Published, 409, "That lesson isn't in practice.");
            Guard.Require(item.Revision == expectedRevision, 409, "That lesson changed. Reload it.");
            LabPracticeRemoval.RemoveCards(writes.Runtime, new HashSet<Guid> { item.Id }, clock.GetUtcNow());
            var retired = item with { Status = LabDerivedItemStatus.Retired, Revision = item.Revision + 1, PromptHash = null, RemovedReason = LabPracticeRemoval.OwnerRetired };
            await writes.SaveLabDerivedItemAsync(retired);
            return retired;
        }, ct);
    }

    /// <summary>The SHA-256 (lower-case hex) of the prompt normalised as the originality check tokenises it.</summary>
    public static string PromptHash(string prompt) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(' ', LabDerivationChecks.Tokens(prompt))))).ToLowerInvariant();

    /// <summary>The card's answer: the reference outline, then the two follow-ups.</summary>
    public static string Answer(LabDerivedQuestion question) =>
        question.ReferenceOutline + "\n\nFollow-ups:\n" + string.Join('\n', question.FollowUps.Select(f => "- " + f));

    private static LabDerivedQuestion Question(LabDerivedItemRecord item)
    {
        Guard.Require(item.Content is { Length: > 0 }, 409, "That lesson has no content.");
        var answer = JsonSerializer.Deserialize<LabDerivedAnswer>(item.Content!);
        Guard.Require(answer?.Question is { Prompt.Length: > 0 }, 409, "That lesson has no question.");
        return answer!.Question!;
    }
}
