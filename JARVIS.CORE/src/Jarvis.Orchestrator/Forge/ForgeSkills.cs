using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Forge;

/// <summary>
/// ADR 0064: one authored skill. Changing its questions, exercises or prerequisites is a new version. ADR 0079 §1: a skill has one
/// evidence type: <see cref="ForgeSkills.TrainingAttempts"/> lists bank questions, <see cref="ForgeSkills.CoachingAttempts"/> lists
/// coaching exercises (empty for TECH).
/// </summary>
public sealed record ForgeSkill(string Key, string DivisionKey, int Version, string Title, IReadOnlyList<string> Prerequisites,
    string RubricVersion, string EvidenceType, IReadOnlyList<ForgeSkillQuestion> Questions, IReadOnlyList<ForgeSkillExercise>? Exercises = null)
{
    public IReadOnlyList<ForgeSkillExercise> Exercises { get; init; } = Exercises ?? [];
}

/// <summary>An existing training question, pinned to the version that evidences the skill.</summary>
public sealed record ForgeSkillQuestion(Guid QuestionId, int QuestionVersion);

/// <summary>ADR 0079: an existing coaching exercise or scenario turn, pinned to the version that evidences the skill.</summary>
public sealed record ForgeSkillExercise(string ExerciseId, int ExerciseVersion);

/// <summary>
/// ADR 0064 slice 1: the Forge skill map as authored code content, starting with TECH. Skills point at existing questions in the
/// one learning history; nothing here stores, scores or schedules anything. <see cref="Validate"/> is checked by the catalogue tests.
/// </summary>
public static class ForgeSkills
{
    public const string RubricVersion = "forge-skill-scores-v1";
    public const string TrainingAttempts = "training-attempts";
    public const string CoachingAttempts = "coaching-attempts";

    private static ForgeSkillQuestion Q(int number) => new(Guid.Parse($"735a3100-44bf-4f9b-8db5-{number:000000000000}"), 1);
    private static ForgeSkill Tech(string key, string title, string[] prerequisites, params int[] questions) =>
        Tech(1, key, title, prerequisites, questions);
    // Content breadth 4 (66-81) and 5 (82-97) added questions; each skill's version counts the changes to its question list.
    private static ForgeSkill Tech(int version, string key, string title, string[] prerequisites, params int[] questions) =>
        new("tech." + key, "forge.tech", version, title, Array.AsReadOnly(prerequisites.Select(p => "tech." + p).ToArray()), RubricVersion,
            TrainingAttempts, Array.AsReadOnly(questions.Select(Q).ToArray()));

    public static IReadOnlyList<ForgeSkill> All { get; } = Array.AsReadOnly(new[]
    {
        Tech("async", ".NET async and cancellation", [], 1, 17, 50),
        Tech(5, "dotnet-runtime", ".NET runtime and resources", [], 2, 18, 33, 34, 49, 66, 67, 82, 83, 101, 102, 117, 118, 119, 120),
        Tech(5, "data-structures", "Data structures", [], 15, 16, 63, 64, 81, 97, 115, 123),
        Tech(5, "algorithms", "Algorithm patterns", ["data-structures"], 31, 32, 47, 48, 80, 96, 116, 124),
        Tech(3, "sql-performance", "SQL performance", [], 6, 21, 37, 71, 106),
        Tech(3, "transactions", "Transactions and isolation", ["sql-performance"], 5, 38, 70, 86),
        Tech(3, "data-operations", "Operating data safely", ["transactions"], 22, 53, 54, 87, 105),
        Tech(5, "api-security", "API security", [], 7, 23, 24, 39, 40, 55, 56, 72, 73, 88, 89, 107, 108, 121, 122),
        Tech(3, "messaging", "Messaging and retries", [], 3, 19, 51, 68, 69, 103, 104),
        Tech("idempotency", "Idempotency", ["messaging"], 8),
        Tech(2, "consistency", "Consistency across services", ["idempotency", "transactions"], 4, 20, 35, 36, 52, 95),
        Tech(5, "payments", "Payments", ["idempotency"], 11, 12, 27, 28, 43, 44, 59, 60, 76, 77, 92, 93, 98, 99, 100, 111, 112),
        Tech(4, "operations", "Production operations", [], 9, 10, 25, 26, 41, 42, 57, 58, 74, 75, 84, 90, 91, 109, 110),
        Tech(2, "system-design-basics", "System design basics", [], 13, 46, 65, 79),
        Tech(4, "system-design-components", "System design components", ["system-design-basics", "messaging"], 29, 30, 45, 78, 85, 94, 113),
        Tech(2, "system-design-scale", "System design at scale", ["system-design-components", "consistency"], 14, 61, 62, 114),
        // ADR 0079 §3: VOICE, from existing Communication-area content only. A scenario skill lists every turn of its scenario.
        Voice("pace", "Calm pace and pauses", [], "slow-warmup", "slower-repeat", "daily-review"),
        Voice("structure", "Point-first structure", [], "point-first", "workplace-update", "recovery"),
        Voice("plain-words", "Explaining simply", ["structure"], "explain-simply"),
        Voice("conversation", "Natural conversation", [], "small-talk"),
        Voice("presenting", "Presenting a recommendation", ["structure"], ScenarioTurns("scenario-presentation")),
        Voice("rapid", "Rapid communication", ["plain-words", "conversation"], ScenarioTurns("scenario-rapid-communication")),
        // ADR 0084 §4: the speaking contexts.
        Voice("meetings", "Technical meetings", ["structure"], ScenarioTurns("scenario-technical-meeting")),
        Voice("calls", "Phone calls", ["structure"], ScenarioTurns("scenario-phone-call")),
        Voice("social", "Networking and social conversation", ["conversation"],
            [..ScenarioTurns("scenario-networking"), ..ScenarioTurns("scenario-social")]),
        // ADR 0080 §2: CAREER, every Interview-area exercise and scenario turn except interview-debrief (a real interview, not practice).
        Career("stories", "Telling real stories", [], "story-30", "story-60"),
        Career("screening", "Recruiter and phone screens", [], ["recruiter", "phone-screen",
            ..ScenarioTurns("scenario-recruiter"), ..ScenarioTurns("scenario-phone-screen")]),
        Career("behavioural", "Behavioural answers", ["stories"], ["behavioural", "engineering-manager", ..ScenarioTurns("scenario-engineering-manager")]),
        Career("cv-defence", "Defending your CV", ["stories"], ["cv-defence", "technical-cv", ..ScenarioTurns("scenario-cv-deep-dive")]),
        Career("hiring-manager", "Hiring manager and panel", ["stories"], ["hiring-manager",
            ..ScenarioTurns("scenario-hiring-manager"), ..ScenarioTurns("scenario-panel")]),
        Career("technical-depth", "Technical interview depth", ["cv-defence"], ["code-review", "production-incident", "payments",
            ..ScenarioTurns("scenario-code-review"), ..ScenarioTurns("scenario-production-incident"), ..ScenarioTurns("scenario-payments")]),
        Career("design-leadership", "Senior design and leadership", ["technical-depth"], ["architecture", "senior-engineer", "staff-principal",
            ..ScenarioTurns("scenario-senior-engineer"), ..ScenarioTurns("scenario-staff-principal")]),
        Career("pressure", "Answering under pressure", ["behavioural", "hiring-manager"], ScenarioTurns("scenario-hostile-qa")),
    });

    private static ForgeSkill Voice(string key, string title, string[] prerequisites, params string[] exercises) =>
        CoachingSkill("voice", "forge.voice", key, title, prerequisites, exercises);
    private static ForgeSkill Career(string key, string title, string[] prerequisites, params string[] exercises) =>
        CoachingSkill("career", "forge.career", key, title, prerequisites, exercises);
    private static ForgeSkill CoachingSkill(string prefix, string division, string key, string title, string[] prerequisites, string[] exercises) =>
        new(prefix + "." + key, division, 1, title, Array.AsReadOnly(prerequisites.Select(p => prefix + "." + p).ToArray()), RubricVersion,
            CoachingAttempts, [], Array.AsReadOnly(exercises.Select(e => new ForgeSkillExercise(e, 1)).ToArray()));
    private static string[] ScenarioTurns(string key) =>
        Enumerable.Range(0, CoachingScenarios.Get(key).Turns.Count).Select(i => CoachingScenarios.ExerciseId(key, i)).ToArray();

    /// <summary>
    /// ADR 0079 §2 (E352-1): an exercise resolved as <see cref="CoachingCatalog.Get"/> resolves it (standalone exercises and scenario
    /// starters, then every scenario turn), without throwing. Null when it does not exist.
    /// </summary>
    public static CoachingExercise? FindExercise(string id) =>
        CoachingCatalog.Exercises.FirstOrDefault(x => x.Id == id) ?? CoachingScenarios.Exercises.FirstOrDefault(x => x.Id == id);

    /// <summary>
    /// The graph rules from ADR 0064 §3, returned as messages (empty when valid): unique keys, a known division and the division's
    /// key prefix, prerequisites in the same division, no cycles, questions that exist at their version, one skill per question.
    /// </summary>
    public static IReadOnlyList<string> Validate(IReadOnlyList<ForgeSkill> skills)
    {
        var problems = new List<string>();
        var byKey = new Dictionary<string, ForgeSkill>(StringComparer.Ordinal);
        foreach (var skill in skills)
        {
            if (!byKey.TryAdd(skill.Key, skill)) problems.Add($"Duplicate skill key {skill.Key}.");
            if (!ForgeDivisions.IsDivisionKey(skill.DivisionKey)) problems.Add($"{skill.Key}: unknown division {skill.DivisionKey}.");
            else if (!skill.Key.StartsWith(skill.DivisionKey["forge.".Length..] + ".", StringComparison.Ordinal))
                problems.Add($"{skill.Key}: key does not start with its division.");
            if (skill.Prerequisites.Distinct(StringComparer.Ordinal).Count() != skill.Prerequisites.Count) problems.Add($"{skill.Key}: duplicate prerequisite.");
            if (skill.Version < 1 || string.IsNullOrWhiteSpace(skill.Title) || skill.Questions.Count + skill.Exercises.Count == 0 ||
                string.IsNullOrWhiteSpace(skill.RubricVersion) || string.IsNullOrWhiteSpace(skill.EvidenceType)) problems.Add($"{skill.Key}: incomplete.");
            // ADR 0079 §1–2: exactly one evidence type, and the skill lists only that kind of evidence.
            else if (skill.EvidenceType == TrainingAttempts ? skill.Exercises.Count > 0 || skill.Questions.Count == 0
                : skill.EvidenceType == CoachingAttempts ? skill.Questions.Count > 0 || skill.Exercises.Count == 0 : true)
                problems.Add($"{skill.Key}: evidence does not match its type {skill.EvidenceType}.");
        }
        foreach (var skill in skills)
            foreach (var prerequisite in skill.Prerequisites)
                if (!byKey.TryGetValue(prerequisite, out var required)) problems.Add($"{skill.Key}: unknown prerequisite {prerequisite}.");
                else if (required.DivisionKey != skill.DivisionKey) problems.Add($"{skill.Key}: prerequisite {prerequisite} is in another division.");
        // Cycle check by depth-first search over known prerequisites.
        var state = new Dictionary<string, int>(StringComparer.Ordinal);   // 1 visiting, 2 done
        bool Cycle(string key)
        {
            if (state.GetValueOrDefault(key) == 2) return false;
            if (state.GetValueOrDefault(key) == 1) return true;
            state[key] = 1;
            var found = byKey.TryGetValue(key, out var skill) && skill.Prerequisites.Where(byKey.ContainsKey).Any(Cycle);
            state[key] = 2; return found;
        }
        foreach (var key in byKey.Keys.Where(Cycle).ToArray()) problems.Add($"{key}: prerequisites form a cycle.");
        var owner = new Dictionary<Guid, string>();
        foreach (var skill in skills)
            foreach (var question in skill.Questions)
            {
                if (!QuestionBank.All.Any(q => q.Id == question.QuestionId && q.Version == question.QuestionVersion))
                    problems.Add($"{skill.Key}: question {question.QuestionId} v{question.QuestionVersion} does not exist.");
                // FSC-L1: TryAdd catches a question listed twice in one skill as well as in two skills.
                if (!owner.TryAdd(question.QuestionId, skill.Key))
                    problems.Add($"Question {question.QuestionId} is in both {owner[question.QuestionId]} and {skill.Key}.");
            }
        var exerciseOwner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var skill in skills)
            foreach (var exercise in skill.Exercises)
            {
                if (FindExercise(exercise.ExerciseId) is not { } found || found.Version != exercise.ExerciseVersion)
                    problems.Add($"{skill.Key}: exercise {exercise.ExerciseId} v{exercise.ExerciseVersion} does not exist.");
                if (!exerciseOwner.TryAdd(exercise.ExerciseId, skill.Key))
                    problems.Add($"Exercise {exercise.ExerciseId} is in both {exerciseOwner[exercise.ExerciseId]} and {skill.Key}.");
            }
        return problems;
    }
}
