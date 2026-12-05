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
    public const int MaxName = 100;
    // What a 2NF or 3NF finding proves: under the declared dependencies and the primary key, the determinant isn't a superkey and the
    // flagged attributes are in no candidate key those dependencies imply. A key that holds only through an undeclared dependency stays
    // unknown. Candidate keys are found from at most MaxKeyCandidates generated candidates per entity; past that, the entity is reported unknown.
    public const string DependencyNotice = "2NF and 3NF findings follow only from the dependencies you declared and your primary key. A key that holds only through a dependency you didn't declare stays unknown.";
    public const string KeysUnknown = "These entities have too many possible keys to check, so their 2NF and 3NF results are unknown:";
    // E197-3: the bound counts every candidate the search generates, including supersets skipped without a closure check.
    public const int MaxKeyCandidates = 4_096;
    // E217-1: JSON can omit or null any collection or member, whatever the C# annotations say, so every required collection and member
    // is checked before anything counts, projects or looks it up. Dependencies stay optional.
    private static void RequireShape(DataModel? model)
    {
        Guard.Require(model is not null && model.Entities is not null && model.Relationships is not null, 400, "Give the entities and the relationships.");
        Guard.Require(model!.Entities.All(e => e is not null && e.Attributes is not null && e.Attributes.All(a => a is not null)), 400,
            "Every entity needs a name and a list of attributes.");
        Guard.Require(model.Relationships.All(r => r is not null), 400, "Every relationship must name its entities.");
        Guard.Require(model.Dependencies is null || model.Dependencies.All(d => d is not null && d.Determinant is not null && d.Dependent is not null), 400,
            "Every dependency needs its entity, determinant and dependent attributes.");
    }

    private static bool Bounded(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= MaxName;

    // The attributes a set determines under the entity's declared dependencies plus key → everything (bounded: ≤ 30 attributes, ≤ 60 FDs).
    private static HashSet<string> Closure(IEnumerable<string> start, IReadOnlyList<(HashSet<string> From, string[] To)> fds)
    {
        var closure = start.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (from, to) in fds)
                if (from.IsSubsetOf(closure)) foreach (var x in to) changed |= closure.Add(x);
        }
        return closure;
    }

    [GeneratedRegex(@"^(.*?)_?\d+$")] private static partial Regex Numbered();

    public static DataModelReport Check(DataModel model)
    {
        RequireShape(model);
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
        // E197-2: every name that can reach a lookup or a finding is bounded first, and a refusal never echoes the input.
        Guard.Require(model.Entities.SelectMany(e => e.Attributes).All(a => a.References is null || Bounded(a.References)), 400,
            $"Every reference must name an entity in at most {MaxName} characters.");
        Guard.Require(model.Relationships.All(r => Bounded(r.From) && Bounded(r.To) && (r.Via is null || Bounded(r.Via)) &&
            (r.FromCardinality?.Length ?? 0) <= MaxName && (r.ToCardinality?.Length ?? 0) <= MaxName), 400,
            $"Every relationship must name its entities in at most {MaxName} characters.");
        Guard.Require((model.Dependencies ?? []).All(d => Bounded(d.Entity) && d.Determinant.Concat(d.Dependent).All(Bounded)), 400,
            $"Every dependency must name its entity and attributes in at most {MaxName} characters.");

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
        var keysByEntity = new Dictionary<string, IReadOnlyList<HashSet<string>>?>(StringComparer.OrdinalIgnoreCase);
        var unknown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            // E197-1: reason with the closure. A superkey determinant is never a violation, trivial dependents (already on the left)
            // are dropped, and an attribute is prime only when it belongs to a candidate key (a minimal superkey) implied by the declared
            // dependencies and the primary key. If those keys can't be worked out within the bound, the entity's result is unknown.
            var fds = dependencies.Where(x => string.Equals(x.Entity, entity.Name, StringComparison.OrdinalIgnoreCase))
                .Select(x => (From: x.Determinant.ToHashSet(StringComparer.OrdinalIgnoreCase), To: x.Dependent.ToArray()))
                .Append((From: key, To: names.ToArray())).ToArray();
            bool Superkey(IEnumerable<string> set) => Closure(set, fds).IsSupersetOf(names);
            var determinant = d.Determinant.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (Superkey(determinant)) continue;
            if (!keysByEntity.TryGetValue(entity.Name, out var candidates)) keysByEntity[entity.Name] = candidates = CandidateKeys(names, fds, out _);
            if (candidates is null) { unknown.Add(entity.Name); continue; }
            var prime = candidates.SelectMany(k => k).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var flagged = d.Dependent.Where(x => !determinant.Contains(x) && !prime.Contains(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (flagged.Length == 0) continue;
            if (candidates.Any(determinant.IsProperSubsetOf))
                findings.Add(new("2nf-partial-dependency", entity.Name,
                    $"{string.Join(", ", flagged)} depend on part of the key ({string.Join(", ", d.Determinant)})."));
            else
                findings.Add(new("3nf-transitive-dependency", entity.Name,
                    $"{string.Join(", ", flagged)} depend on {string.Join(", ", d.Determinant)}, which isn't a key."));
        }
        return new(findings, unknown.Count == 0 ? DependencyNotice
            : $"{DependencyNotice} {KeysUnknown} ({string.Join(", ", unknown.Order(StringComparer.OrdinalIgnoreCase))})", Version);
    }

    /// <summary>
    /// The candidate keys (minimal superkeys) implied by the dependencies, or null when finding them would take more than
    /// <see cref="MaxKeyCandidates"/> generated candidates (<paramref name="work"/> reports how many were generated). Attributes no nontrivial dependency determines are in every key; attributes that never
    /// determine anything are in none; subsets of the rest are tried by increasing size, skipping supersets of keys already found.
    /// </summary>
    public static IReadOnlyList<HashSet<string>>? CandidateKeys(HashSet<string> names, IReadOnlyList<(HashSet<string> From, string[] To)> fds, out int work)
    {
        work = 0;
        var determined = fds.SelectMany(f => f.To.Where(x => !f.From.Contains(x))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var determining = fds.SelectMany(f => f.From).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var core = names.Where(n => !determined.Contains(n)).ToArray();
        var middle = names.Where(n => determined.Contains(n) && determining.Contains(n)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var keys = new List<HashSet<string>>();
        for (var size = 0; size <= middle.Length; size++)
            foreach (var pick in Combinations(middle, size))
            {
                if (++work > MaxKeyCandidates) return null;                     // counted before any skip, so nothing bypasses it
                var candidate = core.Concat(pick).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (keys.Any(k => k.IsSubsetOf(candidate))) continue;
                if (Closure(candidate, fds).IsSupersetOf(names)) keys.Add(candidate);
            }
        return keys;
    }

    private static IEnumerable<string[]> Combinations(string[] items, int size, int start = 0)
    {
        if (size == 0) { yield return []; yield break; }
        for (var i = start; i <= items.Length - size; i++)
            foreach (var rest in Combinations(items, size - 1, i + 1)) yield return [items[i], .. rest];
    }
}
