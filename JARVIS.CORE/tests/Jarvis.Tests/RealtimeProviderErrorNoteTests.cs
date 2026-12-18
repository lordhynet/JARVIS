using System.Text.Json;
using Jarvis.Api.Voice;

namespace Jarvis.Tests;

public sealed class RealtimeProviderErrorNoteTests
{
    private static string Note(object message) => RealtimeVoiceSession.ProviderErrorNote(JsonSerializer.SerializeToElement(message));

    [Fact]
    public void The_providers_labels_are_reported_and_its_free_text_is_not()
    {
        var note = Note(new { type = "error", error = new { type = "invalid_request_error", code = "invalid_value", param = "session.tools[12].parameters",
            message = "Invalid schema near: the owner's private prompt text" } });
        Assert.Equal(" Provider said: type invalid_request_error, code invalid_value, param session.tools[12].parameters.", note);
        Assert.DoesNotContain("private", note);
    }

    [Fact]
    public void Labels_are_cut_to_identifier_characters_and_eighty_characters()
    {
        var note = Note(new { error = new { code = "bad value\r\n<script>" + new string('x', 200), param = 7, type = "" } });
        Assert.Equal(" Provider said: code badvaluescript" + new string('x', 66) + ".", note);
    }

    [Fact]
    public void An_error_without_labels_adds_nothing()
    {
        Assert.Equal("", Note(new { type = "error" }));
        Assert.Equal("", Note(new { type = "error", error = "text" }));
        Assert.Equal("", Note(new { type = "error", error = new { message = "only free text" } }));
    }
}
