namespace Jarvis.Orchestrator.Workflows;

/// <summary>
/// ADR 0077: the finance coach (slice 4). A conversation-only coach on the existing agent runtime: no device or payment capability,
/// a fixed not-regulated-advice line on every result, and a role-specific deterministic result when the run has no cloud consent.
/// </summary>
public static class AgentCoaches
{
    public const string FinanceWorkflow = "finance-coach";
    public const string FinanceDisclaimer = "This is general budgeting help, not regulated financial advice.";

    public static bool IsFinance(string workflow) => workflow == FinanceWorkflow;

    /// <summary>Extra system instructions for a coach run; null for every other workflow.</summary>
    public static string? Instructions(string workflow) => IsFinance(workflow)
        ? " You are JARVIS's finance coach. Work only from figures and goals the owner supplied in this run; do the budgeting arithmetic " +
          "step by step and say which figures are assumptions. Never recommend specific investments, products, providers or lenders, never " +
          "say that money was moved or paid, and suggest a qualified adviser for regulated decisions such as pensions, mortgages or debt " +
          "solutions. JARVIS adds the not-regulated-advice line itself."
        : null;

    /// <summary>The fixed line put in front of every finance summary, whatever the model returned.</summary>
    public static string Summary(string workflow, string summary) => IsFinance(workflow) ? FinanceDisclaimer + " " + summary : summary;

    /// <summary>The deterministic result without cloud consent: a budgeting method the owner can apply to their own figures.</summary>
    public static object? Deterministic(string workflow, string role) => IsFinance(workflow)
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
