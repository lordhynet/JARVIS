using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Training;

public static class DrillCatalog
{
    public static IReadOnlyList<DrillModeInfo> Modes { get; } = new List<DrillModeInfo>
    {
        new(TrainingMode.RapidDrill, "Rapid drill", "One focused answer; aim for 20–40 seconds. Timing is a target, not a measurement."),
        new(TrainingMode.DeepDive, "Deep dive", "Answer a core question, then two follow-ups on the same concept."),
        new(TrainingMode.ExplainSimply, "Explain simply", "Teach a junior colleague using plain language and a limited analogy."),
        new(TrainingMode.ArchitectureChallenge, "Architecture challenge", "Clarify constraints, defend a design, then handle its failure paths."),
        new(TrainingMode.FailureInjection, "Failure injection", "Describe the normal path, then reason through an explicit injected failure."),
        new(TrainingMode.ProductionIncident, "Production incident", "Triage a fictional incident, propose bounded mitigation, and verify recovery."),
        new(TrainingMode.CodeReview, "Code review", "Review a concrete C# fragment, then propose a correction and tests. Code is not executed."),
        new(TrainingMode.RandomMixedInterview, "Mixed interview", "Three questions from different domains, shuffled once and saved for reliable resume."),
        new(TrainingMode.SpacedReview, "Spaced review", "Retrieve a currently due technical question using the shared Core schedule.")
    }.AsReadOnly();
    private static int Number(TrainingQuestion question) => int.Parse(question.Id.ToString("D")[24..], System.Globalization.CultureInfo.InvariantCulture);
    // Authored scenarios, keyed by question number. Each mode offers only the questions it has an authored scenario for.
    private static readonly HashSet<int> Architecture = [13, 14, 29, 30, 45, 61, 62, 78, 79, 94, 95, 113, 114];
    private static readonly Dictionary<int, string> Faults = new()
    {
        [3] = "The consumer dies immediately after its database commit but before acknowledgement.",
        [4] = "The broker accepts publication, then the relay dies before marking the outbox row sent.",
        [8] = "The server commits the command but the client never receives the response.",
        [11] = "The payment provider times out and currently offers neither status lookup nor a documented safe replay contract.",
        [14] = "The source device loses connectivity with buffered audio while the target is taking over.",
        [19] = "Service B's p99 latency rises from 50 ms to 4 seconds, every caller retries three times at once on timeout, and B's request queue keeps growing.",
        [20] = "The instance holding the job lock pauses for 40 seconds after its 30-second lock has expired. A second instance takes the lock and starts the job, then the first resumes and writes its results.",
        [36] = "Two address-changed events for one customer are delivered in reverse order, and the older event is processed last.",
        [43] = "The provider delivers the same payment-succeeded webhook three times within a minute, and the first delivery arrives before your own payment record has been committed.",
        [52] = "The payment succeeds and the stock is reserved, then the shipment service permanently rejects the order.",
        [86] = "A worker claims a job, starts it, and its process is killed part-way through without releasing the claim.",
        [99] = "Yesterday's partner file arrives a second time under the same name, now with two corrected rows for an earlier day.",
        [35] = "The profile write commits on the primary, and the next page read goes to a replica that is two seconds behind.",
        [51] = "The dependency starts timing out every call after 10 seconds, and 200 new callers a second keep waiting on it.",
        [59] = "The provider accepts the refund for the shipped item, your service crashes before recording it, and a support agent then retries the refund.",
        [69] = "The downstream API slows from 50 ms to 2 seconds a call while the queue keeps delivering 500 events a second.",
        [70] = "Two support agents load version 7 of the same customer record and both save their changes within a second of each other.",
        [93] = "A card payment is authorised and shown as available, the merchant withdraws it, and the authorisation then expires without being captured."
    };
    private static readonly Dictionary<int, string> Incidents = new()
    {
        [9] = "Fictional incident: old application instances report a missing-column error during a mixed-version schema rollout.",
        [10] = "Fictional incident: after a release, p95 API latency rises from 100 ms to 1,800 ms and timeouts increase. Temporal correlation alone does not establish the cause.",
        [25] = "Fictional incident: the on-call engineer was paged eleven times overnight for CPU above 90 percent, each alert cleared within five minutes, and a real rise in checkout errors at 03:00 went unnoticed among them.",
        [58] = "Fictional incident: some users report that checkout takes over 10 seconds, while the dashboard of average API latency looks normal.",
        [71] = "Fictional incident: under peak load the API returns timeouts while waiting for a database connection from its pool, although database CPU stays below 20 percent.",
        [75] = "Fictional incident: under peak load the order service's containers restart repeatedly with OOMKilled, although memory looked stable in a short load test.",
        [85] = "Fictional incident: the cache entry for a popular product page expires at peak time, and database load jumps to many times normal for several minutes, slowing every endpoint.",
        [110] = "Fictional incident: after a deployment, the new API pods sit in CrashLoopBackOff while some old pods still serve traffic.",
        [18] = "Fictional incident: after a release, garbage collection pauses on the busiest endpoint grow, p99 latency doubles and CPU climbs, while traffic is unchanged.",
        [57] = "Fictional incident: a 20-second database failover makes every instance fail its liveness check, and the orchestrator restarts all of them at once.",
        [109] = "Fictional incident: a faulty release burns 60 percent of the month's error budget in one afternoon, a week before a planned launch."
    };
    private static readonly Dictionary<int, string> Fragments = new()
    {
        [1] = "// Review fragment; client is a shared HttpClient.\npublic IActionResult Read() {\n    var first = client.GetStringAsync(\"https://provider.example/a\").Result;\n    var second = client.GetStringAsync(\"https://provider.example/b\").Result;\n    return Ok(new { first, second });\n}",
        [2] = "// Poller is registered as a singleton hosted service.\nclass Poller(AppDbContext db) : BackgroundService {\n    protected override async Task ExecuteAsync(CancellationToken stop) {\n        while (!stop.IsCancellationRequested) {\n            await db.SaveChangesAsync(stop);\n            await Task.Delay(1000, stop);\n        }\n    }\n}",
        [5] = "// Two requests can execute this fragment concurrently.\nvar account = await db.Accounts.FindAsync(accountId);\nif (account.Balance >= amount) {\n    account.Balance -= amount;\n    await db.SaveChangesAsync();\n}",
        [7] = "[Authorize]\n[HttpGet(\"orders/{id}\")]\npublic async Task<IActionResult> Get(Guid id) {\n    var order = await db.Orders.FindAsync(id);\n    return order is null ? NotFound() : Ok(order);\n}",
        [17] = "[HttpGet(\"report\")]\npublic async Task<IActionResult> Report(CancellationToken cancellationToken) {\n    var rows = await db.Orders.Where(o => o.Open).ToListAsync();\n    var rate = await http.GetStringAsync(\"https://rates.example/today\");\n    return Ok(Build(rows, rate));\n}",
        [33] = "public async Task<string> ReadBothAsync(string path, Uri uri) {\n    var file = File.OpenRead(path);\n    var response = await http.GetAsync(uri);\n    var body = await response.Content.ReadAsStringAsync();\n    var text = await new StreamReader(file).ReadToEndAsync();\n    file.Dispose();\n    response.Dispose();\n    return text + body;\n}",
        [37] = "// Runs for the page that lists recent orders.\nvar orders = await db.Orders.OrderByDescending(o => o.PlacedAt).Take(50).ToListAsync();\nforeach (var order in orders)\n    order.Customer = await db.Customers.FindAsync(order.CustomerId);\nreturn orders;",
        [40] = "[HttpPut(\"users/{id}\")]\npublic async Task<IActionResult> Update(Guid id, [FromBody] User body) {\n    var user = await db.Users.FindAsync(id);\n    if (user is null) return NotFound();\n    mapper.Map(body, user); // copies every matching property\n    await db.SaveChangesAsync();\n    return NoContent();\n}",
        [50] = "// Called from a controller action and from a desktop button handler.\npublic string LoadName(int id) {\n    return repository.GetNameAsync(id).Result;\n}",
        [89] = "[HttpGet(\"search\")]\npublic async Task<IActionResult> Search(string term) {\n    var sql = \"SELECT id, name FROM products WHERE name LIKE '%\" + term + \"%'\";\n    var rows = await connection.QueryAsync<Product>(sql);\n    return Ok(rows);\n}",
        [34] = "public class Money {\n    public decimal Amount { get; init; }\n    public string Currency { get; init; } = \"\";\n}\n\nvar seen = new HashSet<Money> { new() { Amount = 10m, Currency = \"GBP\" } };\nvar found = seen.Contains(new Money { Amount = 10m, Currency = \"GBP\" });",
        [49] = "#nullable enable\npublic Customer? Find(string email) => customers.FirstOrDefault(c => c.Email == email);\n\npublic string Greeting(string email) {\n    var customer = Find(email)!;\n    return \"Hello \" + customer.Name;\n}",
        [66] = "// Read-only yearly report over many thousands of orders.\nvar orders = await db.Orders.Include(o => o.Lines).Where(o => o.Year == year).ToListAsync();\nreturn orders.Sum(o => o.Lines.Sum(l => l.Price * l.Quantity));",
        [67] = "var open = db.Orders.Where(o => o.Status == \"Open\");\nlogger.LogInformation(\"Open orders: {Count}\", open.Count());\nforeach (var order in open)\n    Notify(order);",
        [82] = "public Order? Load(Guid id) {\n    try {\n        return repository.Load(id);\n    } catch (Exception ex) {\n        logger.LogError(ex.Message);\n        return null;\n    }\n}",
        [83] = "public bool IsDueForRenewal(Subscription s) =>\n    s.RenewsOn == DateOnly.FromDateTime(DateTime.Now.AddDays(1));\n\n[Fact]\npublic void Due_tomorrow() {\n    var s = new Subscription { RenewsOn = DateOnly.FromDateTime(DateTime.Now.AddDays(1)) };\n    Assert.True(service.IsDueForRenewal(s));\n}"
    };
    public static bool Supports(TrainingMode mode, TrainingQuestion question) => mode switch
    {
        TrainingMode.ArchitectureChallenge => Architecture.Contains(Number(question)),
        TrainingMode.FailureInjection => Faults.ContainsKey(Number(question)),
        TrainingMode.ProductionIncident => Incidents.ContainsKey(Number(question)),
        TrainingMode.CodeReview => Fragments.ContainsKey(Number(question)),
        _ => Enum.IsDefined(mode)
    };
    public static IReadOnlyList<TrainingDrillStep> Build(TrainingMode mode, IReadOnlyList<TrainingQuestion> questions)
    {
        var result = new List<TrainingDrillStep>(); var q = questions[0];
        void Add(string title, string task, string? code = null, int? seconds = null, TrainingQuestion? question = null)
        {
            var source = question ?? q;
            result.Add(new(result.Count, source.Id, source.Version, title, task, source.Reference, source.SourceUrl, code, seconds));
        }
        switch (mode)
        {
            case TrainingMode.DeepDive:
                Add(q.Title, q.Prompt);
                foreach (var followUp in q.FollowUps.Take(2)) Add("Follow-up " + result.Count, q.Prompt + "\nNow focus on: " + followUp);
                break;
            case TrainingMode.ExplainSimply:
                Add("Teach the concept", q.Prompt + "\nExplain this to a junior colleague. Use plain language, one concrete example or analogy, and state where that analogy stops being accurate."); break;
            case TrainingMode.ArchitectureChallenge:
                Add("Requirements and constraints", q.Prompt + "\nFirst: ask clarifying questions and state assumptions. Separate requirements from design choices.");
                Add("Design and trade-offs", q.Prompt + "\nNow propose boundaries, data ownership and request/event flow. Defend one trade-off against an alternative.");
                Add("Failure and recovery", q.Prompt + "\nWalk through one dependency failure and recovery. Explain how you would detect incorrect or stale effects."); break;
            case TrainingMode.FailureInjection:
                Add("Normal path", q.Prompt + "\nFirst outline the normal state transitions and the point where the business effect becomes durable.");
                var fault = Faults[Number(q)];
                Add("Injected failure", "Fictional failure exercise: " + fault + "\nContext: " + q.Prompt + "\nWhat is known, what remains uncertain, and which recovery steps are safe? Explain how you prevent duplicate or stale effects."); break;
            case TrainingMode.ProductionIncident:
                var incident = Incidents[Number(q)];
                Add("Triage", incident + "\n" + q.Prompt + "\nIdentify impact, hypotheses, and the evidence you would collect before choosing a cause.");
                Add("Bounded mitigation", incident + "\nPropose a reversible, bounded mitigation. State its risks, approval boundary, rollback criteria and what you would avoid changing blindly.");
                Add("Verify and learn", incident + "\nHow will you verify recovery and data correctness? Identify evidence to retain and a concrete prevention or detection improvement."); break;
            case TrainingMode.CodeReview:
                var code = Fragments[Number(q)];
                Add("Review the fragment", q.Prompt + "\nReview the fragment below. Identify a concrete correctness or security risk, quote the relevant line, and explain the conditions that trigger it.", code);
                Add("Correct and verify", q.Prompt + "\nPropose corrected code or precise pseudocode and tests that reproduce the original risk. Explain a remaining trade-off. This is reasoning practice; the code will not be executed.", code); break;
            case TrainingMode.RandomMixedInterview:
                foreach (var item in questions) Add("Mixed: " + item.Title, item.Prompt, question: item); break;
            default:
                Add(q.Title, q.Prompt, seconds: mode == TrainingMode.RapidDrill ? 40 : null); break;
        }
        Guard.Require(result.Count is >= 1 and <= 3, 500, "Invalid authored drill shape.");
        return result;
    }
}
