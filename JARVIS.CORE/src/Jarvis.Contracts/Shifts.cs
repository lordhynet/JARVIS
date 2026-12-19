using System.Text.Json.Serialization;

namespace Jarvis.Contracts;

/// <summary>
/// ADR 0091 §1: a work shift the owner gives. It is a fact, not a plan: JARVIS never invents or moves one. <c>LocalStart</c> is the
/// wall-clock start in <c>TimeZone</c>; <c>Minutes</c> is the real time worked, so a shift across midnight or a clock change keeps its true
/// length. <c>StartsAt</c> and <c>EndsAt</c> are the instants storage checks overlaps and deletion against. <c>Source</c> says how it came
/// in: typed, spoken or screenshot. The row, deleted or not, is removed 14 days after the shift ends; after an owner deletion only the ids
/// and times remain until then, so a late repeat of the request that created it can't bring it back. <c>LatestEndsAt</c> is the latest end the
/// shift has had, when an edit moved it earlier: the row then stays, deleted and without its place, until 14 days after that end, because
/// the request that created it could be accepted until then.
/// </summary>
public sealed record WorkShift(string OwnerScope, Guid Id, Guid RequestId, DateTime LocalStart, int Minutes, string Place, string TimeZone, string Source,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LatestEndsAt = null);

public static class ShiftLimits
{
    public const int FutureShifts = 60, Place = 80, MaxHours = 16, KeptDays = 14;
    public static readonly IReadOnlyList<string> Sources = ["typed", "spoken", "screenshot"];
}

/// <summary>
/// What the owner gives: the local start and end as wall-clock times in the time zone. An end at or before the start is on the next day.
/// The place may be empty.
/// </summary>
public sealed record ShiftInput(DateTime LocalStart, DateTime LocalEnd, string? Place, string TimeZone, string Source = "typed");

// A create is idempotent by request id; every other change names the revision it was made from.
public sealed record CreateShiftRequest(Guid RequestId, ShiftInput Shift);
public sealed record UpdateShiftRequest(int ExpectedRevision, ShiftInput Shift);

public sealed record ShiftView(Guid Id, DateTime LocalStart, DateTime LocalEnd, int Minutes, string Place, string TimeZone, string Source,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, int Revision, DateTimeOffset UpdatedAt);
