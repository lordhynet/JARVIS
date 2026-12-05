using System.Text.RegularExpressions;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Coaching;

/// <summary>One challenge on a CV claim: which rung it is, and the question, quoting the claim's own words.</summary>
public sealed record CvChallenge(string Rung, string Question);

/// <summary>
/// ADR 0057 §1: the fixed ladder of challenges for one saved CV claim (master requirements §5.5). Deterministic: built from the claim's
/// own text and fixed patterns, never from a model. The technology rung appears only when the claim names a listed technology, and the
/// measurement rung only when it contains a number.
/// </summary>
public static partial class CvAttackLadder
{
    public const string Version = "cv-attack-v1";
    public const int MaxClaimLength = 400;

    // Technologies a claim might name, with the alternative a challenger would raise. Matched as whole words, case-insensitively.
    private static readonly (string Name, string Alternative)[] Technologies =
    [
        ("RabbitMQ", "Kafka"), ("Kafka", "RabbitMQ"), ("PostgreSQL", "a document store"), ("SQL Server", "PostgreSQL"),
        ("MongoDB", "a relational database"), ("Redis", "an in-process cache"), ("Kubernetes", "a managed platform service"),
        ("gRPC", "REST"), ("GraphQL", "REST"), ("microservices", "a modular monolith"), ("event sourcing", "a state-based model"),
        ("Azure Service Bus", "Kafka"), ("SQS", "Kafka"), ("Elasticsearch", "the database's own full-text search"),
    ];

    [GeneratedRegex(@"\d[\d,.]*(?:\s*(?:%|percent\b|million\b|billion\b|ms\b|k\b|m\b|x\b))?", RegexOptions.IgnoreCase)] private static partial Regex Number();

    public static IReadOnlyList<CvChallenge> For(string claim)
    {
        var text = Guard.Text(claim, "CV claim", MaxClaimLength);
        var quoted = $"'{text}'";
        var ladder = new List<CvChallenge>
        {
            new("scope", $"In {quoted}, what exactly did your service own, and where did it stop?"),
            new("decision", $"In {quoted}, what decision did you personally make?"),
        };
        foreach (var (name, alternative) in Technologies)
            if (Regex.IsMatch(text, $@"(?<![\w-]){Regex.Escape(name)}(?![\w-])", RegexOptions.IgnoreCase))
            {
                ladder.Add(new("technology", $"Why {name} and not {alternative}?"));
                break;                                                                    // one technology rung per claim
            }
        if (Number().Match(text) is { Success: true } number)
            ladder.Add(new("measurement", $"How was {number.Value.Trim()} measured, and over what period?"));
        ladder.Add(new("failure", $"In {quoted}, what happens on a timeout or failure in that path?"));
        ladder.Add(new("contribution", "What was your part, compared with the team's?"));
        return ladder;
    }
}
