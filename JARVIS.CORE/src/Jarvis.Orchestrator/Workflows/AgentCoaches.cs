using System.Text.RegularExpressions;

namespace Jarvis.Orchestrator.Workflows;

/// <summary>
/// ADR 0077: the finance coach (slice 4) and the health coach (slice 6). Conversation-only coaches on the existing agent runtime: no device,
/// payment or health-service capability, a fixed line on every result (not regulated advice; not medical advice), and a role-specific
/// deterministic result when the run has no cloud consent.
/// </summary>
public static partial class AgentCoaches
{
    public const string FinanceWorkflow = "finance-coach";
    public const string FinanceDisclaimer = "This is general budgeting help, not regulated financial advice.";
    public const string HealthWorkflow = "health-coach";
    public const string HealthSafetyLine = "This is general wellbeing support, not medical advice. For symptoms, medication or anything that worries you, " +
        "talk to a GP or pharmacist; in an emergency call 999.";

    public static bool IsFinance(string workflow) => workflow == FinanceWorkflow;
    public static bool IsHealth(string workflow) => workflow == HealthWorkflow;

    // HC-M1: clear medication, dose, diagnosis, symptom and emergency cues. Matched before any model call, with or without consent.
    [GeneratedRegex(@"\b(?:\d+\s*mg|mg|milligrams?|dose|doses|dosage|dosing|overdose|medication|medicines?|tablets?|pills?|painkillers?|" +
        @"ibuprofen|paracetamol|aspirin|codeine|antibiotics?|antidepressants?|prescription|prescribed|diagnos\w*|symptoms?|chest pain|" +
        @"bleeding|lump|rash|fever|infection|faint(?:ed|ing)?|can't breathe|cannot breathe|suicid\w*|self[- ]harm)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ClinicalCues();

    // A timeout (a slow or busy machine, or a pathological input) counts as clinical: the check refuses safely rather than throwing.
    public static bool LooksClinical(string? input)
    {
        try { return ClinicalCues().IsMatch(input ?? ""); }
        catch (RegexMatchTimeoutException) { return true; }
    }
    public const string ClinicalRefusalText = "JARVIS can't help with medication, doses, symptoms or diagnosis. Please ask a GP or pharmacist, " +
        "use NHS 111 if it's urgent, and call 999 in an emergency.";

    /// <summary>
    /// HC-M1: a health-coach request with a clinical cue is refused here, before any reservation or provider call, with or without cloud
    /// consent. Null for other workflows and for ordinary wellbeing requests.
    /// </summary>
    public static object? ClinicalRefusal(string workflow, string? input, string role) =>
        IsHealth(workflow) && LooksClinical(input)
            ? new { schemaVersion = 1, source = "clinical-refusal", role, summary = HealthSafetyLine + " " + ClinicalRefusalText,
                drills = Array.Empty<string>(), storyIds = Array.Empty<Guid>() }
            : null;

    /// <summary>Extra system instructions for a coach run; null for every other workflow.</summary>
    public static string? Instructions(string workflow) => IsHealth(workflow)
        ? " You are JARVIS's health and fitness coach. Help with activity, sleep and wellbeing goals and habit plans, using only what the owner " +
          "supplied in this run. Never diagnose, never interpret symptoms, never give medication, supplement or dosage advice, and never set " +
          "calorie or weight targets; for any of these, say a GP or pharmacist should help. Keep plans gentle and gradual. JARVIS adds the " +
          "safety line itself."
        : IsFinance(workflow)
        ? " You are JARVIS's finance coach. Work only from figures and goals the owner supplied in this run; do the budgeting arithmetic " +
          "step by step and say which figures are assumptions. Never recommend specific investments, products, providers or lenders, never " +
          "say that money was moved or paid, and suggest a qualified adviser for regulated decisions such as pensions, mortgages or debt " +
          "solutions. JARVIS adds the not-regulated-advice line itself."
        : null;

    /// <summary>The fixed line put in front of every coach summary (finance or health), whatever the model returned.</summary>
    public static string Summary(string workflow, string summary) =>
        IsFinance(workflow) ? FinanceDisclaimer + " " + summary : IsHealth(workflow) ? HealthSafetyLine + " " + summary : summary;

    /// <summary>A coach's deterministic result without cloud consent: a budgeting method or a habit plan; null for other workflows.</summary>
    public static object? Deterministic(string workflow, string role) => IsHealth(workflow)
        ? new
        {
            schemaVersion = 1, source = "deterministic", role,
            summary = HealthSafetyLine + " Pick one small, regular habit for the next two weeks and make it easy to start.",
            drills = new[] {
                "Choose one habit, such as a ten-minute walk after lunch, and a time of day for it.",
                "Set a timer or reminder for that time, and note each day you did it.",
                "After two weeks, keep it, make it a little longer, or swap it for one you enjoy more." },
            storyIds = Array.Empty<Guid>()
        }
        : IsFinance(workflow)
        ? new
        {
            schemaVersion = 1, source = "deterministic", role,
            summary = FinanceDisclaimer + " List this month's income after tax, then fixed costs, then everyday spending. Decide the amount for " +
                "savings or debt repayment first, and spend from what is left.",
            drills = new[] {
                "Add up income after tax and fixed costs; the difference is what everyday spending and goals must share.",
                "Set one savings or debt amount for this month and treat it as a fixed cost.",
                "Review spending once a week against the plan and adjust next month's figures." },
            storyIds = Array.Empty<Guid>()
        }
        : null;
}
