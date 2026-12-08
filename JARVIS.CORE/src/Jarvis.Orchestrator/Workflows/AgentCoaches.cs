namespace Jarvis.Orchestrator.Workflows;

/// <summary>
/// ADR 0077: the finance coach (slice 4) and the health coach (slice 6). Conversation-only coaches on the existing agent runtime: no device,
/// payment or health-service capability, a fixed line on every result (not regulated advice; not medical advice), and a role-specific
/// deterministic result when the run has no cloud consent.
/// </summary>
public static class AgentCoaches
{
    public const string FinanceWorkflow = "finance-coach";
    public const string FinanceDisclaimer = "This is general budgeting help, not regulated financial advice.";
    public const string HealthWorkflow = "health-coach";
    public const string HealthSafetyLine = "This is general wellbeing support, not medical advice. For symptoms, medication or anything that worries you, " +
        "talk to a GP or pharmacist; in an emergency call 999.";

    public static bool IsFinance(string workflow) => workflow == FinanceWorkflow;
    public static bool IsHealth(string workflow) => workflow == HealthWorkflow;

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

    /// <summary>The fixed line put in front of every finance summary, whatever the model returned.</summary>
    public static string Summary(string workflow, string summary) =>
        IsFinance(workflow) ? FinanceDisclaimer + " " + summary : IsHealth(workflow) ? HealthSafetyLine + " " + summary : summary;

    /// <summary>The deterministic result without cloud consent: a budgeting method the owner can apply to their own figures.</summary>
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
