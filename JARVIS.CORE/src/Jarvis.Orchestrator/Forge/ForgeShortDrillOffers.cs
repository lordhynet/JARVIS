using Jarvis.Contracts;

namespace Jarvis.Orchestrator.Forge;

/// <summary>
/// ADR 0081 ("no wasted days"): a pure projection that offers one short drill on an active programme day with no recorded
/// practice, from the offer time onwards. It never claims a planned session was missed: saved plans (ADR 0065) don't exist
/// yet. No storage, provider call or clock read; the offer is recomputed whenever it is read and never recorded.
/// </summary>
public static class ForgeShortDrillOffers
{
    public static readonly TimeOnly OfferTime = new(18, 0);
    public const int Minutes = 5;
    public const string Recall = "recall", Rapid = "rapid";

    /// <param name="localTime">The programme-local time of day the view is read at.</param>
    /// <param name="today">The J4 counts for the current programme-local day (privacy and Lab exclusions already applied).</param>
    /// <param name="dueGeneralCards">General cards (never private interview or Lab cards) due now, at or before the read instant: exactly
    /// the cards <c>core_recall start</c> would take. A card due later today does not count (E361-1).</param>
    public static ForgeShortDrillOffer? For(ForgeProgramme programme, ForgeCalendarView calendar, TimeOnly localTime, ForgeWeek today,
        int dueGeneralCards)
    {
        ArgumentNullException.ThrowIfNull(today);
        if (!Possible(programme, calendar, localTime) || Recorded(today)) return null;
        return dueGeneralCards > 0
            ? new(Recall, "recall of due cards", Minutes)
            : new(Rapid, "one rapid technical question", Minutes);
    }

    /// <summary>
    /// Whether an offer could appear at all: an active, unpaused programme day at or after the offer time. Callers that would
    /// need an extra read to count today's practice (the spoken briefing) check this first, so earlier reads are unchanged.
    /// </summary>
    public static bool Possible(ForgeProgramme programme, ForgeCalendarView calendar, TimeOnly localTime)
    {
        ArgumentNullException.ThrowIfNull(programme); ArgumentNullException.ThrowIfNull(calendar);
        return calendar.Status == ForgeProgrammeStatus.Active && !programme.Paused && localTime >= OfferTime;
    }

    private static bool Recorded(ForgeWeek day) => day.Reviews + day.TrainingAnswers + day.CoachingAnswers + day.UnclassifiedReviews
        + day.UnclassifiedTrainingAnswers + day.UnclassifiedCoachingAnswers > 0;
}
