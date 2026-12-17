using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Coaching;

public sealed record CoachingPersona(string Id, string Name, string Style);
public sealed record CoachingScenarioTurn(string PersonaId, string Question, string Pressure);
public sealed record CoachingRubric(string Dimension, string Description, IReadOnlyList<string> Markers);
// ADR 0076: the area and per-turn target are scenario data (defaults keep every earlier scenario unchanged).
public sealed record CoachingScenario(string Key, string Title, IReadOnlyList<CoachingPersona> Personas,
    IReadOnlyList<CoachingScenarioTurn> Turns, IReadOnlyList<CoachingRubric> Rubric, CoachingArea Area = CoachingArea.Interview, int Seconds = 90);
public sealed record ScenarioCoverage(string Dimension, int Score, int Maximum, string Basis);
public sealed record ScenarioEvidence(Guid AttemptId, int Revision, Guid? VoiceTurnId, Guid? StoryId, int? StoryVersion);
public sealed record CoachingScenarioDebrief(string ScenarioKey, string Title, string Status, int Answers,
    IReadOnlyList<ScenarioCoverage> Scores, IReadOnlyList<string> FollowUps, IReadOnlyList<ScenarioEvidence> Evidence,
    IReadOnlyList<SpeechDeliverySession> Delivery, string AssessmentKind = "Authored text checklist coverage; not an independent competence grade");

public static class CoachingScenarios
{
    private static readonly CoachingRubric[] Rubric = [
        new("Structure", "State the point, explain a reason and finish with a next step.", ["point", "because", "next", "recommend"]),
        new("Ownership", "Separate personal contribution from team contribution.", ["I chose", "I owned", "I decided", "we"]),
        new("Trade-offs", "Explain an alternative, a constraint and a failure mode.", ["alternative", "constraint", "trade-off", "failure"]),
        new("Evidence", "Distinguish supplied evidence, a measurement and what is unknown.", ["evidence", "measured", "source", "unknown"])
    ];
    // ADR 0076: whole-word markers that Score can actually find. The score is marker coverage, not a grade.
    private static readonly CoachingRubric[] CommunicationRubric = [
        new("Point", "Say the point or the ask plainly.", ["the point", "I need", "I'm working on", "my view"]),
        new("Reason", "Give one reason or impact.", ["because", "so that", "impact", "means"]),
        new("Example", "Use one concrete example or plain comparison.", ["for example", "for instance", "like", "such as"]),
        new("Close", "End with a next step or ask.", ["next", "I'll", "can you", "let's", "by"])
    ];
    // ADR 0084: for a two-way conversation, where a reason and an example would be the wrong habit.
    private static readonly CoachingRubric[] ConversationRubric = [
        new("Share", "Share one specific thing.", ["I enjoy", "I like", "I work", "recently"]),
        new("Listen", "Pick up what the other person said.", ["you said", "you mentioned", "sounds", "that must"]),
        new("Ask", "Ask one question back.", ["what was", "how did", "how do you", "do you"]),
        new("Close", "End warmly and clearly.", ["good to meet", "nice talking", "keep in touch", "let's"])
    ];
    public static IReadOnlyList<CoachingScenario> All { get; } = Array.AsReadOnly(new CoachingScenario[] {
        new("scenario-panel", "Panel interview", [new("chair", "Hiring manager", "Calm and concise"), new("engineer", "Senior engineer", "Sceptical about assumptions")], [
            new("chair", "Describe one real delivery, your contribution and its outcome. Use only facts you can defend.", "Opening"),
            new("engineer", "Which alternative did you reject, and which failure mode did you accept?", "Defend a trade-off"),
            new("chair", "What evidence supports the result, and what would make you revisit the decision?", "Evidence challenge")], Rubric),
        new("scenario-recruiter", "Recruiter screen", [new("recruiter", "Recruiter", "Friendly, time limited and concrete")], [
            new("recruiter", "Introduce your current scope and what you want next, using a short factual example.", "Opening"),
            new("recruiter", "Why is this move right now? Distinguish what you know about a role from assumptions.", "Clarify motivation"),
            new("recruiter", "Give a concise reason to progress the conversation without adding unsupported achievements.", "Concise close")], Rubric),
        new("scenario-presentation", "Presentation rehearsal", [new("audience", "Audience member", "Needs a clear recommendation"), new("stakeholder", "Stakeholder", "Challenges cost and impact")], [
            new("audience", "Present one recommendation: lead with the point, give one reason and name the decision you need.", "Opening"),
            new("stakeholder", "Remove the jargon. What changes for the listener, and which constraint matters most?", "Simplify under pressure"),
            new("audience", "Which assumption is weakest, and what evidence or next step would resolve it?", "Question and close")], Rubric, CoachingArea.Communication),
        new("scenario-hostile-qa", "Hostile Q&A rehearsal", [new("skeptic", "Sceptical stakeholder", "Firm and respectful; challenges claims, never insults")], [
            new("skeptic", "I am not convinced by your recommendation. State the point and the evidence you can defend.", "Sceptical opening"),
            new("skeptic", "Your preferred approach might fail. Explain a rejected alternative and the recovery plan.", "Escalating challenge"),
            new("skeptic", "What do you not know? Say what would change your recommendation without bluffing.", "Uncertainty challenge")], Rubric),
        // ADR 0070: the remaining interview modes of requirement §5.4, authored content on the same mechanism and rubric.
        new("scenario-hiring-manager", "Hiring manager", [new("manager", "Hiring manager", "Direct and outcome-focused")], [
            new("manager", "What problem would you solve first in this role, and what from your own work shows you can?", "Opening"),
            new("manager", "Tell me about a delivery that slipped. What did you do, and what changed afterwards?", "Delivery under pressure"),
            new("manager", "Why should this team pick you over a strong internal candidate? Use evidence, not adjectives.", "Fit challenge")], Rubric),
        new("scenario-engineering-manager", "Engineering manager", [new("em", "Engineering manager", "Supportive but probing on people and process")], [
            new("em", "Describe how you work with product and QA on a feature, using one real example.", "Ways of working"),
            new("em", "Tell me about a disagreement with a colleague. What did you say, and how was it resolved?", "Conflict"),
            new("em", "What feedback have you received that changed how you work?", "Growth")], Rubric),
        new("scenario-cv-deep-dive", "Technical CV deep dive", [new("interviewer", "Senior engineer", "Methodical, follows every claim")], [
            new("interviewer", "Pick one line from your CV and explain exactly what you built and what you personally owned.", "Claim opening"),
            new("interviewer", "Which part was technically hardest, and how did you know your solution worked?", "Depth"),
            new("interviewer", "If I asked a teammate about this, what would they say you did?", "Verification")], Rubric),
        new("scenario-senior-engineer", "Senior engineer", [new("senior", "Senior engineer", "Rigorous about design and failure")], [
            new("senior", "Walk me through a design you led: the constraint that shaped it and the alternative you rejected.", "Design"),
            new("senior", "How did it fail in production, or how could it? What would you change?", "Failure modes"),
            new("senior", "How did you raise the bar for the rest of the team?", "Influence")], Rubric),
        new("scenario-staff-principal", "Staff or principal challenge", [new("staff", "Principal engineer", "Challenges scope, ambiguity and long-term cost")], [
            new("staff", "Describe a problem that spanned several teams. How did you decide what to do first?", "Scope"),
            new("staff", "What did you say no to, and what did that cost?", "Trade-offs at scale"),
            new("staff", "Two years on, what about that decision might be wrong? What signal would tell you?", "Long-term judgement")], Rubric),
        new("scenario-code-review", "Code review interview", [new("reviewer", "Staff engineer", "Exact about correctness and readability")], [
            new("reviewer", "Describe a change you reviewed or wrote where the first version had a real problem. What was it?", "Finding the issue"),
            new("reviewer", "How did you explain it so the author agreed, without just rewriting it yourself?", "Feedback"),
            new("reviewer", "What would you check first in an unfamiliar pull request touching money or data, and why?", "Review priorities")], Rubric),
        new("scenario-production-incident", "Production incident interview", [new("oncall", "Incident commander", "Calm, time-pressured")], [
            new("oncall", "Tell me about an incident you handled. What did you see first, and what did you do in the first fifteen minutes?", "Detection"),
            new("oncall", "How did you find the cause, and what did you rule out on the way?", "Diagnosis"),
            new("oncall", "What changed afterwards so it couldn't happen the same way again?", "Prevention")], Rubric),
        new("scenario-payments", "Payments and fintech interview", [new("fintech", "Payments engineer", "Precise about money correctness")], [
            new("fintech", "Describe a payment or ledger flow you worked on, and how it stayed correct if a request was retried.", "Correctness"),
            new("fintech", "A provider timed out mid-payment. How did your system decide what really happened?", "Uncertainty"),
            new("fintech", "How were mismatches between your records and the provider's found and fixed?", "Reconciliation")], Rubric),
        new("scenario-phone-screen", "Mock phone screen", [new("screener", "Technical screener", "Brisk, fifteen-minute call")], [
            new("screener", "In two minutes: your current role, your strongest skill, and one example that proves it.", "Opening"),
            new("screener", "Explain one technical concept from your work to someone outside your team.", "Clarity"),
            new("screener", "Any questions for me? Ask the one that would most change your decision.", "Your question")], Rubric),
        // ADR 0076: requirement §4.5's five-question rapid communication drill, about 20 seconds per answer.
        new("scenario-rapid-communication", "Rapid communication", [new("colleague", "Colleague", "Friendly and quick")], [
            new("colleague", "In one sentence, what are you working on today?", "Point first"),
            new("colleague", "Something has slipped. Tell me the impact and what you need, briefly.", "Impact and ask"),
            new("colleague", "Explain what you do to someone outside tech in two sentences.", "Plain words"),
            new("colleague", "Disagree politely with a plan you think is too risky.", "Polite disagreement"),
            new("colleague", "Close the conversation with a clear next step.", "Clear close")], CommunicationRubric, CoachingArea.Communication, 20),
        // ADR 0084: the requirement §4.1 speaking contexts that had no conversation to practise.
        new("scenario-technical-meeting", "Technical meeting", [new("lead", "Tech lead", "Brief and practical"), new("engineer", "Backend engineer", "Questions assumptions")], [
            new("lead", "Give your update on one piece of work: where it stands, the main risk and what you need from this group.", "Point first"),
            new("engineer", "I don't follow why you chose that approach. Explain it again in shorter sentences.", "Explain again calmly"),
            new("lead", "We are running over. Sum up the decision, who owns it and the next step.", "Clear close")], CommunicationRubric, CoachingArea.Communication, 60),
        new("scenario-phone-call", "Phone call", [new("contact", "Person on the phone", "Helpful but can only hear you")], [
            new("contact", "Thanks for calling. Who am I speaking to, and what do you need today?", "Clear opening"),
            new("contact", "Sorry, the line broke up. Say the key detail again, slowly. A made-up detail is fine.", "Repeat slowly"),
            new("contact", "Before we finish, tell me what you understand will happen next.", "Confirm and close")], CommunicationRubric, CoachingArea.Communication, 45),
        new("scenario-networking", "Networking event", [new("attendee", "Fellow attendee", "Curious and friendly")], [
            new("attendee", "Hi, I don't think we have met. What do you do?", "Short introduction"),
            new("attendee", "I have just moved from operations into product work, and it has been a big change. Respond to that, then ask me one question about it.", "Listen and ask"),
            new("attendee", "I need to find a colleague before the next talk. Finish the conversation and suggest one way to stay in touch.", "Warm close")], ConversationRubric, CoachingArea.Communication, 45),
        new("scenario-social", "Social conversation", [new("acquaintance", "New acquaintance", "Relaxed and wants a two-way conversation")], [
            new("acquaintance", "What do you enjoy when you are not working?", "Share something specific"),
            new("acquaintance", "I have been learning to cook, and last weekend it went badly wrong. Respond to that, then ask me one question about it.", "Listen and ask"),
            new("acquaintance", "I have enjoyed talking to you. How would you like to leave things?", "Comfortable close")], ConversationRubric, CoachingArea.Communication, 45)
    }.Select(s => s with { Personas = Array.AsReadOnly(s.Personas.ToArray()), Turns = Array.AsReadOnly(s.Turns.ToArray()),
        Rubric = Array.AsReadOnly(s.Rubric.Select(r => r with { Markers = Array.AsReadOnly(r.Markers.ToArray()) }).ToArray()) }).ToArray());
    public static CoachingScenario Get(string key) => All.FirstOrDefault(s => s.Key == key) ?? throw new DomainException(404, "Coaching scenario is not installed.");
    public static bool Contains(string key) => All.Any(s => s.Key == key);
    public static string ExerciseId(string key, int index) => index == 0 ? key : key + "-turn-" + (index + 1);
    public static IReadOnlyList<CoachingExercise> Exercises { get; } = All.SelectMany(s => s.Turns.Select((turn, i) => new CoachingExercise(
        ExerciseId(s.Key, i), 1, s.Area,
        s.Title + " · " + (i + 1), s.Personas.Single(p => p.Id == turn.PersonaId).Name + ": " + turn.Question,
        ["Point", "Reason", "Personal contribution", "Evidence or uncertainty", "Stop"], [turn.Pressure], s.Seconds))).ToArray();
    public static IReadOnlyList<ScenarioCoverage> Score(CoachingScenario scenario, IEnumerable<string> answers)
    {
        var text = string.Join("\n", answers);
        return scenario.Rubric.Select(r => new ScenarioCoverage(r.Dimension, r.Markers.Count(marker => Regex.IsMatch(text,
            @"(?<!\p{L})" + Regex.Escape(marker) + @"(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)), r.Markers.Count,
            "Presence of authored English text markers only; evidence and competence are not independently verified.")).ToArray();
    }
}
