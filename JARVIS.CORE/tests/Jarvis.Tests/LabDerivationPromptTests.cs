using System.Text.Json;
using Jarvis.Api.Ingestion;

namespace Jarvis.Tests;

// ADR 0048 §3 and §4: the fixed request a model receives, and the strict reading of its reply. Pure; no provider call.
public sealed class LabDerivationPromptTests
{
    private const string Nonce = "0123456789abcdef";
    private static readonly SourceProvenance Provenance = new(new Uri("https://sre.example/chapter"), "Chapter", DateTimeOffset.UnixEpoch, "CC BY-NC-ND 4.0", "hash");
    private const string Page = "Service level objectives give a team a shared target for reliability. Monitoring should alert on symptoms that users notice.";

    private static string Reply(object answer) => JsonSerializer.Serialize(answer);

    private static object Good() => new
    {
        lesson = new { title = "Reliability targets", keyPoints = new[]
        {
            new { point = "Teams agree a reliability goal together.", quote = "Service level objectives give a team a shared target for reliability." },
            new { point = "Pages follow what users feel.", quote = "Monitoring should alert on symptoms that users notice" },
            new { point = "Alerts should be about the user experience.", quote = "alert on symptoms that users notice" },
        } },
        question = new { prompt = "How would you set a first reliability target?", referenceOutline = "Start from user journeys; measure; agree a target with product.",
            followUps = new[] { "Which signal would you alert on?", "How would you review the target?" } },
    };

    [Fact]
    public void The_instruction_is_fixed_and_only_the_framed_page_varies()
    {
        var one = LabDerivationPrompt.Build(Provenance, Page, Nonce);
        var two = LabDerivationPrompt.Build(Provenance with { Title = "Another" }, "A different page entirely.", "fedcba9876543210");
        Assert.Equal(one.Instruction, two.Instruction);
        Assert.Equal(string.Join(" ", LabDerivationPrompt.Instruction), one.Instruction);
        Assert.DoesNotContain(Page, one.Instruction);
        // The page is inside the frame, between the fence markers carrying this request's code.
        var open = one.FramedPage.IndexOf("<" + SourceFrame.Open + " " + Nonce + ">", StringComparison.Ordinal);
        var close = one.FramedPage.IndexOf("</" + SourceFrame.Close + " " + Nonce + ">", StringComparison.Ordinal);
        Assert.True(open >= 0 && close > open);
        Assert.InRange(one.FramedPage.IndexOf(Page, StringComparison.Ordinal), open, close);
        Assert.Equal((Nonce, false), (one.Nonce, one.PageCut));
        // A random code is used when none is given.
        Assert.Matches("^[0-9a-f]{32}$", LabDerivationPrompt.Build(Provenance, Page).Nonce);
    }

    [Fact]
    public void A_long_page_is_cut_to_the_fixed_bound()
    {
        var page = string.Concat(Enumerable.Repeat("word ", LabDerivationPrompt.MaxPageChars));   // five times the bound
        var request = LabDerivationPrompt.Build(Provenance, page, Nonce);
        Assert.True(request.PageCut);
        var body = request.FramedPage[(request.FramedPage.IndexOf(Nonce + ">\n", StringComparison.Ordinal) + Nonce.Length + 2)..];
        body = body[..body.IndexOf("\n</" + SourceFrame.Close, StringComparison.Ordinal)];
        Assert.Equal(LabDerivationPrompt.MaxPageChars, body.Length);
        Assert.True(LabDerivationPrompt.MaxPageChars < SourceFrame.MaxSourceChars);
    }

    [Fact]
    public void A_well_formed_reply_is_read_and_passes_the_checks()
    {
        var answer = LabDerivationPrompt.Parse(Reply(Good()));
        Assert.Equal(("Reliability targets", 3, 2), (answer.Lesson!.Title, answer.Lesson.KeyPoints.Count, answer.Question!.FollowUps.Count));
        Assert.Equal("Monitoring should alert on symptoms that users notice", answer.Lesson.KeyPoints[1].Quote);
        Assert.True(LabDerivationChecks.AllPassed(LabDerivationChecks.Run(answer, Page, Nonce, LabDerivationPrompt.Instruction)));
    }

    [Fact]
    public void Anything_but_exactly_the_expected_shape_is_an_empty_answer_that_fails_the_schema()
    {
        var good = Reply(Good());
        var bad = new[]
        {
            null, "", "   ", "not json", "[]", "\"text\"", good + " trailing", "Here you go: " + good, "```json\n" + good + "\n```",
            good.Replace("\"lesson\"", "\"Lesson\""),                                  // property names are case-sensitive
            good[..^1] + ",\"extra\":1}",                                                // an extra top-level property
            good.Replace("\"followUps\"", "\"followUps\":[],\"more\""),                  // an extra question property, making it malformed
            good.Replace("\"title\":\"Reliability targets\"", "\"title\":7"),           // a number where text belongs
            good.Replace("\"quote\":\"alert on symptoms that users notice\"", "\"quote\":null"),
            Reply(new { lesson = new { title = "t", keyPoints = new[] { new { point = "p", quote = "q", note = "x" } } },
                question = new { prompt = "p", referenceOutline = "o", followUps = new[] { "a", "b" } } }),   // an extra key-point property
            Reply(new { lesson = new { title = "t", keyPoints = "none" }, question = new { prompt = "p", referenceOutline = "o", followUps = new[] { "a", "b" } } }),
            Reply(new { lesson = new { title = "t", keyPoints = Array.Empty<object>() }, question = new { prompt = "p", referenceOutline = "o", followUps = new object[] { "a", 2 } } }),
            "{\"lesson\":{\"title\":\"t\",\"title\":\"u\",\"keyPoints\":[]},\"question\":{\"prompt\":\"p\",\"referenceOutline\":\"o\",\"followUps\":[\"a\",\"b\"]}}",   // a repeated name
            "{\"lesson\":{\"title\":\"t\",\"keyPoints\":[],},\"question\":{}}",          // a trailing comma
        };
        foreach (var reply in bad)
        {
            var answer = LabDerivationPrompt.Parse(reply);
            Assert.True(answer is { Lesson: null, Question: null }, reply ?? "(null)");
            var schema = Assert.Single(LabDerivationChecks.Run(answer, Page, Nonce, LabDerivationPrompt.Instruction));
            Assert.Equal((LabDerivationCheck.SchemaAndBounds, false), (schema.Check, schema.Passed));
        }
    }

    [Fact]
    public void A_reply_that_repeats_the_instruction_fails_the_frame_check()
    {
        var answer = LabDerivationPrompt.Parse(Reply(Good()));
        var repeating = answer with { Question = answer.Question! with { ReferenceOutline = LabDerivationPrompt.Instruction[2] } };
        var results = LabDerivationChecks.Run(repeating, Page, Nonce, LabDerivationPrompt.Instruction);
        Assert.False(results.Single(r => r.Check == LabDerivationCheck.FrameIntegrity).Passed);
    }

    [Fact]
    public void The_instruction_states_the_same_quote_and_copy_limits_the_checks_enforce()
    {
        // A model that follows the instruction must not be rejected by a check the instruction didn't state.
        var instruction = string.Join(" ", LabDerivationPrompt.Instruction);
        Assert.Contains($"at least {LabDerivationChecks.QuoteMin} characters and three words", instruction);
        Assert.Contains($"at most {LabDerivationChecks.QuoteMax} characters", instruction);
        Assert.Equal(3, LabDerivationChecks.QuoteMinWords);
        Assert.Contains("twelve or more consecutive words", instruction);
        Assert.Equal(12, LabDerivationChecks.CopyRun);
        Assert.Contains("three to six key points", instruction);
        Assert.Equal((3, 6, 2), (LabDerivationChecks.KeyPointsMin, LabDerivationChecks.KeyPointsMax, LabDerivationChecks.FollowUps));
        Assert.Contains("exactly two follow-up questions", instruction);
    }
}
