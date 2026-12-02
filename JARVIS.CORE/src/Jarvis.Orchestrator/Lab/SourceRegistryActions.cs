namespace Jarvis.Orchestrator.Lab;

/// <summary>The result of an owner action on the registry: the entry to store, or why nothing is written.</summary>
public sealed record SourceDecision(SourceEntry? Result, string? Refusal)
{
    public bool Allowed => Result is not null;
    public static SourceDecision Refuse(string why) => new(null, why);
    public static SourceDecision To(SourceEntry entry) => new(entry, null);
}

/// <summary>
/// ADR 0045: the owner's registry actions as pure rules. Storage, authentication (owner only, scope from the principal), the
/// revision fence, the privacy epoch and the audit rows are the caller's; this decides only what each action may change.
/// <list type="bullet">
/// <item>New sources start <see cref="SourceState.Proposed"/>; nothing here ever approves on its own.</item>
/// <item>Approval needs a well-formed entry, a recorded terms check, no never-fetch mark, and an entry that would then be cleared
/// to fetch.</item>
/// <item>A new terms check sends an approved source back to proposed only on a material change (licence, allowed operations or
/// private-use flag): the owner's decision of 2 December 2026.</item>
/// <item>Widening the requested operations needs approval again; narrowing doesn't. Never-fetch can be set, never cleared. Keys
/// and roots never change.</item>
/// </list>
/// </summary>
public static class SourceRegistryActions
{
    public const int MaximumSources = 500;
    public const int MaximumTermsChecks = 200;
    public const int MaximumChanges = 2_000;

    /// <summary>ACT2: every defined operation; any other bit is refused rather than stored.</summary>
    public const SourceOperation KnownOperations =
        SourceOperation.Link | SourceOperation.Excerpt | SourceOperation.StoreFull | SourceOperation.DeriveExercise;

    /// <summary>The root as compared for uniqueness: the same case-insensitive comparison as <see cref="SourceRegistryPolicy.Problems(IReadOnlyCollection{SourceEntry})"/>.</summary>
    public static string NormalizedRoot(Uri root) => root.IsAbsoluteUri ? root.AbsoluteUri.ToLowerInvariant() : root.OriginalString.ToLowerInvariant();

    public static SourceDecision Add(SourceEntry candidate, IReadOnlyCollection<SourceEntry> existing)
    {
        var entry = candidate with { State = SourceState.Proposed };
        if (SourceRegistryPolicy.Problems(entry) is { Count: > 0 } problems) return SourceDecision.Refuse(problems[0]);
        if ((entry.Requested & ~KnownOperations) != SourceOperation.None) return SourceDecision.Refuse("That isn't a known operation.");
        if (existing.Count >= MaximumSources) return SourceDecision.Refuse("The registry is full.");
        if (existing.Any(e => string.Equals(e.Key, entry.Key, StringComparison.Ordinal))) return SourceDecision.Refuse("That key is already used.");
        if (existing.Any(e => NormalizedRoot(e.Root) == NormalizedRoot(entry.Root))) return SourceDecision.Refuse("Another source already has that root.");
        return SourceDecision.To(entry);
    }

    /// <summary>Whether a new terms check changes something that needs the owner's approval again.</summary>
    public static bool IsMaterial(TermsCheck? current, TermsCheck next) =>
        current is null
        || !string.Equals(current.Licence.Trim(), next.Licence.Trim(), StringComparison.OrdinalIgnoreCase)
        || current.Allowed != next.Allowed
        || current.PrivateUseOnly != next.PrivateUseOnly;

    public static SourceDecision RecordTerms(SourceEntry entry, TermsCheck terms, int termsChecksSoFar)
    {
        if (entry.State == SourceState.Excluded) return SourceDecision.Refuse("An excluded source can't take a terms check.");
        if (termsChecksSoFar >= MaximumTermsChecks) return SourceDecision.Refuse("This source has too many terms checks.");
        var next = entry with { Terms = terms };
        if (SourceRegistryPolicy.Problems(next) is { Count: > 0 } problems) return SourceDecision.Refuse(problems[0]);
        var state = entry.State == SourceState.Approved && IsMaterial(entry.Terms, terms) ? SourceState.Proposed : entry.State;
        return SourceDecision.To(next with { State = state });
    }

    public static SourceDecision Approve(SourceEntry entry)
    {
        if (entry.State == SourceState.Approved) return SourceDecision.Refuse("It's already approved.");
        // ACT1: an exclusion is undone only by restoring to proposed, never by approving straight away.
        if (entry.State == SourceState.Excluded) return SourceDecision.Refuse("Restore an excluded source to proposed before approving.");
        if (SourceRegistryPolicy.Problems(entry) is { Count: > 0 } problems) return SourceDecision.Refuse(problems[0]);
        if (entry.Terms is null) return SourceDecision.Refuse("Record a terms check before approving.");
        if (entry.NeverFetch) return SourceDecision.Refuse("This source is link-only and can't be approved for more.");
        var approved = entry with { State = SourceState.Approved };
        if (!SourceRegistryPolicy.MayFetch(approved)) return SourceDecision.Refuse("Its terms don't allow anything it asks for beyond linking.");
        return SourceDecision.To(approved);
    }

    /// <summary>Changes the requested operations. Linking is always kept. Widening returns an approved source to proposed.</summary>
    public static SourceDecision SetRequested(SourceEntry entry, SourceOperation requested)
    {
        if (entry.State == SourceState.Excluded) return SourceDecision.Refuse("An excluded source can't be changed.");
        if ((requested & ~KnownOperations) != SourceOperation.None) return SourceDecision.Refuse("That isn't a known operation.");
        requested |= SourceOperation.Link;
        // ACT2: an unchanged request writes nothing (no new revision or audit row).
        if (requested == entry.Requested) return SourceDecision.Refuse("Nothing would change.");
        var widened = (requested & ~entry.Requested) != SourceOperation.None;
        var state = widened && entry.State == SourceState.Approved ? SourceState.Proposed : entry.State;
        return SourceDecision.To(entry with { Requested = requested, State = state });
    }

    /// <summary>Marks the source link-only for good. There is no action that clears it.</summary>
    public static SourceDecision SetNeverFetch(SourceEntry entry) =>
        entry.NeverFetch ? SourceDecision.Refuse("It's already link-only.") : SourceDecision.To(entry with { NeverFetch = true });

    public static SourceDecision Pause(SourceEntry entry) =>
        entry.State is SourceState.Proposed or SourceState.Approved
            ? SourceDecision.To(entry with { State = SourceState.Paused })
            : SourceDecision.Refuse("Only a proposed or approved source can be paused.");

    public static SourceDecision Exclude(SourceEntry entry) =>
        entry.State == SourceState.Excluded ? SourceDecision.Refuse("It's already excluded.") : SourceDecision.To(entry with { State = SourceState.Excluded });

    /// <summary>Back to proposed from paused, excluded or approved; approval is then needed again.</summary>
    public static SourceDecision RestoreToProposed(SourceEntry entry) =>
        entry.State == SourceState.Proposed ? SourceDecision.Refuse("It's already proposed.") : SourceDecision.To(entry with { State = SourceState.Proposed });

    /// <summary>
    /// Whether an action may run when the source's change history is full. Pausing and excluding always may, so the owner can
    /// always stop a source (the reviewer's note on ADR 0045); everything else is refused at the cap.
    /// </summary>
    public static bool AllowedAtChangeCap(string action) => action is nameof(Pause) or nameof(Exclude);
}
