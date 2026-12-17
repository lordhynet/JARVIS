using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Forge;

public sealed record ForgeSkillMap(string RubricVersion, IReadOnlyList<ForgeSkillScore> Skills);

/// <summary>
/// ADR 0064 §4–5: one skill's scores, summarising existing records. Null means "not measured" or "no evidence", never zero.
/// Accuracy is on the 0–4 content scale; independence and retention are shares between 0 and 1.
/// </summary>
/// ADR 0079 §5 adds three fields: the evidence type, and the turns and pace-guide version behind a non-null fluency (0 and null
/// otherwise). For a coaching skill, QuestionCount counts its exercises.
public sealed record ForgeSkillScore(string Key, string DivisionKey, int Version, string Title, IReadOnlyList<string> Prerequisites,
    int QuestionCount, int EligibleAttempts, int AssessedAttempts, double? Accuracy, string? AccuracyProvenance, double? Independence,
    double? Retention, double? MeanStrongStreak, double? Fluency, string Confidence, string Readiness,
    string EvidenceType = ForgeSkills.TrainingAttempts, int FluencyTurns = 0, string? FluencyGuideVersion = null,
    IReadOnlyList<ForgeSkillRevisit>? Revisit = null)
{
    /// <summary>ADR 0082: up to three questions to revisit; always a list (empty for coaching skills and strong skills).</summary>
    public IReadOnlyList<ForgeSkillRevisit> Revisit { get; init; } = Revisit ?? [];
}

/// <summary>
/// ADR 0082: an authored question whose latest eligible, unassisted, assessed answer scored below 3 of 4. Authored title only:
/// never the owner's answer, the reference answer or follow-ups. Score is the assessment's content mean, so it can be fractional.
/// </summary>
public sealed record ForgeSkillRevisit(Guid QuestionId, int QuestionVersion, string Title, double Score, string Provenance, DateTimeOffset AnsweredAt);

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
        IReadOnlyDictionary<Guid, LearningItem> cards, DateTimeOffset now, IReadOnlyDictionary<string, ForgeSkillScore>? coaching = null)
    {
        var eligible = attempts.Where(Eligible).ToLookup(a => (a.QuestionId, a.QuestionVersion));
        // ADR 0079: coaching-attempts skills are scored by ScoreCoaching inside the caller's state read and passed in by key.
        var partial = skills.Select(skill => skill.EvidenceType == ForgeSkills.CoachingAttempts
            ? coaching?.GetValueOrDefault(skill.Key) ?? throw new InvalidOperationException($"{skill.Key} has no coaching score.")
            : Score(skill, eligible, cards, now)).ToArray();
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
        var latestAttempts = assessed.GroupBy(a => a.QuestionId)
            .Select(g => g.OrderBy(a => a.SubmittedAt).ThenBy(a => a.Sequence).ThenBy(a => a.Id).Last()).ToArray();
        var latest = latestAttempts.Select(a => a.CanonicalAssessment!).ToArray();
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
            assessed.Length, accuracy, provenance, independence, retention, streak, null, confidence, Ahead,
            Revisit: Revisits(skill, latestAttempts));
    }

    public const int RevisitLimit = 3;

    /// <summary>
    /// ADR 0082: from the same per-question latest attempts that make up accuracy, those below the strong score. Lowest score
    /// first, then the older answer, then the question's position in the skill; at most three. Authored titles only.
    /// </summary>
    private static ForgeSkillRevisit[] Revisits(ForgeSkill skill, IReadOnlyList<TrainingAttempt> latestAttempts)
    {
        var position = skill.Questions.Select((q, i) => (q.QuestionId, i)).ToDictionary(x => x.QuestionId, x => x.i);
        return latestAttempts.Where(a => a.CanonicalAssessment!.ContentScore < StrongAccuracy)
            .OrderBy(a => a.CanonicalAssessment!.ContentScore).ThenBy(a => a.SubmittedAt).ThenBy(a => position[a.QuestionId])
            .Take(RevisitLimit)
            .Select(a => new ForgeSkillRevisit(a.QuestionId, a.QuestionVersion, Training.QuestionBank.Get(a.QuestionId).Title,
                a.CanonicalAssessment!.ContentScore!.Value, SourceLabel(a.CanonicalAssessment.Source), a.SubmittedAt))
            .ToArray();
    }

    private static string SourceLabel(string? source) =>
        source == "self" ? SelfRated : source?.StartsWith("ai:", StringComparison.Ordinal) == true ? AiAssessed : "other";

    public const int FluencyWindow = 20;

    /// <summary>
    /// ADR 0079 §4: eligible coaching attempts for a skill. Not deleted, answered, at a pinned exercise version, not in a retired or
    /// private session, not a remembered-interview capture, and with its attached story (if any) still current.
    /// </summary>
    public static bool CoachingEligible(RuntimeState state, CoachingAttempt attempt, IReadOnlySet<ForgeSkillExercise> pinned) =>
        attempt.DeletedAt is null && attempt.Answers.Count > 0 && pinned.Contains(new(attempt.ExerciseId, attempt.ExerciseVersion)) &&
        !state.RetiredSessions.Contains(attempt.SessionId) && attempt.InterviewQuestionId is null &&
        !Recordings.RecordedPracticePrivacy.PrivateSession(state, attempt.SessionId) && Coaching.CoachingService.SourceCurrent(state, attempt);

    /// <summary>The attempt's current AI assessment of its latest answer version, with at least one score; null otherwise.</summary>
    public static AiCoachAssessment? CurrentAssessment(RuntimeState state, CoachingAttempt attempt) =>
        attempt.AiAssessmentId is Guid id && state.AiCoachAssessments.TryGetValue(id, out var assessment) && assessment.AttemptId == attempt.Id &&
        assessment.AnswerVersion == attempt.Answers[^1].Version && assessment.Scores.Any(d => d.Value is not null) ? assessment : null;

    /// <summary>
    /// ADR 0079 §4: one coaching-attempts skill, read-only over the runtime state. Independence and retention are not measured.
    /// Fluency counts only the captured answer of an eligible attempt that was never corrected (R3), once per turn.
    /// </summary>
    public static ForgeSkillScore ScoreCoaching(ForgeSkill skill, RuntimeState state)
    {
        var pinned = skill.Exercises.ToHashSet();
        var eligible = state.CoachingAttempts.Values.Where(a => CoachingEligible(state, a, pinned)).ToDictionary(a => a.Id);
        var assessed = eligible.Values.Select(a => (Attempt: a, Assessment: CurrentAssessment(state, a)))
            .Where(p => p.Assessment is not null).ToArray();
        // Accuracy: per exercise, the latest assessed attempt (by its latest answer, then id), scored as its non-null dimensions' mean.
        var latest = assessed.GroupBy(p => p.Attempt.ExerciseId)
            .Select(g => g.OrderBy(p => p.Attempt.Answers[^1].At).ThenBy(p => p.Attempt.Id).Last().Assessment!).ToArray();
        double? accuracy = latest.Length == 0 ? null
            : latest.Average(a => a.Scores.Where(d => d.Value is not null).Average(d => d.Value!.Value));
        var (fluency, turns) = Fluency(state, eligible);
        var confidence = eligible.Count == 0 && turns == 0 ? NotStarted : ConfidenceBand(assessed.Length);
        return new(skill.Key, skill.DivisionKey, skill.Version, skill.Title, skill.Prerequisites, skill.Exercises.Count, eligible.Count,
            assessed.Length, accuracy, latest.Length == 0 ? null : AiAssessed, null, null, null, fluency, confidence, Ahead,
            ForgeSkills.CoachingAttempts, turns, fluency is null ? null : Coaching.PaceTargets.Version);
    }

    private static (double? Fluency, int Turns) Fluency(RuntimeState state, IReadOnlyDictionary<Guid, CoachingAttempt> eligible)
    {
        var admitted = new Dictionary<Guid, SpeechDeliveryTurn>();
        foreach (var record in state.VoiceCoachings.Values.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id))
        {
            if (record.SourceRecordingId is not null || record.InterviewRecordId is not null) continue;
            // A scenario pairs its attempt and answer lists by position (its AnswerUtteranceId is ignored); a standalone record pairs
            // its attempt with its answer. Unpaired entries contribute nothing.
            var pairs = record.ScenarioKey is not null
                ? (record.ScenarioAttempts ?? []).Zip(record.ScenarioAnswers ?? [], (a, t) => ((Guid?)a, (Guid?)t)).ToArray()
                : [(record.AttemptId, record.AnswerUtteranceId)];
            foreach (var (attemptId, turnId) in pairs)
            {
                if (attemptId is not Guid a || turnId is not Guid t || admitted.ContainsKey(t) || !eligible.TryGetValue(a, out var attempt)) continue;
                // R3: only an answer that was never corrected can be proven to be this capture.
                if (attempt.Answers.Count != 1 || attempt.SessionId != record.SessionId) continue;
                if (!state.VoiceTurns.TryGetValue(t, out var turn) || turn.Role != ChatRoles.User || turn.Restricted ||
                    turn.SessionId != record.SessionId || turn.Text != attempt.Answers[0].Text) continue;
                admitted[t] = Coaching.SpeechDelivery.Label(Coaching.SpeechDelivery.Measure(Coaching.SpeechDelivery.ForRead(turn)),
                    Coaching.PaceTargets.ForCoaching(record));
            }
        }
        var window = admitted.Values.Where(t => t.Seconds is > 0 && t.WordsPerMinute is not null && t.PaceContext is not null)
            .OrderByDescending(t => t.At).ThenByDescending(t => t.TurnId).Take(FluencyWindow).ToArray();
        return window.Length == 0 ? (null, 0) : ((double)window.Count(t => t.PaceLabel == Coaching.PaceTargets.Within) / window.Length, window.Length);
    }
}

/// <summary>Reads the attempts and cards once and builds the skill map. Read-only; no write, model call or cost.</summary>
public sealed class ForgeSkillService(IForgeAvailability feature, IRuntimeReader runtime)
{
    public bool Enabled => feature.Enabled;

    /// <summary>The attempts on these skills' questions that may be read: none from a private interview session, deleted or not.</summary>
    internal static TrainingAttempt[] Evidence(RuntimeState state, IReadOnlyList<ForgeSkill> skills)
    {
        var questions = skills.SelectMany(s => s.Questions).Select(q => q.QuestionId).ToHashSet();
        return state.TrainingAttempts.Values.Where(a => questions.Contains(a.QuestionId) &&
            Recordings.RecordedPracticePrivacy.OrdinarySession(state, a.SessionId)).ToArray();
    }

    public async Task<ForgeSkillMap?> BuildAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        if (!feature.Enabled) return null;
        var skills = ForgeSkills.All;
        var questions = skills.SelectMany(s => s.Questions).Select(q => q.QuestionId).ToHashSet();
        var voice = skills.Where(s => s.EvidenceType == ForgeSkills.CoachingAttempts).ToArray();
        // FSS-M1: the catalogue cards come through the ADR 0063 id port, so the whole learning store is never hydrated. The attempts
        // are a separate read; attempts in a private interview session never count (ADR 0021 / 0056 §1a). ADR 0079: VOICE skills
        // are scored from coaching records in the same state read as the attempts; nothing is written.
        var cards = (await runtime.ReadLearningItemsByIdsAsync(questions, ct)).ToDictionary(c => c.Id);
        var (attempts, coaching) = await runtime.ReadAsync(s => (
            Evidence(s, skills),
            voice.ToDictionary(v => v.Key, v => ForgeSkillScores.ScoreCoaching(v, s), StringComparer.Ordinal)), ct);
        return ForgeSkillScores.Build(skills, attempts, cards, now, coaching);
    }
}
