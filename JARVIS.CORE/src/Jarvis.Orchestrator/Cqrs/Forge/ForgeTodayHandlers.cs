using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Cqrs.Forge;

public sealed record GetForgeToday : IQuery<ForgeBriefing>;

/// <summary>Owner's browser Today view: the same read-only block the spoken briefing uses (PF-09).</summary>
public sealed class ForgeTodayQueries(ForgeTodayService today, IForgeAvailability feature, TimeProvider clock) :
    IQueryHandler<GetForgeToday, ForgeBriefing>
{
    public async Task<ForgeBriefing> HandleAsync(GetForgeToday query, CancellationToken ct = default)
    {
        ForgeProgrammePolicy.RequireEnabled(feature);
        var briefing = await today.BuildAsync(clock.GetUtcNow(), ct);
        Guard.Require(briefing is not null, 404, "Create a Forge programme first.");
        return briefing!;
    }
}

public sealed record GetForgeWeek : IQuery<ForgeWeek>;

/// <summary>Owner's weekly summary (J4): counts of existing records per division; unknowns stay null.</summary>
public sealed class ForgeWeekQueries(ForgeTodayService today, IForgeAvailability feature, TimeProvider clock) :
    IQueryHandler<GetForgeWeek, ForgeWeek>
{
    public async Task<ForgeWeek> HandleAsync(GetForgeWeek query, CancellationToken ct = default)
    {
        ForgeProgrammePolicy.RequireEnabled(feature);
        var week = await today.BuildWeekAsync(clock.GetUtcNow(), ct);
        Guard.Require(week is not null, 404, "Create a Forge programme first.");
        return week!;
    }
}

public sealed record GetForgeEvening : IQuery<ForgeEvening>;

/// <summary>The owner's evening review (PF-09): the day's recorded practice and the next day's suggestions; read-only.</summary>
public sealed class ForgeEveningQueries(ForgeTodayService today, IForgeAvailability feature, TimeProvider clock) :
    IQueryHandler<GetForgeEvening, ForgeEvening>
{
    public async Task<ForgeEvening> HandleAsync(GetForgeEvening query, CancellationToken ct = default)
    {
        ForgeProgrammePolicy.RequireEnabled(feature);
        var evening = await today.BuildEveningAsync(clock.GetUtcNow(), ct);
        Guard.Require(evening is not null, 404, "Create a Forge programme first.");
        return evening!;
    }
}

public sealed record GetForgeSkills : IQuery<ForgeSkillMap>;

/// <summary>ADR 0064 slice 2: the owner's skill map with scores computed on request; read-only.</summary>
public sealed class ForgeSkillQueries(ForgeSkillService skills, IForgeAvailability feature, TimeProvider clock) :
    IQueryHandler<GetForgeSkills, ForgeSkillMap>
{
    public async Task<ForgeSkillMap> HandleAsync(GetForgeSkills query, CancellationToken ct = default)
    {
        ForgeProgrammePolicy.RequireEnabled(feature);
        return (await skills.BuildAsync(clock.GetUtcNow(), ct))!;
    }
}

public sealed record GetForgeConcepts : IQuery<ForgeConceptGraph>;

/// <summary>ADR 0088: the concept graph over existing content and evidence, from one state read; read-only.</summary>
public sealed class ForgeConceptQueries(Jarvis.Orchestrator.Runtime.IRuntimeReader runtime, IForgeAvailability feature, TimeProvider clock) :
    IQueryHandler<GetForgeConcepts, ForgeConceptGraph>
{
    public Task<ForgeConceptGraph> HandleAsync(GetForgeConcepts query, CancellationToken ct = default)
    {
        ForgeProgrammePolicy.RequireEnabled(feature);
        var now = clock.GetUtcNow();
        return runtime.ReadAsync(s => ForgeConcepts.Build(s, now), ct);
    }
}
