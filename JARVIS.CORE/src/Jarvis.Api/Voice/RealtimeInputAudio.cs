using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Voice;

// Input audio settings sent with every realtime window. Transcription language: the owner's calls were sometimes written down in
// Japanese or Arabic because the language was left to guesswork; English is the default, a language drill uses its own language,
// and "auto" restores guessing. Noise reduction: OpenAI's near_field suits a phone or headset, far_field a laptop microphone;
// "auto" picks by device kind, "off" sends none.
internal readonly record struct RealtimeInputAudio(string NoiseReduction, string? Language)
{
    internal const string Auto = "auto";
    internal const string NearField = "near_field";
    internal const string FarField = "far_field";
    internal const string Off = "off";

    internal static RealtimeInputAudio Read(IConfiguration configuration)
    {
        var noise = configuration[ConfigKeys.VoiceNoiseReduction]?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(noise)) noise = Auto;
        Guard.Require(noise is Auto or NearField or FarField or Off, 503, "The realtime noise reduction must be auto, near_field, far_field or off.");

        var language = configuration[ConfigKeys.VoiceTranscriptionLanguage]?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(language)) language = "en";
        Guard.Require(language == Auto || IsLanguageCode(language), 503, "The transcription language must be a two-letter ISO 639-1 code or auto.");
        return new(noise, language == Auto ? null : language);
    }

    internal object? NoiseReductionFor(DeviceKind? kind) => NoiseReduction switch
    {
        Off => null,
        Auto => new { type = kind == DeviceKind.WindowsAgent ? FarField : NearField },
        _ => new { type = NoiseReduction }
    };

    internal string? LanguageFor(string? practiceLocale) =>
        practiceLocale is { Length: >= 2 } && IsLanguageCode(practiceLocale[..2].ToLowerInvariant()) ? practiceLocale[..2].ToLowerInvariant() : Language;

    internal object Transcription(string model, string? practiceLocale) =>
        LanguageFor(practiceLocale) is { } language ? new { model, language } : new { model };

    private static bool IsLanguageCode(string value) => value.Length == 2 && value.All(c => c is >= 'a' and <= 'z');
}
