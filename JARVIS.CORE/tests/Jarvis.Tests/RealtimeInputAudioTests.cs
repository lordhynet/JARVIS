using Jarvis.Api;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.Configuration;
using System.Text.Json;

namespace Jarvis.Tests;

public sealed class RealtimeInputAudioTests
{
    private static RealtimeInputAudio Read(string? noise = null, string? language = null) => RealtimeInputAudio.Read(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [ConfigKeys.VoiceNoiseReduction] = noise, [ConfigKeys.VoiceTranscriptionLanguage] = language }).Build());

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    [Fact]
    public void Defaults_transcribe_in_english_and_pick_noise_reduction_by_device()
    {
        var audio = Read();
        Assert.Equal("""{"model":"gpt-transcribe","language":"en"}""", Json(audio.Transcription("gpt-transcribe", null)));
        Assert.Equal("""{"type":"far_field"}""", Json(audio.NoiseReductionFor(DeviceKind.WindowsAgent)));
        Assert.Equal("""{"type":"near_field"}""", Json(audio.NoiseReductionFor(DeviceKind.AndroidCompanion)));
        Assert.Equal("""{"type":"near_field"}""", Json(audio.NoiseReductionFor(null)));
    }

    [Fact]
    public void A_language_drill_is_transcribed_in_its_own_language()
    {
        Assert.Equal("fr", Read().LanguageFor("fr-FR"));
        Assert.Equal("en", Read().LanguageFor("x"));
        Assert.Equal("fr", Read(language: "auto").LanguageFor("fr-FR"));
    }

    [Fact]
    public void Settings_can_choose_noise_reduction_and_language_or_turn_them_off()
    {
        var audio = Read("OFF", "auto");
        Assert.Null(audio.NoiseReductionFor(DeviceKind.WindowsAgent));
        Assert.Equal("""{"model":"m"}""", Json(audio.Transcription("m", null)));
        Assert.Equal("""{"type":"near_field"}""", Json(Read("near_field").NoiseReductionFor(DeviceKind.WindowsAgent)));
        Assert.Equal("de", Read(language: " DE ").Language);
    }

    [Theory]
    [InlineData("loud", null)]
    [InlineData(null, "english")]
    [InlineData(null, "e1")]
    public void Invalid_settings_are_refused(string? noise, string? language)
    {
        var refused = Assert.Throws<DomainException>(() => Read(noise, language));
        Assert.Equal(503, refused.StatusCode);
    }
}
