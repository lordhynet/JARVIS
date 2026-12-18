using Jarvis.Api.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jarvis.Tests;

// #404: every value in a refusal line comes from a fixed set, and the level follows the status.
public sealed class RequestFailureLogValueTests
{
    [Theory]
    [InlineData(401, LogLevel.Information, "unauthenticated")]
    [InlineData(404, LogLevel.Information, "not_found")]
    [InlineData(409, LogLevel.Warning, "conflict")]
    [InlineData(418, LogLevel.Warning, "refused")]
    [InlineData(429, LogLevel.Warning, "rate_limited")]
    [InlineData(502, LogLevel.Error, "upstream_failed")]
    [InlineData(507, LogLevel.Error, "server_error")]
    public void The_level_and_class_follow_the_status(int status, LogLevel level, string kind)
    {
        var lines = new RequestFailureLogTests.Lines(); var context = new DefaultHttpContext(); context.Request.Method = "get";
        RequestFailureLog.Write(lines.CreateLogger(RequestFailureLog.Category), context, status, "some_code", "DomainException");
        var line = Assert.Single(lines.Of(RequestFailureLog.Category));
        Assert.Equal(level, line.Level);
        Assert.Equal($"Request refused. Status: {status}. Class: {kind}. Code: some_code. Route: GET unrouted. Kind: DomainException.", line.Text);
    }

    // A code is an identifier written in the source. Anything else, such as a value built from data, is "unclassified", never repeated.
    [Theory]
    [InlineData(null, "none")]
    [InlineData("schema_unknown_migration", "schema_unknown_migration")]
    [InlineData("REVIEW_ONLY_CANARY_404", "unclassified")]
    [InlineData("has space", "unclassified")]
    [InlineData("trailing\n", "unclassified")]
    [InlineData("", "unclassified")]
    public void Codes_are_kept_only_in_identifier_form(string? code, string logged) => Assert.Equal(logged, RequestFailureLog.Code(code));

    [Fact]
    public void An_unknown_method_is_other()
    {
        var context = new DefaultHttpContext(); context.Request.Method = "REVIEW_ONLY_CANARY";
        Assert.Equal("OTHER", RequestFailureLog.Method(context));
    }
}
