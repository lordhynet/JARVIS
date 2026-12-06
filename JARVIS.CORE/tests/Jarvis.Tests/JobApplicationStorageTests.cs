using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0057 slice 3a: job application storage. Applications on memory and PostgreSQL: one application per request id, the 1,000 cap on live
// applications, status moves recorded with their times (and invalid moves refused), soft deletion, staged reads inside a transaction,
// rollback, export and erasure. No routes.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Job_applications_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using (var host = new PostgresApiFactory(database.ConnectionString)) await JobApplicationStorageTests.Exercise(host.Services);
        // After a restart, a saved application reads back with its history and links (a fresh database: the exercise ends by erasing).
        await using var second = await TestDatabase.CreateAsync();
        using var restarted = new PostgresApiFactory(second.ConnectionString);
        var tx = restarted.Services.GetRequiredService<ICoreTransaction>();
        var saved = JobApplicationStorageTests.Linked();
        await tx.ExecuteAsync(async w => { await w.SaveJobApplicationAsync(saved); return 0; });
        using var again = new PostgresApiFactory(second.ConnectionString);
        var read = await again.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadJobApplicationAsync(JobApplications.OwnerScope, saved.Id));
        Assert.Equal((saved.Link, saved.Contact, saved.Notes, saved.NextFollowUp), (read!.Link, read.Contact, read.Notes, read.NextFollowUp));
        Assert.Equal(saved.History, read.History.ToArray());
        Assert.Equal(saved.InterviewRecordIds, read.InterviewRecordIds!.ToArray());
    }
}

public sealed class JobApplicationStorageTests
{
    private const string Owner = JobApplications.OwnerScope;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T16:30Z");
    private static readonly Guid Goal = Guid.Parse("7d3f0c1e-2a44-4b51-9a3e-5c6d7e8f9a01");
    internal static JobApplication New(string company = "Acme", Guid? request = null) =>
        JobApplications.Create(Guid.NewGuid(), request ?? Guid.NewGuid(), Goal, company, "Backend engineer", JobApplicationLimits.Interested, Now);
    internal static JobApplication Linked() => New("Linked") with
    {
        Link = "https://jobs.example.com/acme/123", Contact = "Sam Rivera", Notes = "Referred by a friend.", NextFollowUp = new DateOnly(2026, 12, 12),
        InterviewRecordIds = [Guid.NewGuid(), Guid.NewGuid()],
    };

    [Fact]
    public async Task Job_applications_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>();
        Task<T> Do<T>(Func<ICoreTransactionWrites, Task<T>> f) => tx.ExecuteAsync(f);
        Task Save(JobApplication a) => Do(async w => { await w.SaveJobApplicationAsync(a); return 0; });
        async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

        var acme = New(); await Save(acme);
        Assert.Equal("Acme", (await Do(w => w.ReadJobApplicationByRequestAsync(Owner, acme.RequestId)))!.Company);
        Assert.Equal(409, await Status(() => Save(New("Other") with { RequestId = acme.RequestId })));            // one application per request id

        // Status moves: forward along the pipeline, each recorded; the applied date is set on the move to applied.
        var applied = JobApplications.Move(acme, JobApplicationLimits.Applied, Now.AddDays(1)); await Save(applied);
        var interviewing = JobApplications.Move(applied, JobApplicationLimits.Interviewing, Now.AddDays(5)); await Save(interviewing);
        var read = (await Do(w => w.ReadJobApplicationAsync(Owner, acme.Id)))!;
        Assert.Equal(["interested", "applied", "interviewing"], read.History.Select(h => h.Status).ToArray());
        Assert.Equal([Now, Now.AddDays(1), Now.AddDays(5)], read.History.Select(h => h.At).ToArray());
        Assert.Equal((3, new DateOnly(2026, 12, 6)), (read.Revision, read.AppliedOn!.Value));

        // Soft deletion keeps the id and request id; a deleted application can't move.
        await Save(read with { DeletedAt = Now, Revision = 4 });
        Assert.NotNull((await Do(w => w.ReadJobApplicationAsync(Owner, acme.Id)))!.DeletedAt);
        Assert.Equal(404, Assert.Throws<DomainException>(() => JobApplications.Move(read with { DeletedAt = Now }, JobApplicationLimits.Offer, Now)).StatusCode);
        Assert.Equal(409, await Status(() => Save(New() with { RequestId = acme.RequestId })));

        // Inside one transaction a staged application is read back and listed; a failure afterwards writes nothing.
        var staged = New("Staged");
        var seen = await Assert.ThrowsAsync<InvalidOperationException>(() => Do<int>(async w =>
        {
            await w.SaveJobApplicationAsync(staged);
            var found = await w.ReadJobApplicationByRequestAsync(Owner, staged.RequestId);
            var count = (await w.ListJobApplicationsAsync(Owner)).Count;
            throw new InvalidOperationException($"{found?.Company}:{count}");
        }));
        Assert.Equal("Staged:2", seen.Message);
        Assert.Null(await Do(w => w.ReadJobApplicationAsync(Owner, staged.Id)));

        // The cap counts live applications: 1,000, and a deleted one frees a place.
        await Do(async w => { for (var i = 0; i < JobApplicationLimits.Applications - 1; i++) await w.SaveJobApplicationAsync(New($"Company {i}")); return 0; });
        var last = New("Last"); await Save(last);
        Assert.Equal(409, await Status(() => Save(New("Over"))));
        await Save(last with { DeletedAt = Now, Revision = 2 });
        await Save(New("Room again"));

        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = await privacy.ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal(JobApplicationLimits.Applications + 2, exported.JobApplications!.Count);                // live, plus the two deleted
        Assert.Contains(exported.JobApplications, a => a.Id == acme.Id && a.History.Count == 3);
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).JobApplications);
    }

    [Fact]
    public void Status_moves_go_forward_or_end()
    {
        Assert.True(JobApplications.CanMove("interested", "applied"));
        Assert.True(JobApplications.CanMove("applied", "interviewing"));                                   // a step may be skipped
        Assert.True(JobApplications.CanMove("interviewing", "rejected"));
        Assert.True(JobApplications.CanMove("offer", "withdrawn"));
        Assert.False(JobApplications.CanMove("interviewing", "applied"));                                  // never backwards
        Assert.False(JobApplications.CanMove("applied", "applied"));
        Assert.False(JobApplications.CanMove("rejected", "interviewing"));                                 // rejected and withdrawn are final
        Assert.False(JobApplications.CanMove("withdrawn", "applied"));
        Assert.False(JobApplications.CanMove("offer", "interviewing"));
        Assert.False(JobApplications.CanMove("applied", "hired"));
        Assert.Equal(409, Assert.Throws<DomainException>(() => JobApplications.Move(New(), "interested", Now)).StatusCode);
    }

    [Fact]
    public void Applications_are_validated()
    {
        static int Status(Action a) => Assert.Throws<DomainException>(a).StatusCode;
        var a = Linked();
        JobApplications.Validate(a);
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Company = new string('c', 121) })));
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Role = " " })));
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { GoalId = Guid.Empty })));
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Link = "http://jobs.example.com/1" })));              // https only
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Link = "https://user:pw@jobs.example.com/1" })));
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Link = "https://jobs.example.com/" + new string('x', 500) })));
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Contact = "sam@example.com" })));                    // no email
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Contact = "Sam +44 7700 900123" })));                 // no phone
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Notes = new string('n', 2_001) })));
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Status = "hired" })));
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { Status = "applied" })));                            // history must end with it
        Assert.Equal(400, Status(() => JobApplications.Validate(a with { InterviewRecordIds = Enumerable.Range(0, 21).Select(_ => Guid.NewGuid()).ToArray() })));
        JobApplications.Validate(a with { Contact = "Sam Rivera (recruiter)" });
    }
}
