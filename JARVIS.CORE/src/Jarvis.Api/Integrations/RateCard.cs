using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Api.Integrations;

public sealed record ReviewedTextRates(ModelRoute Route, decimal SearchUsdPerCall, BudgetLimits Limits)
{
    [JsonIgnore] public string ApiKey { get; init; } = "";
    public bool PromptCachingEnabled { get; init; }
    public IReadOnlyList<ModelRoute> Fallbacks { get; init; } = [];
    public override string ToString() => Route.ToString();
    public decimal Cost(int input, int output) {
        Guard.Require(input >= 0 && output >= 0, 502, "Provider returned invalid token usage.");
        return (input * Route.InputUsdPerMillion + output * Route.OutputUsdPerMillion) / 1_000_000m;
    }
    // A single server-side call can bill every configured hop. Cache writes and reads
    // partition input tokens, so reserve all input at the largest reviewed input rate.
    // ADR 0051 §4: each image is priced at each hop's own reviewed per-image maximum, in decimal (no integer overflow).
    public decimal MaximumCost(int input, int images = 0)
    {
        var hops = new[] { Route }.Concat(Fallbacks).ToArray();
        Guard.Require(images >= 0 && (images == 0 || hops.All(r => r.ImageInputTokensMax is > 0)), 403, "This route doesn't take images.");
        return hops.Sum(route => ((input + (decimal)images * (route.ImageInputTokensMax ?? 0)) *
            Math.Max(route.InputUsdPerMillion, Math.Max(route.CacheWriteUsdPerMillion ?? 0, route.CacheReadUsdPerMillion ?? 0)) +
            route.OutputLimit * route.OutputUsdPerMillion) / 1_000_000m) + SearchUsdPerCall;
    }
}

public sealed record ReviewedVoiceRates(VoiceMode Mode, ModelRoute Route, RealtimePricing Pricing);

/// <summary>Single reviewed text-rate reader, including the existing Anthropic configuration layout.</summary>
public sealed class RateCard(IConfiguration config, TimeProvider clock)
{
    public DateOnly ReviewedDate(string prefix, string? model)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        Guard.Require(!string.IsNullOrWhiteSpace(model) && model == config[prefix + ConfigKeys.RateCardModel], 503, "The selected model must match its reviewed rate card.");
        Guard.Require(DateOnly.TryParse(config[prefix + ConfigKeys.RateCardDate], out var date) && date <= today && date >= today.AddDays(-90), 503, "AI rate card requires review.");
        return date;
    }
    public (string Model, RealtimePricing Pricing) ReadRealtime()
    {
        var reviewed = ReadRealtime(VoiceMode.Everyday);
        return (reviewed.Route.Model, reviewed.Pricing);
    }

    public ReviewedVoiceRates ReadRealtime(VoiceMode mode)
    {
        Guard.Require(Enum.IsDefined(mode), 400, "Unknown realtime voice mode.");
        var reload = config.GetReloadToken();
        var named = ConfigKeys.VoiceModes + mode + ":";
        var enabledValue = config[named + ConfigKeys.Enabled];
        var enabled = false;
        Guard.Require(string.IsNullOrWhiteSpace(enabledValue) || bool.TryParse(enabledValue, out enabled), 503, "Invalid voice mode enable setting.");
        Guard.Require(mode != VoiceMode.Serious || enabled, 503, "Serious voice is disabled. Enable and configure its reviewed rate card first.");
        var prefix = enabled ? named : ConfigKeys.VoiceProfile;
        var model = config[prefix + ConfigKeys.Model];
        Guard.Require(!enabled || model == (mode == VoiceMode.Serious ? ConfigKeys.SeriousRealtimeModel : ConfigKeys.EverydayRealtimeModel),
            503, "The realtime model does not match the selected voice mode.");
        var date = ReviewedDate(prefix, model);
        Guard.Require((config[prefix + ConfigKeys.Provider] ?? ProviderIds.OpenAi) == ProviderIds.OpenAi && !string.IsNullOrWhiteSpace(config[ConfigKeys.OpenAiApiKey]), 503, "Configure the installed OpenAI realtime route.");
        RealtimePricing pricing;
        try { pricing = RealtimePricing.Read(config, prefix); }
        catch (InvalidOperationException) { throw new DomainException(503, "The realtime voice rate card is malformed."); }
        var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { mode, model, date, pricing })));
        Guard.Require(!reload.HasChanged, 409, "Realtime settings changed during route selection.");
        return new(mode, new(ProviderIds.OpenAi, model!, "Voice:" + mode, VoiceModePolicy.Version, revision, date,
            pricing.MaxInput, pricing.MaxOutput, RealtimeWindowCost.OutputTokenLimit, TextCapability.Conversation,
            ReasoningDataClass.Personal, CloudConsent: true), pricing);
    }
    public (string Model, decimal PerMinute, string ApiKey) ReadTranscription()
    {
        Guard.Require(!string.IsNullOrWhiteSpace(config[ConfigKeys.OpenAiApiKey]), 503, "Configure OpenAI:ApiKey to enable transcription.");
        var reload = config.GetReloadToken(); var model = config[ConfigKeys.TranscriptionProfile + ConfigKeys.Model];
        ReviewedDate(ConfigKeys.TranscriptionProfile, model);
        var rate = config.GetValue<decimal>(ConfigKeys.TranscriptionProfile + "UsdPerMinute"); var key = config[ConfigKeys.OpenAiApiKey];
        Guard.Require(rate > 0 && model == config[ConfigKeys.OpenAiTranscriptionModel] && !string.IsNullOrWhiteSpace(key), 503, "Configure matching transcription model, reviewed rate and credential.");
        Guard.Require(!reload.HasChanged, 409, "Transcription settings changed during route selection.");
        return (model!, rate, key!);
    }
    public const string ImageInputTokensMaxKey = "ImageInputTokensMax";
    // ADR 0051 §3: absent means the route takes no images; anything but a whole number from 1 to 100,000 is a configuration error.
    private static int? ImageMaximum(string? value)
    {
        if (value is null) return null;
        Guard.Require(int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var tokens) &&
            tokens is > 0 and <= 100_000, 503, "Configure a reviewed per-image token maximum from 1 to 100,000.");
        return tokens;
    }

    public ReviewedTextRates ReadText(string profile, TextCapability capability, ReasoningDataClass dataClass, int? requestedLimit = null)
    {
        var reload = config.GetReloadToken(); var legacy = profile == "LegacyInterview";
        var prefix = legacy ? ConfigKeys.PaidAiPrefix : ConfigKeys.AiProfilePrefix(profile);
        var provider = legacy ? ProviderIds.Anthropic : config[prefix + ConfigKeys.Provider] ?? ProviderIds.OpenAi;
        Guard.Require(System.Text.RegularExpressions.Regex.IsMatch(provider, "^[a-z][a-z0-9-]{0,39}$"), 503, "Invalid provider route identifier.");
        var credentialSetting = provider switch { ProviderIds.OpenAi => ConfigKeys.OpenAiApiKey, ProviderIds.Anthropic => ConfigKeys.AnthropicApiKey, _ => $"Providers:{provider}:ApiKey" };
        var secret = config[credentialSetting];
        Guard.Require(!string.IsNullOrWhiteSpace(secret), 503, $"Configure {credentialSetting} to enable AI.");
        var model = legacy ? config[ConfigKeys.AnthropicModel] : config[prefix + ConfigKeys.Model];
        Guard.Require(!legacy || config.GetValue<bool>(ConfigKeys.PaidAiEnabled), 503, "Paid interview briefs are disabled.");
        Guard.Require(!string.IsNullOrWhiteSpace(model) && model == config[prefix + ConfigKeys.RateCardModel], 503, "The selected model must match its reviewed rate card.");
        if (profile == "Chat" && provider == ProviderIds.OpenAi) Guard.Require(model == config[ConfigKeys.OpenAiModel], 503, "Chat model and its priced profile must match.");
        // Anthropic refusal billing categories were reviewed on 2026-11-17 alongside
        // the text rate card. Recheck the linked schedule when reviewing these prices:
        // https://platform.claude.com/docs/en/build-with-claude/refusals-and-fallback#how-refusals-are-billed
        var date = ReviewedDate(prefix, model);
        var input = config.GetValue<decimal>(prefix + "InputUsdPerMillion"); var output = config.GetValue<decimal>(prefix + "OutputUsdPerMillion");
        var cap = config.GetValue(prefix + ConfigKeys.MaxOutputTokens, provider == ProviderIds.Anthropic ?
            profile is "Chat" or "Coach" ? 8192 : 16384 : profile == "Chat" ? 1500 : 2048);
        Guard.Require(input > 0 && output > 0 && cap is > 0 and <= 32768 && requestedLimit is null or > 0, 503, "Configure positive text rates and a valid output limit.");
        Guard.Require(requestedLimit is null || requestedLimit <= cap, 400, "Requested output exceeds the reviewed profile cap.");
        cap = requestedLimit ?? cap;
        var allowed = config.GetSection(prefix + "AllowedDataClasses").Get<string[]>();
        if (provider != ProviderIds.OpenAi && !legacy) Guard.Require(allowed is { Length: > 0 }, 503, "Explicitly approve data classes before enabling a new provider destination.");
        Guard.Require((allowed ?? (profile == "Research" ? ["Public"] : new[] { "Public", "Personal" })).Contains(dataClass.ToString(), StringComparer.Ordinal), 403, "That data class is not permitted on this route.");
        Guard.Require(capability != TextCapability.GroundedPublicSearch || profile == "Research" && dataClass == ReasoningDataClass.Public,
            403, "This route cannot provide the required public grounding. No fallback was attempted.");
        var search = capability == TextCapability.GroundedPublicSearch ? config.GetValue<decimal>(prefix + "SearchUsdPerCall") : 0;
        Guard.Require(capability != TextCapability.GroundedPublicSearch || search > 0, 503, "Grounded search requires its reviewed per-call price.");
        var caching = config.GetValue(prefix + ConfigKeys.PromptCachingEnabled, false);
        var cacheWrite = config.GetValue<decimal?>(prefix + ConfigKeys.CacheWriteUsdPerMillion);
        var cacheRead = config.GetValue<decimal?>(prefix + ConfigKeys.CacheReadUsdPerMillion);
        Guard.Require(cacheWrite is null or > 0 && cacheRead is null or > 0 && (!caching || provider == ProviderIds.Anthropic && cacheWrite > 0 && cacheRead > 0),
            503, "Prompt caching requires reviewed positive cache-write and cache-read rates on an Anthropic route.");
        var imageMax = ImageMaximum(config[prefix + ImageInputTokensMaxKey]);
        var fallbacks = config.GetSection(prefix + ConfigKeys.Fallbacks).GetChildren().ToArray();
        Guard.Require(fallbacks.Length <= 3 && (fallbacks.Length == 0 || provider == ProviderIds.Anthropic), 503, "Configure at most three explicit Anthropic fallback rate cards.");
        var fallbackRoutes = new List<ModelRoute>();
        foreach (var fallback in fallbacks) {
            var fallbackModel = fallback[ConfigKeys.Model];
            var fallbackDate = ReviewedDate(fallback.Path + ":", fallbackModel);
            var fallbackInput = fallback.GetValue<decimal>("InputUsdPerMillion");
            var fallbackOutput = fallback.GetValue<decimal>("OutputUsdPerMillion");
            var fallbackWrite = fallback.GetValue<decimal?>(ConfigKeys.CacheWriteUsdPerMillion);
            var fallbackRead = fallback.GetValue<decimal?>(ConfigKeys.CacheReadUsdPerMillion);
            Guard.Require(fallbackInput > 0 && fallbackOutput > 0 && fallbackModel != model && fallbackRoutes.All(r => r.Model != fallbackModel) &&
                fallbackWrite is null or > 0 && fallbackRead is null or > 0 && (!caching || fallbackWrite > 0 && fallbackRead > 0),
                503, "Fallback models must be distinct and have complete reviewed rates, including enabled caching.");
            var fallbackImage = ImageMaximum(fallback[ImageInputTokensMaxKey]);
            // ADR 0051: the per-image maximum is part of the revision only when set, so existing revisions are unchanged.
            var fallbackRevision = PrivacyData.Hash(fallbackImage is null
                ? JsonSerializer.Serialize(new { fallbackModel, fallbackDate, fallbackInput, fallbackOutput, fallbackWrite, fallbackRead, cap })
                : JsonSerializer.Serialize(new { fallbackModel, fallbackDate, fallbackInput, fallbackOutput, fallbackWrite, fallbackRead, cap, fallbackImage }));
            fallbackRoutes.Add(new(provider, fallbackModel!, profile, "text-routing-v1", fallbackRevision, fallbackDate, fallbackInput, fallbackOutput,
                cap, capability, dataClass, CacheWriteUsdPerMillion: fallbackWrite, CacheReadUsdPerMillion: fallbackRead, ImageInputTokensMax: fallbackImage));
        }
        var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(imageMax is null
            ? JsonSerializer.Serialize(new { provider, model, date, input, output, cap, search, allowed, caching, cacheWrite, cacheRead, fallbackRoutes })
            : JsonSerializer.Serialize(new { provider, model, date, input, output, cap, search, allowed, caching, cacheWrite, cacheRead, fallbackRoutes, imageMax }))));
        var route = new ModelRoute(provider, model!, profile, "text-routing-v1", revision, date, input, output, cap, capability, dataClass,
            CacheWriteUsdPerMillion: cacheWrite, CacheReadUsdPerMillion: cacheRead, ImageInputTokensMax: imageMax);
        var limits = new BudgetLimits(config.GetValue(ConfigKeys.DailyLimitUsd, 2m), config.GetValue(ConfigKeys.MonthlyLimitUsd, 50m),
            config.GetValue(ConfigKeys.BackgroundLimitUsd, 15m), config.GetValue(ConfigKeys.VoiceLimitUsd, 30m), config.GetValue(ConfigKeys.InteractiveLimitUsd, 5m),
            ForgeMonthlyGbp: ForgeSettings.MonthlyAllowanceGbp(config), Enforced: config.GetValue(ConfigKeys.BudgetEnforced, true));
        Guard.Require(!reload.HasChanged, 409, "Provider settings changed while selecting a route. Retry before dispatch.");
        return new(route, search, limits) { ApiKey = secret!, PromptCachingEnabled = caching, Fallbacks = fallbackRoutes.ToArray() };
    }
}
