using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Forge;

public sealed record ForgeSkillMap(string RubricVersion, IReadOnlyList<ForgeSkillScore> Skills);

/// <summary>
/// ADR 0064 §4–5: one skill's scores, summarising existing records. Null means "not measured" or "no evidence", never zero.
/// Accuracy is on the 0–4 content scale; independence and retention are shares between 0 and 1.
/// </summary>
public sealed record ForgeSkillScore(string Key, string DivisionKey, int Version, string Title, IReadOnlyList<string> Prerequisites,
    int QuestionCount, int EligibleAttempts, int AssessedAttempts, double? Accuracy, string? AccuracyProvenance, double? Independence,
    double? Retention, double? MeanStrongStreak, double? Fluency, string Confidence, string Readiness);

/// <summary>ADR 0064 slice 2: the skill score read model. Pure: computed on request from existing records, never stored.</summary>
public static class ForgeSkillScores
{
    public const string NotStarted = "not started", None = "none", Low = "low", Medium = "medium", High = "high";
    public const string Ready = "ready", Ahead = "ahead";
    public const string SelfRated = "self-rated", AiAssessed = "AI-assessed", Mixed = "mixed";
    public const double StrongAccuracy = 3;   // the "strong" content score TrainingProjection uses

    /// <summary>
    /// Eligible attempts (ADR 0064 §4): not deleted, not skipped, not a practice turn, not Lab, not in a private session, and on an
    /// authored question (so never generated). The private-session check is the caller's, because it needs runtime state.
    /// </summary>
    public static bool Eligible(TrainingAttempt attempt) => attempt.DeletedAt is null && !attempt.Skipped && attempt.Practice is null &&
        attempt.Lab is null && Training.TrainingProjection.Origin(attempt.QuestionId) is null &&
        Training.TrainingProjection.InterviewEvidence(attempt);

    public static bool Assessed(TrainingAttempt attempt) => attempt.CanonicalAssessment is { ContentScore: not null } a &&
        a.TextRevision == attempt.TextRevision;

    public static string ConfidenceBand(int unassistedAssessed) => unassistedAssessed switch
    {
        0 => None, <= 2 => Low, <= 9 => Medium, _ => High
    };

    public static ForgeSkillMap Build(IReadOnlyList<ForgeSkill> skills, IEnumerable<TrainingAttempt> attempts,
        IReadOnlyDictionary<Guid, LearningItem> cards, DateTimeOffset now)
    {
        var eligible = attempts.Where(Eligible).ToLookup(a => (a.QuestionId, a.QuestionVersion));
        var partial = skills.Select(skill => Score(skill, eligible, cards, now)).ToArray();
        var byKey = partial.ToDictionary(s => s.Key, StringComparer.Ordinal);
        // §5: readiness is a suggestion. Ready when every prerequisite has at least medium confidence and accuracy at or above 3 of 4.
        return new(ForgeSkills.RubricVersion, Array.AsReadOnly(partial.Select(s => s with
        {
            Readiness = s.Prerequisites.All(p => byKey.TryGetValue(p, out var r) &&
                r.Confidence is Medium or High && r.Accuracy >= StrongAccuracy) ? Ready : Ahead
        }).ToArray()));
    }

    private static ForgeSkillScore Score(ForgeSkill skill, ILookup<(Guid, int), TrainingAttempt> eligible,
        IReadOnlyDictionary<Guid, LearningItem> cards, DateTimeOffset now)
    {
        var questions = skill.Questions.Select(q => q.QuestionId).ToArray();
        // FSS-L1: attempts count only at the question version the skill pins.
        var all = skill.Questions.SelectMany(q => eligible[(q.QuestionId, q.QuestionVersion)]).ToArray();
        var unassisted = all.Where(a => a.Assisted != true).ToArray();
        var assessed = unassisted.Where(Assessed).ToArray();
        // Accuracy: per question, the latest eligible, unassisted, assessed attempt; the mean over questions that have one.
        var latest = assessed.GroupBy(a => a.QuestionId)
            .Select(g => g.OrderBy(a => a.SubmittedAt).ThenBy(a => a.Sequence).ThenBy(a => a.Id).Last().CanonicalAssessment!).ToArray();
        double? accuracy = latest.Length == 0 ? null : latest.Average(a => a.ContentScore!.Value);
        string? provenance = latest.Length == 0 ? null
            : latest.All(a => a.Source == "self") ? SelfRated
            : latest.All(a => a.Source?.StartsWith("ai:", StringComparison.Ordinal) == true) ? AiAssessed : Mixed;
        double? independence = all.Length == 0 ? null : (double)unassisted.Length / all.Length;
        // Retention over the skill's general cards only (not private, not Lab); null with no cards.
        var general = questions.Select(q => cards.GetValueOrDefault(q)).OfType<LearningItem>().Where(LearningOverviewBuilder.General).ToArray();
        double? retention = general.Length == 0 ? null : (double)general.Count(c => c.DueAt > now) / general.Length;
        double? streak = general.Length == 0 ? null : general.Average(c => c.StrongStreak);
        var confidence = all.Length == 0 ? NotStarted : ConfidenceBand(assessed.Length);
        return new(skill.Key, skill.DivisionKey, skill.Version, skill.Title, skill.Prerequisites, questions.Length, all.Length,
            assessed.Length, accuracy, provenance, independence, retention, streak, null, confidence, Ahead);
    }
}

/// <summary>Reads the attempts and cards once and builds the skill map. Read-only; no write, model call or cost.</summary>
public sealed class ForgeSkillService(IForgeAvailability feature, IRuntimeReader runtime)
{
    public bool Enabled => feature.Enabled;

    public async Task<ForgeSkillMap?> BuildAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        if (!feature.Enabled) return null;
        // ADR 0079 slice 1: only training-attempts skills are scored here; slice 2 adds the coaching-attempts (VOICE) read model.
        var skills = ForgeSkills.All.Where(s => s.EvidenceType == ForgeSkills.TrainingAttempts).ToArray();
        var questions = skills.SelectMany(s => s.Questions).Select(q => q.QuestionId).ToHashSet();
        // FSS-M1: the catalogue cards come through the ADR 0063 id port, so the whole learning store is never hydrated. The attempts
        // are a separate read; attempts in a private interview session never count (ADR 0021 / 0056 §1a).
        var cards = (await runtime.ReadLearningItemsByIdsAsync(questions, ct)).ToDictionary(c => c.Id);
        var attempts = await runtime.ReadAsync(s => s.TrainingAttempts.Values.Where(a => questions.Contains(a.QuestionId) &&
            !Recordings.RecordedPracticePrivacy.PrivateSession(s, a.SessionId)).ToArray(), ct);
        return ForgeSkillScores.Build(skills, attempts, cards, now);
    }
}
