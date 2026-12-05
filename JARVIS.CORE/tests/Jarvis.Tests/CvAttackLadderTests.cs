using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// ADR 0057 slice 1 (ladder): the fixed challenges for one CV claim, built deterministically from its own words.
public sealed class CvAttackLadderTests
{
    private static string[] Rungs(string claim) => CvAttackLadder.For(claim).Select(c => c.Rung).ToArray();

    [Fact]
    public void A_claim_with_a_technology_and_a_number_gets_every_rung()
    {
        var ladder = CvAttackLadder.For("Built a RabbitMQ payment pipeline handling 2 million transactions per day");
        Assert.Equal(["scope", "decision", "technology", "measurement", "failure", "contribution"], ladder.Select(c => c.Rung));
        Assert.Equal("Why RabbitMQ and not Kafka?", ladder[2].Question);
        Assert.Equal("How was 2 million measured, and over what period?", ladder[3].Question);
        Assert.Contains("'Built a RabbitMQ payment pipeline handling 2 million transactions per day'", ladder[0].Question);
    }

    [Fact]
    public void Technology_and_measurement_rungs_appear_only_when_the_claim_warrants_them()
    {
        Assert.Equal(["scope", "decision", "failure", "contribution"], Rungs("Led the migration of the settlement service"));
        Assert.Equal(["scope", "decision", "measurement", "failure", "contribution"], Rungs("Kept availability at 99.9% for the API"));
        Assert.Equal(["scope", "decision", "technology", "failure", "contribution"], Rungs("Introduced Redis caching for quotes"));
        Assert.Equal("How was 99.9% measured, and over what period?", CvAttackLadder.For("Kept availability at 99.9% for the API")[2].Question);
    }

    [Fact]
    public void Technologies_match_whole_words_and_only_the_first_listed_one_is_asked()
    {
        Assert.DoesNotContain("technology", Rungs("Wrote a Kafkaesque onboarding document"));
        Assert.Equal("Why Kafka and not RabbitMQ?", CvAttackLadder.For("Moved events from kafka to SQS").Single(c => c.Rung == "technology").Question);
        Assert.Single(CvAttackLadder.For("Used RabbitMQ and Redis together"), c => c.Rung == "technology");
    }

    [Fact]
    public void The_claim_is_required_and_bounded()
    {
        Assert.Equal(400, Assert.Throws<DomainException>(() => CvAttackLadder.For("  ")).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => CvAttackLadder.For(new string('x', 401))).StatusCode);
        Assert.Equal(4, CvAttackLadder.For(new string('x', 400)).Count);
    }

    [Fact]
    public void The_same_claim_always_gives_the_same_ladder() =>
        Assert.Equal(CvAttackLadder.For("Scaled gRPC services to 40k RPS"), CvAttackLadder.For("Scaled gRPC services to 40k RPS"));
}
