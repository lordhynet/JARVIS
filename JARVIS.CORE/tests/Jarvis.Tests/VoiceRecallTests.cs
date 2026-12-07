using System.Text.Json;
using System.Text;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

public sealed class VoiceRecallTests
{
    private static async Task<(Guid Session, Guid Card)> Setup(IServiceProvider services)
    {
        var session = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await services.GetRequiredService<ISessionStore>().AddAsync(new(session, ActivityType.General, "Recall fixture", SessionStatus.Active, null, null, now, now, []));
        await VoiceToolFixture.OpenAsync(services, session);
        var card = await services.GetRequiredService<LearningService>().CreateAsync(new(LearningDomain.French, "Say hello in French", "Bonjour"), default);
        return (session, card.Id);
    }
    private static async Task<Guid> Say(IServiceProvider services, Guid session, string text)
    {
        var id = Guid.NewGuid(); await services.GetRequiredService<ISessionStore>().UpdateAsync(session,
            s => s with { Messages = [..s.Messages ?? [], new(id, "user", text, DateTimeOffset.UtcNow)] }); return id;
    }
    [Fact]
    public async Task Recall_requires_attempt_then_separate_explicit_rating_and_schedules_once()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, card) = await Setup(services); var recall = services.GetRequiredService<VoiceRecallService>();
        var start = await Say(services, session, "Review my due cards");
        var question = await recall.RunAsync(session, "start", start, "None", default);
        Assert.NotNull(question); Assert.Equal(card, question.CardId); Assert.Null(question.Reference);
        Assert.Equal(question, await recall.RunAsync(session, "start", start, "None", default));
        await Assert.ThrowsAsync<DomainException>(() => recall.RunAsync(session, "reveal", start, "None", default));
        await Assert.ThrowsAsync<DomainException>(() => recall.RunAsync(session, "rate", start, "Good", default));
        var answer = await Say(services, session, "Bonjour");
        var reference = await recall.RunAsync(session, "reveal", answer, "None", default);
        Assert.Equal("Bonjour", reference!.Reference);
        await Assert.ThrowsAsync<DomainException>(() => recall.RunAsync(session, "rate", answer, "Good", default));
        var rating = await Say(services, session, "Good.");
        var done = await recall.RunAsync(session, "rate", rating, "Good", default);
        Assert.Equal("Completed", done!.Status); Assert.Equal("Good", done.Rating); Assert.NotNull(done.NextDueAt);
        Assert.Equal(done, await recall.RunAsync(session, "rate", rating, "Good", default));
        var saved = Assert.Single(await services.GetRequiredService<IRuntimeReader>().ReadAsync(s => s.Reviews.Values.ToArray()));
        Assert.Equal("not_measured", saved.Event.TimingSource); Assert.Equal(TimeSpan.Zero, saved.Event.ResponseTime);
        Assert.Equal(card, saved.Event.LearningItemId); Assert.True(saved.Result.DueAt > DateTimeOffset.UtcNow);
    }
    // ADR 0063 slice 3a: start, current, reveal and stop never touch the whole learning store; cards come from the narrow ports,
    // and private or Lab cards due first are skipped by paging. Rate (slice 3b) still decides under the store lock.
    [Fact]
    public async Task Recall_start_current_reveal_and_stop_read_cards_through_the_ports()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, card) = await Setup(services);
        var store = services.GetRequiredService<IRuntimeStore>();
        var early = DateTimeOffset.UtcNow.AddDays(-30);
        await store.UpdateAsync(s => {
            for (var i = 0; i < 60; i++) {
                var hidden = new LearningItem(Guid.NewGuid(), LearningDomain.Databases, "PRIVATE_PROMPT", "PRIVATE_ANSWER", 1, 5, early.AddMinutes(i), early,
                    InterviewRecordId: i % 2 == 0 ? Guid.NewGuid() : null,
                    LabProvenance: i % 2 == 1 ? new LabProvenance(Guid.NewGuid(), "s", "a", "CC BY 4.0", false) : null);
                s.Learning[hidden.Id] = hidden;
            }
            s.Learning[card] = s.Learning[card] with { DueAt = DateTimeOffset.UtcNow.AddMinutes(-1) }; return true; });
        var guarded = new NoHydrationStore(store);
        var recall = new VoiceRecallService(guarded, services.GetRequiredService<ISessionReader>(), TimeProvider.System);
        var question = await recall.RunAsync(session, "start", await Say(services, session, "Review my cards"), "None", default);
        Assert.Equal(card, question!.CardId); Assert.DoesNotContain("PRIVATE", question.Prompt);
        Assert.Equal(question.RecallId, (await recall.RunAsync(session, "current", Guid.Empty, "None", default))!.RecallId);
        var revealed = await recall.RunAsync(session, "reveal", await Say(services, session, "Bonjour"), "None", default);
        Assert.Equal("Bonjour", revealed!.Reference);
        Assert.Equal("Cancelled", (await recall.RunAsync(session, "stop", await Say(services, session, "Stop"), "None", default))!.Status);
        Assert.True(guarded.Guarded > 0);
    }

    // VRRS-L1: the recall the rating's pre-read named is replaced before the write (stopped, and a new one started on another card);
    // the write sees a different card, writes nothing and reads again, and then refuses for the real reason (the new recall hasn't
    // been revealed), never with a false "card changed".
    [Fact]
    public async Task A_rating_whose_recall_changed_before_the_write_reads_again()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, first) = await Setup(services);
        var store = services.GetRequiredService<IRuntimeStore>();
        var second = await services.GetRequiredService<LearningService>().CreateAsync(new(LearningDomain.French, "Say thank you", "Merci"), default);
        await store.UpdateAsync(s => { s.Learning[first] = s.Learning[first] with { DueAt = DateTimeOffset.UtcNow.AddMinutes(-10) }; return true; });
        var sessionReader = services.GetRequiredService<ISessionReader>(); var other = new VoiceRecallService(store, sessionReader, TimeProvider.System);
        var guarded = new NoHydrationStore(store); var recall = new VoiceRecallService(guarded, sessionReader, TimeProvider.System);
        Assert.Equal(first, (await recall.RunAsync(session, "start", await Say(services, session, "Review"), "None", default))!.CardId);
        await recall.RunAsync(session, "reveal", await Say(services, session, "Bonjour"), "None", default);
        var rating = await Say(services, session, "Good");
        guarded.BeforeFirstCardOperation = async () => {
            await other.RunAsync(session, "stop", rating, "None", default);
            await store.UpdateAsync(s => { s.Learning[first] = s.Learning[first] with { DueAt = DateTimeOffset.UtcNow.AddDays(5) }; return true; });
            Assert.Equal(second.Id, (await other.RunAsync(session, "start", rating, "None", default))!.CardId);
        };
        var error = await Assert.ThrowsAsync<DomainException>(() => recall.RunAsync(session, "rate", rating, "Good", default));
        Assert.Contains("Reveal the reference", error.Message);
        Assert.Equal(2, guarded.CardOperations);
        Assert.Empty(await store.ReadAsync(s => s.Reviews.Values.ToArray()));
    }

    // ADR 0063 slice 3b: rating decides from the one locked card, records the review and the completed recall together, and replays
    // without scheduling twice, all without the decision touching the whole learning store.
    [Fact]
    public async Task Recall_rating_uses_the_one_card_operation_and_replays_once()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, card) = await Setup(services);
        var store = services.GetRequiredService<IRuntimeStore>(); var guarded = new NoHydrationStore(store);
        var recall = new VoiceRecallService(guarded, services.GetRequiredService<ISessionReader>(), TimeProvider.System);
        await recall.RunAsync(session, "start", await Say(services, session, "Review my cards"), "None", default);
        await recall.RunAsync(session, "reveal", await Say(services, session, "Bonjour"), "None", default);
        var rating = await Say(services, session, "Good");
        var done = await recall.RunAsync(session, "rate", rating, "Good", default);
        Assert.Equal("Completed", done!.Status); Assert.Equal("Good", done.Rating); Assert.NotNull(done.NextDueAt);
        var replay = await recall.RunAsync(session, "rate", rating, "Good", default);
        Assert.Equal(done, replay);
        Assert.Equal(2, guarded.CardOperations);
        var reviews = await store.ReadAsync(s => s.Reviews.Values.ToArray());
        var saved = Assert.Single(reviews);
        Assert.Equal(card, saved.Event.LearningItemId); Assert.Equal(done.NextDueAt, saved.Result.DueAt);
        Assert.Equal(saved.Result, await store.ReadAsync(s => s.Learning[card]));
        await Assert.ThrowsAsync<DomainException>(() => recall.RunAsync(session, "rate", rating, "Easy", default));   // same utterance, other rating
    }

    // Forwards to the real store, but any callback that reaches for s.Learning or s.Reviews fails the test. The narrow ports are
    // answered by the real store, as PostgreSQL answers them from rows.
    // VRLP-M1: a concurrent start lands between current's pre-read and its write; current must return that recall, not a false
    // "card changed" refusal.
    [Fact]
    public async Task A_concurrent_start_between_the_pre_read_and_the_write_is_read_again()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, card) = await Setup(services);
        var store = services.GetRequiredService<IRuntimeStore>(); var sessionReader = services.GetRequiredService<ISessionReader>();
        var other = new VoiceRecallService(store, sessionReader, TimeProvider.System);
        var guarded = new NoHydrationStore(store);
        var start = await Say(services, session, "Review my cards");
        guarded.BeforeFirstUpdate = () => other.RunAsync(session, "start", start, "None", default);
        var current = await new VoiceRecallService(guarded, sessionReader, TimeProvider.System).RunAsync(session, "current", Guid.Empty, "None", default);
        Assert.Equal(card, current!.CardId); Assert.Equal("Question", current.Status);
        Assert.True(guarded.Updates >= 2);
    }

    // VRLP-M1: a concurrent stop lands between start's pre-read (which saw an active recall) and its write; start must begin a
    // fresh recall on the due card, not report that nothing is due.
    [Fact]
    public async Task A_concurrent_stop_between_the_pre_read_and_the_write_still_starts()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, card) = await Setup(services);
        var store = services.GetRequiredService<IRuntimeStore>(); var sessionReader = services.GetRequiredService<ISessionReader>();
        var other = new VoiceRecallService(store, sessionReader, TimeProvider.System);
        await other.RunAsync(session, "start", await Say(services, session, "Review"), "None", default);
        var again = await Say(services, session, "Start a review");
        var guarded = new NoHydrationStore(store);
        guarded.BeforeFirstUpdate = () => other.RunAsync(session, "stop", again, "None", default);
        var started = await new VoiceRecallService(guarded, sessionReader, TimeProvider.System).RunAsync(session, "start", again, "None", default);
        Assert.NotNull(started); Assert.Equal(card, started!.CardId); Assert.Equal("Question", started.Status);
    }

    private sealed class NoHydrationStore(IRuntimeStore inner) : IRuntimeStore
    {
        public int Guarded { get; private set; }
        public int Updates { get; private set; }
        public Func<Task>? BeforeFirstUpdate { get; set; }
        private Func<RuntimeState, T> Guard<T>(Func<RuntimeState, T> f) => s => {
            Guarded++; s.DeferLearningProperties(() => throw new InvalidOperationException("hydration not allowed in this path"));
            // The in-memory store serialises the state after the callback; lift the guard (a no-op loader) once the callback is done.
            var result = f(s); s.DeferLearningProperties(() => { }); return result; };
        public Task<T> ReadAsync<T>(Func<RuntimeState, T> read, CancellationToken ct = default) => inner.ReadAsync(Guard(read), ct);
        public async Task<T> UpdateAsync<T>(Func<RuntimeState, T> update, CancellationToken ct = default)
        {
            Updates++;
            if (BeforeFirstUpdate is { } hook) { BeforeFirstUpdate = null; await hook(); }
            return await inner.UpdateAsync(Guard(update), ct);
        }
        public Task<LearningDuePage> ReadDueLearningPageAsync(DateTimeOffset cutoff, int size = 50, LearningDueCursor? after = null, CancellationToken ct = default) =>
            inner.ReadDueLearningPageAsync(cutoff, size, after, ct);
        public Task<IReadOnlyList<LearningItem>> ReadLearningItemsByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
            inner.ReadLearningItemsByIdsAsync(ids, ct);
        // The one-card operation: the inner store supplies the card's rows (as PostgreSQL does from rows); the service's own decision
        // runs guarded, so it may use only the unit, never s.Learning or s.Reviews.
        public int CardOperations { get; private set; }
        public Func<Task>? BeforeFirstCardOperation { get; set; }
        public async Task<T> UpdateWithLearningCardAsync<T>(Guid cardId, Guid reviewRequestId, Func<RuntimeState, LearningCardUnit, T> update, CancellationToken ct = default)
        {
            CardOperations++;
            if (BeforeFirstCardOperation is { } hook) { BeforeFirstCardOperation = null; await hook(); }
            return await inner.UpdateWithLearningCardAsync(cardId, reviewRequestId, update, ct);
        }
    }

    [Theory]
    [InlineData("I don't think that was good", "Good")]
    [InlineData("Good or hard?", "Good")]
    [InlineData("Hard", "Easy")]
    public async Task Recall_does_not_infer_or_override_a_users_rating(string spoken, string proposed)
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, _) = await Setup(services); var recall = services.GetRequiredService<VoiceRecallService>();
        await recall.RunAsync(session, "start", await Say(services, session, "Review"), "None", default);
        await recall.RunAsync(session, "reveal", await Say(services, session, "Bonjour"), "None", default);
        var rating = await Say(services, session, spoken);
        await Assert.ThrowsAsync<DomainException>(() => recall.RunAsync(session, "rate", rating, proposed, default));
        Assert.Empty(await services.GetRequiredService<IRuntimeReader>().ReadAsync(s => s.Reviews));
    }
    [Fact]
    public async Task Card_changed_elsewhere_blocks_stale_reveal_and_stop_does_not_reschedule()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, card) = await Setup(services); var recall = services.GetRequiredService<VoiceRecallService>();
        await recall.RunAsync(session, "start", await Say(services, session, "Review"), "None", default);
        var learning = services.GetRequiredService<LearningService>();
        await learning.ReviewAsync(card, new(Guid.NewGuid(), ReviewRating.Hard, 12), default);
        var source = await Say(services, session, "Bonjour");
        await Assert.ThrowsAsync<DomainException>(() => recall.RunAsync(session, "reveal", source, "None", default));
        Assert.Equal("Cancelled", (await recall.RunAsync(session, "stop", source, "None", default))!.Status);
        Assert.Null(await recall.RunAsync(session, "current", Guid.Empty, "None", default));
        Assert.Single(await services.GetRequiredService<IRuntimeReader>().ReadAsync(s => s.Reviews.Values.ToArray()));
    }
    [Fact]
    public async Task Recall_tool_is_window_scoped_and_reference_hidden_until_user_attempt()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, _) = await Setup(services); var tools = services.GetRequiredService<CoreVoiceTools>();
        var start = await Say(services, session, "Review");
        var args = JsonSerializer.Serialize(new { action = "start", utterance_id = start, rating = "None" });
        using var denied = JsonDocument.Parse(await tools.ExecuteAsync("core_recall", args, session, new HashSet<Guid>(), default));
        Assert.False(denied.RootElement.GetProperty("ok").GetBoolean());
        var json = await tools.ExecuteAsync("core_recall", args, session, new HashSet<Guid> { start }, default);
        using var allowed = JsonDocument.Parse(json); Assert.True(allowed.RootElement.GetProperty("ok").GetBoolean()); Assert.DoesNotContain("Bonjour", json);
        var answer = await Say(services, session, "Salut");
        var reveal = await tools.ExecuteAsync("core_recall", JsonSerializer.Serialize(new { action = "reveal", utterance_id = answer, rating = "None" }), session, new HashSet<Guid> { answer }, default);
        Assert.Contains("Bonjour", reveal);
    }
    [Fact]
    public async Task Recall_metadata_exports_and_is_removed_with_its_retained_voice_sources_and_erasure()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, _) = await Setup(services); var recall = services.GetRequiredService<VoiceRecallService>();
        var source = await Say(services, session, "Review"); await recall.RunAsync(session, "start", source, "None", default);
        var privacy = services.GetRequiredService<IPrivacyReader>();
        var export = await privacy.ExportAsync(DateTimeOffset.UtcNow); Assert.Single(export.VoiceRecalls!);
        var runtime = services.GetRequiredService<IRuntimeStore>();
        await runtime.UpdateAsync(s => {
            s.VoiceTurns[source] = new(source, session, "user", "Review", null, DateTimeOffset.UtcNow.AddDays(-31));
            var selection = PrivacyData.Select(s, [], [], new(Enabled: true), DateTimeOffset.UtcNow);
            PrivacyData.RetainRuntime(s, new(Enabled: true), DateTimeOffset.UtcNow, selection); return true;
        });
        Assert.Empty(await runtime.ReadAsync(s => s.VoiceRecalls));
        // Erasure creates a fresh runtime with no recall metadata.
        var empty = PrivacyData.EmptyAfterErase(new RuntimeState { VoiceRecalls = export.VoiceRecalls!.ToDictionary(r => r.Id) });
        Assert.Empty(empty.VoiceRecalls);
    }
    [Fact]
    public async Task Long_unicode_card_content_remains_bounded_and_explicitly_marked_incomplete()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException()); var services = host.Services;
        var (session, card) = await Setup(services);
        await services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { s.Learning[card] = s.Learning[card] with {
            Prompt = new string('界', 1500), Answer = new string('答', 3000) }; return true; });
        var tools = services.GetRequiredService<CoreVoiceTools>();
        foreach (var (action, text) in new[] { ("start", "Review my cards"), ("reveal", "My attempted answer") })
        {
            var source = await Say(services, session, text);
            var json = await tools.ExecuteAsync("core_recall", JsonSerializer.Serialize(new { action, utterance_id = source, rating = "None" }), session, new HashSet<Guid> { source }, default);
            Assert.True(Encoding.UTF8.GetByteCount(json) <= CoreVoiceTools.MaxOutputBytes);
            using var result = JsonDocument.Parse(json); Assert.True(result.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(result.RootElement.GetProperty("result").GetProperty("contentTruncated").GetBoolean());
        }
    }
}
