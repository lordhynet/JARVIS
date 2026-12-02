using Jarvis.Orchestrator.Lab;

namespace Jarvis.Tests;

// ADR 0045: the owner's registry actions as pure rules (who may change what is enforced by the caller).
public sealed class SourceRegistryActionsTests
{
    private const SourceOperation All = SourceOperation.Link | SourceOperation.Excerpt | SourceOperation.StoreFull | SourceOperation.DeriveExercise;

    private static readonly TermsCheck Terms = new(new Uri("https://example.org/terms"), new DateOnly(2026, 12, 2), "owner",
        "CC BY 4.0", "Footer notice", All, PrivateUseOnly: false);

    private static SourceEntry Entry(SourceState state = SourceState.Proposed, TermsCheck? terms = null, SourceOperation requested = All) =>
        new("example-docs", "Example docs", new Uri("https://docs.example.org/"), state, requested, terms);

    [Fact]
    public void Adding_starts_proposed_and_refuses_duplicates_malformed_entries_and_a_full_registry()
    {
        var added = SourceRegistryActions.Add(Entry(SourceState.Approved, Terms), []);
        Assert.Equal(SourceState.Proposed, added.Result!.State);                          // never added approved
        Assert.False(SourceRegistryActions.Add(Entry(), [Entry()]).Allowed);              // same key
        Assert.False(SourceRegistryActions.Add(Entry() with { Key = "other", Root = new Uri("https://DOCS.example.org/") }, [Entry()]).Allowed);   // same root, other case
        Assert.False(SourceRegistryActions.Add(Entry() with { Key = "Bad Key" }, []).Allowed);
        Assert.False(SourceRegistryActions.Add(Entry() with { Root = new Uri("http://docs.example.org/") }, []).Allowed);
        var full = Enumerable.Range(0, SourceRegistryActions.MaximumSources)
            .Select(i => Entry() with { Key = $"s{i}", Root = new Uri($"https://s{i}.example.org/") }).ToList();
        Assert.False(SourceRegistryActions.Add(Entry(), full).Allowed);
        Assert.True(SourceRegistryActions.Add(Entry(), full.Take(SourceRegistryActions.MaximumSources - 1).ToList()).Allowed);
    }

    [Fact]
    public void Approval_needs_terms_a_fetchable_request_and_no_never_fetch_mark()
    {
        Assert.Equal(SourceState.Approved, SourceRegistryActions.Approve(Entry(terms: Terms)).Result!.State);
        Assert.Equal("Record a terms check before approving.", SourceRegistryActions.Approve(Entry()).Refusal);   // no terms check: the owner is told why
        Assert.False(SourceRegistryActions.Approve(Entry(terms: Terms) with { NeverFetch = true }).Allowed);
        Assert.False(SourceRegistryActions.Approve(Entry(terms: Terms, requested: SourceOperation.Link)).Allowed);      // link only
        Assert.False(SourceRegistryActions.Approve(Entry(terms: Terms with { Allowed = SourceOperation.Link })).Allowed);   // terms allow only links
        Assert.False(SourceRegistryActions.Approve(Entry(terms: Terms with { Evidence = "" })).Allowed);      // incomplete terms
        Assert.False(SourceRegistryActions.Approve(Entry(SourceState.Approved, Terms)).Allowed);              // already approved
        Assert.Equal(SourceState.Approved, SourceRegistryActions.Approve(Entry(SourceState.Paused, Terms)).Result!.State);
        // ACT1: an excluded source is restored to proposed before it can be approved.
        var excluded = Entry(SourceState.Excluded, Terms);
        Assert.Equal("Restore an excluded source to proposed before approving.", SourceRegistryActions.Approve(excluded).Refusal);
        var restored = SourceRegistryActions.RestoreToProposed(excluded).Result!;
        Assert.Equal(SourceState.Approved, SourceRegistryActions.Approve(restored).Result!.State);
    }

    // ACT2: unknown operation bits are refused, and an unchanged request writes nothing.
    [Fact]
    public void Unknown_operations_and_no_op_requests_are_refused()
    {
        var unknown = SourceOperation.Link | (SourceOperation)16;
        Assert.False(SourceRegistryActions.Add(Entry() with { Requested = unknown }, []).Allowed);
        Assert.False(SourceRegistryActions.SetRequested(Entry(SourceState.Approved, Terms), unknown).Allowed);
        Assert.Equal("Nothing would change.", SourceRegistryActions.SetRequested(Entry(SourceState.Approved, Terms), All).Refusal);
        Assert.Equal("Nothing would change.",                                                        // Link is implied, so this is the same request
            SourceRegistryActions.SetRequested(Entry(requested: SourceOperation.Link | SourceOperation.Excerpt), SourceOperation.Excerpt).Refusal);
    }

    [Fact]
    public void Only_a_material_terms_change_sends_an_approved_source_back_to_proposed()
    {
        var approved = Entry(SourceState.Approved, Terms);
        // Same terms rechecked, at a new address, by someone else, later: still approved.
        var recheck = Terms with { TermsUrl = new Uri("https://example.org/legal"), Reviewer = "owner again", Evidence = "New footer", CheckedOn = new DateOnly(2027, 1, 1), Licence = "  cc by 4.0 " };
        Assert.Equal(SourceState.Approved, SourceRegistryActions.RecordTerms(approved, recheck, 1).Result!.State);
        // Material: licence, allowed operations (narrower or wider) or the private-use flag.
        foreach (var changed in new[]
                 {
                     Terms with { Licence = "CC BY-NC 4.0" }, Terms with { Allowed = SourceOperation.Link | SourceOperation.Excerpt },
                     Terms with { PrivateUseOnly = true },
                 })
            Assert.Equal(SourceState.Proposed, SourceRegistryActions.RecordTerms(approved, changed, 1).Result!.State);
        // A proposed or paused source keeps its state; the new terms are stored either way.
        var paused = SourceRegistryActions.RecordTerms(Entry(SourceState.Paused, Terms), Terms with { Licence = "CC0" }, 1).Result!;
        Assert.Equal(SourceState.Paused, paused.State);
        Assert.Equal("CC0", paused.Terms!.Licence);
        // An incomplete terms check, an excluded source or a full history writes nothing.
        Assert.False(SourceRegistryActions.RecordTerms(approved, Terms with { Reviewer = "" }, 1).Allowed);
        Assert.False(SourceRegistryActions.RecordTerms(approved, Terms with { TermsUrl = new Uri("http://example.org/terms") }, 1).Allowed);
        Assert.False(SourceRegistryActions.RecordTerms(Entry(SourceState.Excluded, Terms), Terms, 1).Allowed);
        Assert.False(SourceRegistryActions.RecordTerms(approved, Terms, SourceRegistryActions.MaximumTermsChecks).Allowed);
        Assert.True(SourceRegistryActions.IsMaterial(null, Terms));                    // a first terms check is always material
    }

    [Fact]
    public void Widening_the_request_needs_approval_again_but_narrowing_does_not()
    {
        var approved = Entry(SourceState.Approved, Terms, SourceOperation.Link | SourceOperation.Excerpt);
        var narrowed = SourceRegistryActions.SetRequested(approved, SourceOperation.None).Result!;
        Assert.Equal(SourceState.Approved, narrowed.State);
        Assert.Equal(SourceOperation.Link, narrowed.Requested);                          // linking is always kept
        Assert.Equal(SourceState.Proposed, SourceRegistryActions.SetRequested(approved, All).Result!.State);
        Assert.Equal(SourceState.Paused, SourceRegistryActions.SetRequested(Entry(SourceState.Paused, Terms, SourceOperation.Link), All).Result!.State);
        Assert.False(SourceRegistryActions.SetRequested(Entry(SourceState.Excluded), All).Allowed);
    }

    [Fact]
    public void Never_fetch_can_be_set_but_not_cleared_and_state_changes_follow_the_table()
    {
        var linkOnly = SourceRegistryActions.SetNeverFetch(Entry(SourceState.Approved, Terms)).Result!;
        Assert.True(linkOnly.NeverFetch);
        Assert.False(SourceRegistryPolicy.MayFetch(linkOnly));                           // link-only at once, even while approved
        Assert.False(SourceRegistryActions.SetNeverFetch(linkOnly).Allowed);

        Assert.Equal(SourceState.Paused, SourceRegistryActions.Pause(Entry(SourceState.Approved)).Result!.State);
        Assert.Equal(SourceState.Paused, SourceRegistryActions.Pause(Entry()).Result!.State);
        Assert.False(SourceRegistryActions.Pause(Entry(SourceState.Excluded)).Allowed);
        Assert.False(SourceRegistryActions.Pause(Entry(SourceState.Paused)).Allowed);
        foreach (var state in new[] { SourceState.Proposed, SourceState.Approved, SourceState.Paused })
            Assert.Equal(SourceState.Excluded, SourceRegistryActions.Exclude(Entry(state)).Result!.State);
        Assert.False(SourceRegistryActions.Exclude(Entry(SourceState.Excluded)).Allowed);
        foreach (var state in new[] { SourceState.Approved, SourceState.Paused, SourceState.Excluded })
            Assert.Equal(SourceState.Proposed, SourceRegistryActions.RestoreToProposed(Entry(state)).Result!.State);
        Assert.False(SourceRegistryActions.RestoreToProposed(Entry()).Allowed);
    }

    [Fact]
    public void Pause_and_exclude_stay_available_at_the_change_cap_and_roots_compare_case_insensitively()
    {
        Assert.True(SourceRegistryActions.AllowedAtChangeCap(nameof(SourceRegistryActions.Pause)));
        Assert.True(SourceRegistryActions.AllowedAtChangeCap(nameof(SourceRegistryActions.Exclude)));
        foreach (var other in new[] { nameof(SourceRegistryActions.Approve), nameof(SourceRegistryActions.RecordTerms), nameof(SourceRegistryActions.SetRequested),
                     nameof(SourceRegistryActions.RestoreToProposed), nameof(SourceRegistryActions.SetNeverFetch) })
            Assert.False(SourceRegistryActions.AllowedAtChangeCap(other));
        Assert.Equal(SourceRegistryActions.NormalizedRoot(new Uri("https://SRE.google/Sre-Book/")),
            SourceRegistryActions.NormalizedRoot(new Uri("https://sre.google/sre-book/")));
    }
}
