using Jarvis.Contracts;

namespace Jarvis.Orchestrator.Household;

/// <summary>
/// ADR 0089 §6: the fixed food-safety lines, the same for every recipe. They are authored here and never come from a model. Each line says
/// only what its own source says, and names the day that source was read. Changing a line means reading its source again.
/// </summary>
public static class RecipeSafety
{
    private const string Agency = "Food Standards Agency", Guidance = "https://www.gov.uk/government/publications/";
    private const string Cooking = Guidance + "cooking-your-food/cooking-your-food",
        Contamination = Guidance + "why-avoiding-cross-contamination-is-important/why-avoiding-cross-contamination-is-important",
        Chilling = Guidance + "how-to-chill-freeze-and-defrost-food-safely/how-to-chill-freeze-and-defrost-food-safely";
    private static readonly DateOnly Checked = new(2026, 12, 17);

    public static IReadOnlyList<RecipeSafetyLine> Lines { get; } =
    [
        new("Cook poultry, pork, burgers, sausages, kebabs and offal all the way through. Check that the middle is steaming hot; with poultry and pork, " +
            "also that no meat is pink and the juices run clear. On a clean food thermometer, the middle should reach 70°C for 2 minutes.", Agency, Cooking, Checked),
        new("Keep raw meat, fish and poultry apart from ready-to-eat food, and use different boards and utensils if you can. Don’t wash raw meat: it can " +
            "splash bacteria around. Wash your hands with soap and warm water before you prepare, cook or eat food.", Agency, Contamination, Checked),
        new("Cool leftovers and put them in the fridge within two hours. Eat them within two days, or freeze them.", Agency, Chilling, Checked),
        new("Reheat leftovers only once, until they are steaming hot all the way through.", Agency, Cooking, Checked),
        new("Never leave cooking unattended on the hob or grill. If you need to step away from the kitchen, turn off the heat.", "London Fire Brigade",
            "https://www.london-fire.gov.uk/safety/the-home/cooking", Checked),
    ];
}
