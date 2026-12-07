using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

/// <summary>ADR 0063 slice 2: core_context due and overview through the ports, never hydrating every card.</summary>
public sealed class LearningContextReadTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static LearningItem Card(int minutesAgo, string kind = "general") => new(Guid.NewGuid(), LearningDomain.Databases, "p", "a", 1, 5,
        Now.AddMinutes(-minutesAgo), Now.AddDays(-1),
        InterviewRecordId: kind == "private" ? Guid.NewGuid() : null,
        LabProvenance: kind == "lab" ? new LabProvenance(Guid.NewGuid(), "s", "a", "CC BY 4.0", false) : null);

    [Fact]
    public async Task Due_pages_past_lab_and_private_cards_without_hydrating_learning()
    {
        // 120 Lab and private cards due before any general card: the first two pages hold no general card at all.
        var blocking = Enumerable.Range(0, 120).Select(i => Card(1000 - i, i % 2 == 0 ? "lab" : "private")).ToArray();
        var general = new[] { Card(10), Card(20), Card(30), Card(5) };
        var store = new InMemoryStore();
        foreach (var c in blocking.Concat(general)) store.Seed.Learning[c.Id] = c;
        var reader = store.Guarded();
        var due = await LearningContextReads.DueGeneralAsync(reader, Now, LearningContextReads.ContextDueCount);
        Assert.Equal(general.OrderBy(c => c.DueAt).Take(3).Select(c => c.Id), due.Select(c => c.Id));
        Assert.True(reader.Pages >= 3);
        Assert.False(reader.State.AreLearningPropertiesLoaded);
    }

    [Fact]
    public async Task Due_stops_when_the_pages_end_and_never_returns_future_cards()
    {
        var store = new InMemoryStore(); var only = Card(1); var future = Card(-60);
        store.Seed.Learning[only.Id] = only; store.Seed.Learning[future.Id] = future;
        var reader = store.Guarded();
        Assert.Equal([only.Id], (await LearningContextReads.DueGeneralAsync(reader, Now, 3)).Select(c => c.Id));
        Assert.Equal(1, reader.Pages);
    }

    [Fact]
    public async Task Due_count_is_bounded() =>
        Assert.Equal(400, (await Assert.ThrowsAsync<DomainException>(() => LearningContextReads.DueGeneralAsync(new InMemoryStore().Guarded(), Now, 0))).StatusCode);

    /// <summary>
    /// The ports answer from a separate seed state; the state handed to ReadAsync throws on any learning access, so a path that
    /// reaches for s.Learning or s.Reviews fails the test.
    /// </summary>
    private sealed class InMemoryStore
    {
        public RuntimeState Seed { get; } = new();
        public GuardedReader Guarded() => new(Seed);
    }

    private sealed class GuardedReader : IRuntimeReader
    {
        private readonly RuntimeState seed;
        public RuntimeState State { get; } = new();
        public int Pages { get; private set; }
        public GuardedReader(RuntimeState seed)
        {
            this.seed = seed;
            State.DeferLearningProperties(() => throw new InvalidOperationException("hydration not allowed in this path"));
        }
        public Task<T> ReadAsync<T>(Func<RuntimeState, T> read, CancellationToken ct = default) => Task.FromResult(read(State));
        public Task<LearningDuePage> ReadDueLearningPageAsync(DateTimeOffset cutoff, int size = 50, LearningDueCursor? after = null, CancellationToken ct = default)
        { Pages++; return Task.FromResult(LearningReadProjection.Page(seed, cutoff, size, after, 0)); }
    }
}
