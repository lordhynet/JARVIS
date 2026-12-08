using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Coaching;

/// <summary>
/// ADR 0057 §1a: a saved CV claim's identity and the owner's marks on it. A claim is identified by its story and the SHA-256 of its text
/// with whitespace trimmed and collapsed: a reorder changes nothing, an edit is a new claim, and identical claims in one story are one.
/// Marks are checked against the story's current claims before they are written, and are retired in the same transaction as the story
/// edit or deletion that removes their claim.
/// </summary>
public static partial class CvClaims
{
    public const string Defended = "defended", NeedsWork = "needs-work";
    public const int MaxStatuses = 5_000;

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    public static string Hash(string claim) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Spaces().Replace(claim.Trim(), " "))));
    public static string Key(Guid storyId, string hash) => storyId.ToString("N") + ":" + hash;
    public static IReadOnlySet<string> Hashes(Story story) => (story.Content.CvClaims ?? []).Select(Hash).ToHashSet(StringComparer.Ordinal);

    /// <summary>The story's current claims (identical ones once), each with its mark and practice card, if any.</summary>
    public static IReadOnlyList<CvClaimView> Views(RuntimeState state, Guid storyId)
    {
        Guard.Require(state.Stories.TryGetValue(storyId, out var story), 404, "There's no story with that id.");
        return (story!.Content.CvClaims ?? []).Select(text => (Text: text, Hash: Hash(text))).DistinctBy(x => x.Hash).Select(x =>
        {
            var status = state.CvClaimStatuses.GetValueOrDefault(Key(storyId, x.Hash));
            var card = state.Learning.Values.FirstOrDefault(c => c.CvClaimStoryId == storyId && c.CvClaimHash == x.Hash);
            return new CvClaimView(x.Hash, x.Text, status?.Mark, status?.MarkedAt, card?.Id, status?.Revision ?? 0);
        }).ToArray();
    }

    /// <summary>A claim hash from a route: 64 lowercase hexadecimal characters.</summary>
    public static string RequireHash(string hash)
    {
        Guard.Require(hash is { Length: 64 } && hash.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')), 400, "That isn't a claim id.");
        return hash;
    }

    /// <summary>Marks a claim. The story must be at the expected version and still hold the claim; a replay of the same request returns its mark.</summary>
    public static CvClaimStatus Mark(RuntimeState state, Guid storyId, string claimHash, MarkCvClaimRequest request, DateTimeOffset now)
    {
        Guard.Require(request.RequestId != Guid.Empty && request.Mark is Defended or NeedsWork, 400, "A request id and a mark (defended or needs-work) are required.");
        var key = Key(storyId, claimHash);
        var current = state.CvClaimStatuses.GetValueOrDefault(key);
        // A replay of the latest request returns it; any other request must expect the current mark revision (E215-3), so a delayed older
        // request, or an old request id reused with different input, is refused instead of overwriting a newer mark.
        if (current is not null && current.RequestId == request.RequestId)
        {
            Guard.Require(current.Mark == request.Mark && current.StoryVersion == request.ExpectedStoryVersion && current.Revision - 1 == request.ExpectedMarkRevision,
                409, "That request was used for a different mark.");
            return current;
        }
        Guard.Require(request.ExpectedMarkRevision == (current?.Revision ?? 0), 409, "The claim's mark changed. Reload it and try again.");
        Guard.Require(state.Stories.TryGetValue(storyId, out var story), 404, "There's no story with that id.");
        Guard.Require(story!.Version == request.ExpectedStoryVersion, 409, "The story changed. Reload it and try again.");
        Guard.Require(Hashes(story).Contains(claimHash), 409, "That claim is no longer in the story.");
        Guard.Require(state.CvClaimStatuses.ContainsKey(key) || state.CvClaimStatuses.Count < MaxStatuses, 409, "Too many claim marks are stored.");
        var status = new CvClaimStatus(storyId, claimHash, request.Mark, now, story.Version, request.RequestId, (current?.Revision ?? 0) + 1);
        state.CvClaimStatuses[key] = status;
        return status;
    }

    /// <summary>
    /// Makes one practice card from a claim marked needs work: its prompt is the claim and its challenge ladder, and it carries the claim's
    /// identity so it is retired with the claim. One card per claim. E215-1: the request is bound through the existing learning creation
    /// receipt (story, claim and expected story version, in this data epoch), written with the card; a replay must match it, and once the
    /// card is retired the receipt is retired too, so an old request can never recreate or rebind a card.
    /// </summary>
    public static LearningItem NeedsWorkCard(RuntimeState state, Guid storyId, string claimHash, CvClaimCardRequest request, DateTimeOffset now)
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request id is required.");
        var epoch = PrivacyContext.Epoch ?? 0;
        var fingerprint = CardFingerprint(storyId, claimHash, request.ExpectedStoryVersion);
        if (state.CreationReceipts.GetValueOrDefault(request.RequestId) is { } previous)
        {
            previous.Validate();
            Guard.Require(previous.Epoch == epoch, 409, "Creation request belongs to another data generation.");
            Guard.Require(previous.Status != LearningCreationReceipt.Retired, 410, "Creation request has been retired.", "learning_creation_retired");
            Guard.Require(previous.Fingerprint == fingerprint, 409, "That request was used for a different card.");
            return state.Learning.GetValueOrDefault(previous.Result!.Id) ?? previous.Result!;
        }
        Guard.Require(state.Stories.TryGetValue(storyId, out var story), 404, "There's no story with that id.");
        Guard.Require(story!.Version == request.ExpectedStoryVersion, 409, "The story changed. Reload it and try again.");
        var claim = (story.Content.CvClaims ?? []).FirstOrDefault(c => Hash(c) == claimHash);
        Guard.Require(claim is not null, 409, "That claim is no longer in the story.");
        Guard.Require(state.CvClaimStatuses.GetValueOrDefault(Key(storyId, claimHash))?.Mark == NeedsWork, 409, "Mark the claim as needs work first.");
        Guard.Require(!state.Learning.Values.Any(c => c.CvClaimStoryId == storyId && c.CvClaimHash == claimHash), 409, "That claim already has a practice card.");
        var ladder = string.Join('\n', CvAttackLadder.For(claim!).Select(c => "- " + c.Question));
        var card = new LearningItem(Guid.NewGuid(), LearningDomain.InterviewStory, $"Defend this claim: \"{claim}\"\n{ladder}",
            "Answer each challenge with what you did, the decision, the numbers and how it failed safely.", 1, 5, now, now,
            CvClaimStoryId: storyId, CvClaimHash: claimHash);
        state.Learning[card.Id] = card;
        state.CreationReceipts[request.RequestId] = new LearningCreationReceipt(request.RequestId, epoch, LearningCreationReceipt.Created,
            LearningCreationReceipt.CurrentFingerprintVersion, fingerprint, card, null);
        return card;
    }

    // The card request's input: the claim's identity and the story version it was made against.
    private static string CardFingerprint(Guid storyId, string claimHash, int expectedStoryVersion) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"cv-claim-card:1:{storyId:N}:{claimHash}:{expectedStoryVersion}")));

    /// <summary>
    /// Removes the marks and practice cards of claims the story no longer holds (all of them when the story is gone), with each card's
    /// derived records. Called inside the story change.
    /// </summary>
    public static void Retire(RuntimeState state, Guid storyId, DateTimeOffset at)
    {
        var kept = state.Stories.TryGetValue(storyId, out var story) ? Hashes(story) : new HashSet<string>();
        var retired = state.CvClaimStatuses.Where(p => p.Value.StoryId == storyId && !kept.Contains(p.Value.ClaimHash)).ToArray();
        foreach (var (key, _) in retired) state.CvClaimStatuses.Remove(key);
        // ADR 0077 R3: a draft that used a retired claim's text is purged, not just hidden.
        if (retired.Length > 0) Workflows.AgentRuntime.InvalidateSource(state, Career.CareerMaterial.RefKind, storyId);
        var cards = state.Learning.Values.Where(c => c.CvClaimStoryId == storyId && !kept.Contains(c.CvClaimHash!)).Select(c => c.Id).ToHashSet();
        if (cards.Count > 0) LearningCardRemoval.Remove(state, cards, at);
        // Its CV Attack answers too: the coaching purge (answers, assessments and reasoning). Other claims' answers stay.
        foreach (var attempt in state.CoachingAttempts.Values.Where(a => a.DeletedAt is null && a.StoryId == storyId && a.CvClaimHash is { } hash && !kept.Contains(hash)).ToArray())
            CoachingService.Purge(state, attempt, at);
    }
}
