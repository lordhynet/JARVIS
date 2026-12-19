namespace Jarvis.Api;

public static class ConfigKeys
{
    public const string CoreApiKey = "Jarvis:ApiKey";
    public const string ProtectedRecords = "ProtectedRecords";
    public const string RequireEnrolledBrowser = "Authentication:RequireEnrolledBrowser";
    public const string OwnerKey = "BudgetManagement:OwnerKey";
    public const string OwnerSubjectId = "BudgetManagement:SubjectId";
    public const string OwnerDisplayName = "Owner:DisplayName";
    public const string IntelligenceEvaluationsEnabled = "Intelligence:EvaluationsEnabled";
    public const string Budget = "Budget";
    public const string BudgetFx = "Fx";
    public const string BudgetFxAuto = "FxAuto";
    public const string BudgetFxRefreshHours = "RefreshHours";
    public const string BudgetFxMarginPercent = "MarginPercent";
    public const string BudgetFxMaxPublicationAgeDays = "MaxPublicationAgeDays";
    public const string OpenAiApiKey = "OpenAI:ApiKey";
    public const string OpenAiModel = "OpenAI:Model";
    public const string OpenAiTranscriptionModel = "OpenAI:TranscriptionModel";
    public const string AnthropicApiKey = "Anthropic:ApiKey";
    public const string AnthropicModel = "Anthropic:Model";

    public const string PaidAiPrefix = "PaidAI:";
    public const string PaidAiEnabled = PaidAiPrefix + "Enabled";
    public const string DailyLimitUsd = PaidAiPrefix + "DailyLimitUsd";
    public const string MonthlyLimitUsd = PaidAiPrefix + "MonthlyLimitUsd";
    public const string BackgroundLimitUsd = PaidAiPrefix + "BackgroundLimitUsd";
    // Owner switch (19 December 2026): false turns off Core's spending limits; prepaid provider credit is then the only limit.
    public const string BudgetEnforced = PaidAiPrefix + "BudgetEnforced";
    // Review E418-3: unset means on; anything but true or false refuses paid work (503) instead of failing with a 500.
    public static bool BudgetEnforcedValue(Microsoft.Extensions.Configuration.IConfiguration config)
    {
        var raw = config[BudgetEnforced];
        if (string.IsNullOrWhiteSpace(raw)) return true;
        Jarvis.Orchestrator.Runtime.Guard.Require(bool.TryParse(raw, out var enforced), 503, "Invalid PaidAI:BudgetEnforced setting: use true or false.");
        return enforced;
    }
    public const string VoiceLimitUsd = "AI:VoiceLimitUsd";
    public const string InteractiveLimitUsd = "AI:InteractiveLimitUsd";

    public const string VoiceProfile = "AI:Voice:";
    public const string VoiceModes = VoiceProfile + "Modes:";
    public const string VoiceSeriousDailyGbpField = "VoiceSeriousDailyGbp";
    public const string VoiceSeriousDailyGbp = "Budget:" + VoiceSeriousDailyGbpField;
    public const string ForgeEnabled = "Forge:Enabled";
    // Language speaking practice inside Forge (PF-04 and the S3 design). Off unless the operator turns it on; turning it on is the
    // owner's decision. No production code writes it.
    public const string ForgeLanguagePracticeEnabled = "Forge:LanguagePractice:Enabled";
    public const string ForgeMonthlyAllowanceGbp = "Forge:MonthlyAllowanceGbp";
    public const string EverydayRealtimeModel = "gpt-realtime-2.1-mini";
    public const string SeriousRealtimeModel = "gpt-realtime-2.1";
    public const string Enabled = "Enabled";
    public const string VoicePersona = VoiceProfile + "Persona";
    public const string TranscriptionProfile = "AI:Transcription:";
    public const string Model = "Model";
    public const string VoiceName = VoiceProfile + "VoiceName";
    public const string VoiceSpeed = VoiceProfile + "Speed";
    public const string VoiceWindowSeconds = VoiceProfile + "WindowSeconds";
    public const string VoiceTurnDetectionMode = VoiceProfile + "TurnDetection:Mode";
    public const string VoiceTurnDetectionEagerness = VoiceProfile + "TurnDetection:Eagerness";
    public const string VoiceNoiseReduction = VoiceProfile + "NoiseReduction";
    public const string VoiceTranscriptionLanguage = VoiceProfile + "TranscriptionLanguage";
    public const string Provider = "Provider";
    public const string MaxOutputTokens = "MaxOutputTokens";
    public const string RateCardModel = "RateCardModel";
    public const string RateCardDate = "RateCardDate";
    public const string PromptCachingEnabled = "PromptCachingEnabled";
    public const string CacheWriteUsdPerMillion = "CacheWriteUsdPerMillion";
    public const string CacheReadUsdPerMillion = "CacheReadUsdPerMillion";
    public const string Fallbacks = "Fallbacks";

    public static string AiProfilePrefix(string profile) => $"AI:{profile}:";
}
