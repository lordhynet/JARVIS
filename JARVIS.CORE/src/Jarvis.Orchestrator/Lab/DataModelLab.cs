using System.Text.RegularExpressions;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>An attribute: Key is "primary", "foreign" or null; a foreign key names the entity it references.</summary>
public sealed record ModelAttribute(string Name, string? Key = null, string? References = null);
public sealed record ModelEntity(string Name, IReadOnlyList<ModelAttribute> Attributes);
/// <summary>Cardinalities are "one" or "many" at each end.</summary>
public sealed record ModelRelationship(string From, string To, string? FromCardinality, string? ToCardinality, string? Via = null);
/// <summary>A declared functional dependency within one entity: the determinant attributes decide the dependent ones.</summary>
public sealed record ModelDependency(string Entity, IReadOnlyList<string> Determinant, IReadOnlyList<string> Dependent);
public sealed record DataModel(IReadOnlyList<ModelEntity> Entities, IReadOnlyList<ModelRelationship> Relationships,
    IReadOnlyList<ModelDependency>? Dependencies = null);

/// <summary>One finding: the rule broken, where, and why.</summary>
public sealed record ModelFinding(string Rule, string Entity, string Detail)
{
    // ADR 0055 §1a: what kind of check produced the finding. Structural rules follow from the model; the repeating-group rule is a naming
    // heuristic; partial and transitive dependencies follow only from dependencies the owner declared.
    public string Kind => Rule switch
    {
        "1nf-repeating-group" => DataModelLab.Heuristic,
        "2nf-partial-dependency" or "3nf-transitive-dependency" => DataModelLab.FromDeclaredDependencies,
        _ => DataModelLab.Structural,
    };
}
public sealed record DataModelReport(IReadOnlyList<ModelFinding> Findings, string? Notice, string Version);

/// <summary>
/// ADR 0055 §1: deterministic checks on the owner's data model. Structural rules and first normal form always run; second and third
/// normal form run only over dependencies the owner declared. Nothing is guessed and nothing is executed.
/// </summary>
public static partial class DataModelLab
{
    public const string Version = "data-model-v1";
    public const int MaxEntities = 20, MaxAttributes = 30, MaxRelationships = 40, MaxDependencies = 60, MaxDependencySide = 10;
    public const string Structural = "structural", Heuristic = "heuristic", FromDeclaredDependencies = "from-declared-dependencies";
    public const string NoDependencies = "Normal form beyond 1NF can't be checked without your dependencies.";

    [GeneratedRegex(@"^(.*?)_?\d+$")] private static partial Regex Numbered();

    public static DataModelReport Check(DataModel model)
    {
        Guard.Require(model.Entities is { Count: >= 1 and <= MaxEntities }, 400, $"Give between 1 and {MaxEntities} entities.");
        Guard.Require(model.Relationships.Count <= MaxRelationships, 400, $"Give at most {MaxRelationships} relationships.");
        Guard.Require((model.Dependencies?.Count ?? 0) <= MaxDependencies, 400, $"Give at most {MaxDependencies} dependencies.");
        foreach (var e in model.Entities)
        {
            Guard.Require(!string.IsNullOrWhiteSpace(e.Name) && e.Name.Length <= 100, 400, "Every entity needs a name of at most 100 characters.");
            Guard.Require(e.Attributes.Count <= MaxAttributes, 400, $"An entity can have at most {MaxAttributes} attributes.");
            Guard.Require(e.Attributes.All(a => !string.IsNullOrWhiteSpace(a.Name) && a.Name.Length <= 100 && a.Key is null or "primary" or "foreign"),
                400, "Every attribute needs a name, and a key of primary, foreign or none.");
        }
        Guard.Require(model.Entities.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == model.Entities.Count, 400, "Entity names must be unique.");

        var entities = model.Entities.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        var findings = new List<ModelFinding>();
        foreach (var e in model.Entities)
        {
            if (!e.Attributes.Any(a => a.Key == "primary"))
                findings.Add(new("primary-key", e.Name, "This entity has no primary key."));
            foreach (var a in e.Attributes.Where(a => a.Key == "foreign"))
                if (a.References is null || !entities.TryGetValue(a.References, out var target))
                    findings.Add(new("foreign-key", e.Name, $"{a.Name} references an entity that doesn't exist."));
                else if (!target.Attributes.Any(t => t.Key == "primary"))
                    findings.Add(new("foreign-key", e.Name, $"{a.Name} references {target.Name}, which has no primary key."));
            // 1NF: a repeating group shows as numbered copies of one attribute (phone1, phone2, …).
            foreach (var group in e.Attributes.Select(a => Numbered().Match(a.Name)).Where(m => m.Success && m.Groups[1].Value.Length > 0)
                         .GroupBy(m => m.Groups[1].Value, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() >= 2))
                findings.Add(new("1nf-repeating-group", e.Name, $"{string.Join(", ", group.Select(m => m.Value))} repeat one attribute; move it to its own table."));
        }
        foreach (var r in model.Relationships)
        {
            var label = $"{r.From} – {r.To}";
            if (!entities.ContainsKey(r.From) || !entities.ContainsKey(r.To))
            { findings.Add(new("relationship", label, "This relationship joins an entity that doesn't exist.")); continue; }
            if (r.FromCardinality is not ("one" or "many") || r.ToCardinality is not ("one" or "many"))
                findings.Add(new("cardinality", label, "Give the cardinality at both ends: one or many."));
            else if (r is { FromCardinality: "many", ToCardinality: "many" } && (r.Via is null || !entities.ContainsKey(r.Via)))
                findings.Add(new("many-to-many", label, "A many-to-many relationship needs a junction entity."));
        }

        if (model.Dependencies is not { Count: > 0 } dependencies) return new(findings, NoDependencies, Version);
        foreach (var d in dependencies)
        {
            Guard.Require(entities.TryGetValue(d.Entity, out var entity), 400, "A dependency names an entity that doesn't exist.");
            var names = entity!.Attributes.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Guard.Require(d.Determinant.Count <= MaxDependencySide && d.Dependent.Count <= MaxDependencySide, 400,
                $"Each side of a dependency can name at most {MaxDependencySide} attributes.");
            Guard.Require(d.Determinant.Count >= 1 && d.Dependent.Count >= 1 && d.Determinant.Concat(d.Dependent).All(names.Contains), 400,
                "A dependency must use the entity's own attributes on both sides.");
            var key = entity.Attributes.Where(a => a.Key == "primary").Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (key.Count == 0) continue;                                                     // already reported as a missing key
            var determinant = d.Determinant.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var nonKeyDependents = d.Dependent.Where(x => !key.Contains(x)).ToArray();
            if (nonKeyDependents.Length == 0) continue;
            if (determinant.IsProperSubsetOf(key))
                findings.Add(new("2nf-partial-dependency", entity.Name,
                    $"{string.Join(", ", nonKeyDependents)} depend on part of the key ({string.Join(", ", d.Determinant)})."));
            else if (!determinant.IsSupersetOf(key) && !determinant.Overlaps(key))
                findings.Add(new("3nf-transitive-dependency", entity.Name,
                    $"{string.Join(", ", nonKeyDependents)} depend on {string.Join(", ", d.Determinant)}, which isn't the key."));
        }
        return new(findings, null, Version);
    }
}
