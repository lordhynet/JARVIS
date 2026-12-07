using Jarvis.Contracts;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Lab;

// One JARVIS-owned teaching catalogue, usable by any programme. No AI/provider, state transition simulator, session,
// scheduler or second learning history. Return fresh arrays so a caller cannot change another caller's lesson.
public static class LabExplanationCatalog
{
    public static IReadOnlyList<LabExplanation> Build() =>
    [
        // Version 2 (ADR 0060): practice links added; playback and export are unchanged from version 1.
        WithLimits(new("message-queue", 2, "How a message queue works", "messaging.queue",
            "Real queues can process in parallel and deliver messages again. A shop's waiting line does not explain every delivery guarantee.",
        [
            new("Start with a shop", "A customer joins a waiting line before an assistant serves them.",
                "Imagine a busy shop. Customers wait in a line until an assistant is free.", ["Customer", "Waiting line", "Assistant"], 0, 1, 7, true),
            new("Work waits safely", "The assistant takes the next customer when ready. Arrivals and service can happen at different speeds.",
                "The line lets people arrive even while the assistant is busy. Work can wait.", ["Customer", "Waiting line", "Assistant"], 1, 2, 8, true,
                "What happens to the line if customers arrive faster than they are served?"),
            new("Now use the technical names", "A producer sends a message to a broker's queue. A worker receives it later.",
                "In software, a producer sends a message to a queue. A worker receives the message when ready.", ["Producer", "Queue / broker", "Worker"], 0, 1, 8, false),
            new("Receive, then acknowledge", "For an acknowledgement-based queue, successful processing is followed by an acknowledgement. Reliability depends on configuration.",
                "The worker processes the message, then acknowledges it. Durable storage and acknowledgement settings matter.", ["Producer", "Queue / broker", "Worker"], 1, 2, 9, false,
                "What if the worker finishes the work but crashes before acknowledging it?"),
            new("A retry can repeat delivery", "Without an acknowledgement, the broker may deliver the same message again. Delivery is not proof of a new business action.",
                "If the acknowledgement is lost, the message may arrive again. A repeated delivery must not cause a second payment.", ["Retry", "Queue / broker", "Worker"], 1, 2, 9, false),
            new("Protect the business action", "An idempotency key and an atomic check with the business write can make repeated processing safe. This diagram does not execute payments.",
                "Use a stable idempotency key and an atomic business write to handle repeats safely. This is an illustration, not a payment simulation.", ["Worker", "Key + write", "Recorded result"], 0, 1, 10, false)
        ])),
        // Version 2 (ADR 0060): a practice link added; playback and export are unchanged from version 1.
        WithLimits(new("web-request", 2, "What happens when you open a page", "web.request",
            "A restaurant analogy simplifies the journey. Networks add DNS, secure connections, many services and failure cases; one response may lead to more requests.",
        [
            new("Start with an order", "A diner asks a waiter for a meal. The waiter carries the request to the kitchen.",
                "Think of ordering a meal. You ask the waiter, who carries your order to the kitchen.", ["Diner", "Waiter", "Kitchen"], 0, 1, 8, true),
            new("The answer comes back", "The kitchen prepares an answer to that order. The waiter brings it back.",
                "The kitchen prepares the meal. The waiter brings the result back to you.", ["Diner", "Waiter", "Kitchen"], 2, 1, 7, true),
            new("Map it to a web request", "After address lookup and connection setup, a browser sends an HTTP request to a server.",
                "A browser finds the server and sets up a connection. It then sends an HTTP request.", ["Browser", "Network", "Server"], 0, 2, 8, false,
                "Does sending the request guarantee the server has completed it?"),
            new("The server responds", "The server checks the request and returns an HTTP response with a status and possibly content.",
                "The server checks the request and sends back a response. The status tells the browser what happened.", ["Browser", "Network", "Server"], 2, 0, 9, false),
            new("Showing the page", "The browser interprets the response. Images, scripts or data may require further requests. A timeout can leave the outcome unknown.",
                "The browser builds the page. It may ask for more files. If a request times out, its outcome may still be unknown.", ["Response", "Browser", "Page"], 0, 1, 9, false)
        ])),
        // Version 2 (ADR 0060): practice links added; playback and export are unchanged from version 1.
        WithLimits(new("cache", 2, "Why a cache makes some reads faster", "storage.cache",
            "A nearby copy helps only while it is suitable to use. Real caches have expiry, eviction, consistency and privacy rules; a cache is not automatically a backup.",
        [
            new("Keep a useful copy nearby", "A cook keeps a frequently used recipe on the worktop instead of finding the book every time.",
                "Imagine a cook keeping a favourite recipe on the worktop. The book stays on the shelf.", ["Cook", "Worktop copy", "Recipe book"], 2, 1, 8, true),
            new("Use the nearby copy", "If the copy is available and suitable, the cook reads it without fetching the book.",
                "When the nearby copy is usable, the cook can read it immediately.", ["Cook", "Worktop copy", "Recipe book"], 0, 1, 7, true,
                "What if someone changes the recipe in the book?"),
            new("A cache hit", "A client checks a cache. A usable cached value avoids an origin read for this request.",
                "In software, finding a usable value in the cache is called a cache hit.", ["Client", "Cache", "Origin"], 1, 0, 7, false),
            new("A cache miss", "If no usable cached value exists, the system reads the origin. An allowed result can then populate the cache.",
                "On a cache miss, read from the origin. A suitable result can be saved in the cache for later.", ["Client", "Cache", "Origin"], 2, 1, 9, false),
            new("Copies can become stale", "Expiry and invalidation rules limit stale data. Authorisation and scope must still be checked; private values must not cross users.",
                "Copies can become stale. Set expiry and invalidation rules, and never share a private user's cached value with another user.", ["Changed origin", "Invalidate / expire", "Fresh read"], 0, 1, 10, false)
        ]))
    ];

    // ADR 0060: hand-chosen links from a lesson version to existing question versions. No inference, tags or model. Changing a
    // link means a new lesson version.
    private static readonly IReadOnlyDictionary<(string Id, int Version), (Guid Question, int Version)[]> PracticeLinks =
        new Dictionary<(string, int), (Guid, int)[]>
        {
            [("message-queue", 2)] =
            [
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000003"), 1),   // Acknowledgement is not exactly once
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000045"), 1),   // A queue between services
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000008"), 1),   // Idempotent command contract
            ],
            [("web-request", 2)] = [(Guid.Parse("735a3100-44bf-4f9b-8db5-000000000065"), 1)],   // From address bar to page
            [("cache", 2)] = [(Guid.Parse("735a3100-44bf-4f9b-8db5-000000000030"), 1)],   // A cache that doesn't lie
        };

    // The qualification is part of the scene sequence, so it cannot disappear in an exported video or narration.
    private static LabExplanation WithLimits(LabExplanation lesson) => lesson with
    {
        Scenes = [.. lesson.Scenes, new("Where this analogy stops", lesson.AnalogyLimit, lesson.AnalogyLimit,
            ["Everyday example", "Technical flow", "Limits"], 0, 2, 12, false)],
        Practice = Practice(lesson.Id, lesson.Version),
    };

    // Resolves each link against the question bank; a missing or re-versioned question throws, so the catalogue tests fail.
    private static LabExplanationPractice[] Practice(string id, int version) =>
        PracticeLinks.TryGetValue((id, version), out var links)
            ? [.. links.Select(link =>
            {
                var question = QuestionBank.All.Single(q => q.Id == link.Question && q.Version == link.Version);
                return new LabExplanationPractice(question.Id, question.Version, question.Title, question.Domain.ToString());
            })]
            : [];
}
