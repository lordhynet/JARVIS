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
        ])),
        WithLimits(new("database-index", 1, "How a database index speeds up a lookup", "storage.index",
            "A book index lists each word once. A database index can be on several columns, must be kept up to date on every write, and only helps queries that can use it.",
        [
            new("Start with a book", "To find a topic in a long book, you can read every page, or look it up in the index at the back.",
                "Imagine finding one topic in a thick book. You could read every page, or check the index at the back.", ["Reader", "Index", "Page"], 0, 1, 8, true),
            new("The index points to the page", "The index is sorted, so you find the word quickly, then go straight to the page it names.",
                "Because the index is sorted, you find the word fast and it tells you which page to open.", ["Reader", "Index", "Page"], 1, 2, 8, true,
                "What happens to the index when a new chapter is added?"),
            new("Now use the technical names", "Without an index, a query may scan every row. With one, the database searches a sorted structure, often a B-tree, then reads the matching rows.",
                "In a database, a query without a usable index may scan every row. An index is a sorted structure, often a B-tree, that leads straight to the matching rows.", ["Query", "Index (B-tree)", "Table rows"], 0, 1, 10, false),
            new("Writes pay for it", "Every insert, update or delete must also update each index on the table. More indexes mean slower writes and more storage.",
                "The index is not free. Each write must update every index on the table, so indexes slow writes and take space.", ["Write", "Index (B-tree)", "Table rows"], 0, 1, 9, false,
                "Would you index a column that is written far more often than it is read?"),
            new("Check the plan", "Add an index for a measured slow query, then confirm with the query plan that the database actually uses it.",
                "Index for a query you have measured, and check the query plan to confirm the database uses the index.", ["Slow query", "Query plan", "Index used?"], 0, 1, 9, false)
        ])),
        WithLimits(new("rate-limiter", 1, "How a rate limiter protects a service", "traffic.rate-limit",
            "Tokens in a bucket explain one common method. Real limiters also choose what to count, share counts across servers, and decide what happens when that shared store fails.",
        [
            new("Start with a ticket bucket", "A ride hands out tickets from a bucket. A helper adds one ticket every few seconds, up to the bucket's size.",
                "Imagine a fairground ride. Each rider needs a ticket from a bucket, and a helper adds a ticket every few seconds.", ["Rider", "Ticket bucket", "Ride"], 0, 1, 8, true),
            new("Bursts, then a steady pace", "A full bucket lets a small group ride at once. After that, riders go only as fast as tickets are added.",
                "A full bucket lets a short burst through. Then riders can only go as fast as new tickets arrive.", ["Rider", "Ticket bucket", "Ride"], 1, 2, 8, true,
                "What should a rider be told when the bucket is empty?"),
            new("Now use the technical names", "A token bucket per caller, key or address allows short bursts up to a capacity and refills at a steady rate.",
                "In software this is a token bucket. Each caller has a bucket that allows a short burst, then refills at a steady rate.", ["Request", "Token bucket", "Service"], 0, 1, 9, false),
            new("Over the limit", "A request with no token gets 429 Too Many Requests, ideally with a Retry-After header saying when to try again.",
                "When there is no token, the service answers 429 Too Many Requests, ideally with a Retry-After time.", ["Request", "Token bucket", "429 + Retry-After"], 1, 2, 9, false),
            new("Many servers, one limit", "With several servers, counts live in a shared store with atomic updates, or each server keeps an approximate limit.",
                "With several servers, keep the counts in a shared store with atomic updates, or accept approximate limits on each server.", ["Server A", "Shared counts", "Server B"], 0, 1, 10, false,
                "Should requests pass or fail if the shared store is down?")
        ])),
        WithLimits(new("circuit-breaker", 1, "How a circuit breaker stops a failure spreading", "resilience.circuit-breaker",
            "A household fuse must be reset by hand. A software circuit breaker resets itself after a wait, uses thresholds you must tune, and doesn't fix the failing service.",
        [
            new("Start with a fuse", "When too much current flows, a fuse trips and cuts the circuit, so one fault doesn't damage the whole house.",
                "Imagine a fuse box. When a fault draws too much current, the fuse trips and cuts that circuit to protect the rest.", ["Appliance", "Fuse", "House wiring"], 0, 1, 8, true),
            new("Tripped means stop trying", "While the fuse is tripped, nothing on that circuit gets power until someone checks it and resets it.",
                "Once tripped, the circuit stays off until it is checked and reset.", ["Appliance", "Fuse", "House wiring"], 1, 2, 7, true),
            new("Now use the technical names", "A circuit breaker wraps calls to a dependency. After too many failures or timeouts in a window, it opens and fails calls at once.",
                "In software, a circuit breaker wraps calls to another service. After too many failures it opens, and calls fail straight away instead of waiting.", ["Caller", "Circuit breaker", "Dependency"], 0, 1, 9, false,
                "Why is failing fast better than waiting for every call to time out?"),
            new("Half-open, then closed", "After a wait, the breaker lets a few trial calls through. If they succeed it closes again; if not, it opens again.",
                "After a pause, the breaker goes half-open and lets a few trial calls through. Success closes it; failure opens it again.", ["Open", "Half-open", "Closed"], 0, 1, 9, false),
            new("Retries make it worse", "Retrying every failed call multiplies load on a struggling service. Limit retries, add backoff with jitter, and let the breaker stop the flood.",
                "Unlimited retries pile more load on a struggling service. Limit them, back off with random jitter, and let the breaker stop the flood.", ["Retries", "Circuit breaker", "Struggling service"], 0, 1, 10, false)
        ])),
        WithLimits(new("idempotency-key", 1, "How an idempotency key makes a retry safe", "reliability.idempotency",
            "A cloakroom ticket matches one coat. A real idempotency key must be stored durably with its result, tied to its owner, and refused when reused for different input.",
        [
            new("Start with a cloakroom", "You hand in a coat and get a numbered ticket. Showing the same ticket twice gets the same coat, not a second one.",
                "Imagine a cloakroom. Your numbered ticket always matches the same coat, however many times you show it.", ["Guest", "Ticket number", "One coat"], 0, 1, 8, true),
            new("Did they take my coat?", "If you walk away before hearing back, showing the same ticket again is safe: it can only ever match one coat.",
                "If you are unsure whether the attendant took your coat, asking again with the same ticket can't create a second coat.", ["Guest", "Ticket number", "One coat"], 1, 2, 8, true,
                "What should happen if someone shows your ticket number with a different coat?"),
            new("Now use the technical names", "A client sends a command with an idempotency key. The server stores the key with the result in the same durable write.",
                "In software, the client sends a command with an idempotency key. The server stores the key and the result together, durably.", ["Client", "Idempotency key", "Stored result"], 0, 1, 9, false),
            new("A retry returns the same result", "After a timeout, the client retries with the same key. The server finds it and returns the stored result instead of acting again.",
                "A timeout doesn't say whether the command ran. Retrying with the same key returns the stored result instead of doing the work twice.", ["Retry", "Idempotency key", "Stored result"], 0, 2, 9, false),
            new("Same key, different input", "Reusing a key with a different payload must be refused, not treated as a repeat. A cache in one process alone is lost on restart.",
                "If the same key arrives with different details, refuse it. And keep keys in durable storage, not only in one process's memory.", ["Different payload", "Key check", "Refused"], 0, 1, 10, false)
        ])),
        WithLimits(new("deadlock", 1, "Why two transactions can deadlock", "storage.deadlock",
            "Two people in a corridor can step aside. Databases instead detect the cycle and cancel one transaction, and real deadlocks can involve more than two transactions and many locks.",
        [
            new("Start with two keys", "Alice holds the shed key and needs the house key. Bob holds the house key and needs the shed key.",
                "Imagine Alice holding the shed key and waiting for the house key, while Bob holds the house key and waits for the shed key.", ["Alice", "Shed + house keys", "Bob"], 0, 1, 8, true),
            new("Neither can move", "Each waits for the other to let go first, so neither ever finishes.",
                "Each is waiting for the other, so neither can finish. That circle of waiting is a deadlock.", ["Alice", "Shed + house keys", "Bob"], 2, 0, 7, true,
                "How could they agree a rule so this never happens?"),
            new("Now use the technical names", "Transaction A locks row 1 then wants row 2. Transaction B locks row 2 then wants row 1. Each waits on a lock the other holds.",
                "In a database, transaction A locks row one and wants row two, while transaction B locks row two and wants row one.", ["Transaction A", "Row locks", "Transaction B"], 0, 1, 9, false),
            new("The database picks a victim", "The database detects the cycle and cancels one transaction so the other can continue. The cancelled one should be retried.",
                "The database notices the cycle and cancels one transaction. The application should retry the cancelled work.", ["Cycle found", "Cancel one", "Retry"], 0, 1, 9, false),
            new("Prevent it", "Take locks in the same order everywhere, keep transactions short and touch as few rows as you can.",
                "Take locks in the same order everywhere, keep transactions short, and touch as few rows as possible.", ["Same lock order", "Short transactions", "Fewer rows"], 0, 2, 9, false)
        ])),
        WithLimits(new("outbox", 1, "How an outbox closes the dual-write gap", "messaging.outbox",
            "A letter tray is one desk. A real outbox shares the database transaction with the business change, and its relay can still send an event twice, so receivers must handle repeats.",
        [
            new("Start with a letter tray", "A clerk files an order and also has to post a letter about it. Posting straight away risks filing without posting if they are interrupted.",
                "Imagine a clerk who must file an order and post a letter about it. If they're interrupted between the two, one can happen without the other.", ["Clerk", "Order file", "Post box"], 0, 1, 9, true),
            new("Put the letter in the out-tray", "The clerk files the order and puts the letter in the out-tray at the same moment. A runner later posts everything in the tray.",
                "Instead, the clerk files the order and drops the letter in the out-tray together. A runner posts whatever is in the tray.", ["Order + letter", "Out-tray", "Runner"], 0, 1, 9, true,
                "What if the runner posts a letter but is interrupted before marking it sent?"),
            new("Now use the technical names", "Saving to the database and publishing to a broker are two writes. A crash between them can lose the event or announce an order that wasn't saved.",
                "In software, committing an order and publishing an event are two separate writes. A failure between them leaves the two out of step.", ["Service", "Database", "Broker"], 0, 1, 9, false),
            new("One transaction, then relay", "Write the order and an outbox row in one database transaction. A relay reads the outbox and publishes each event to the broker.",
                "Write the order and an outbox row in the same transaction. A separate relay reads the outbox and publishes the events.", ["Order + outbox row", "Relay", "Broker"], 0, 1, 9, false),
            new("Repeats still happen", "If the relay publishes but fails before recording it, it publishes again. Consumers must be idempotent.",
                "The relay can publish an event twice, so the services that receive events must handle repeats safely.", ["Relay", "Broker", "Idempotent consumer"], 1, 2, 9, false)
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
            [("database-index", 1)] =
            [
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000006"), 1),   // Index with evidence
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000021"), 1),   // Pagination that stays fast
            ],
            [("rate-limiter", 1)] = [(Guid.Parse("735a3100-44bf-4f9b-8db5-000000000029"), 1)],   // A rate limiter
            [("circuit-breaker", 1)] =
            [
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000051"), 1),   // A circuit breaker
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000019"), 1),   // Retries that make it worse
            ],
            [("idempotency-key", 1)] =
            [
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000008"), 1),    // Idempotent command contract
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000011"), 1),   // Timeout is not failure
            ],
            [("deadlock", 1)] =
            [
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000038"), 1),   // Two transactions, one deadlock
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000005"), 1),    // Isolation under concurrency
            ],
            [("outbox", 1)] =
            [
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000004"), 1),    // The dual-write gap
                (Guid.Parse("735a3100-44bf-4f9b-8db5-000000000052"), 1),   // One order, three services
            ],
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
