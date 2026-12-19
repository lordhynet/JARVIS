using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Api;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Owner decision, 19 December 2026: with PaidAI:BudgetEnforced = false, prepaid provider credit is the only spending limit.
// Core then refuses no work for spending, but still records every reservation and keeps the pause and replay guards.
// Fixture policy converts 1 USD to 1 GBP with a £100 ceiling. No provider call.
public sealed class BudgetSwitchTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);

    private static (InMemoryRuntimeStore Store, UsageBudget Budget) Create()
    {
        var clock = new BudgetClock(); var store = new InMemoryRuntimeStore();
        return (store, new UsageBudget(store, clock, new MutableBudgetSource(MutableBudgetSource.Fixture(clock.Now, "Production"))));
    }

    // Tiny USD limits, a tiny Forge allowance and a tiny Serious cap: every one would refuse a $150 reservation.
    private static BudgetLimits Tiny(bool enforced) => new(1, 1, 1, 1, 1, VoiceSeriousDailyGbp: 1, ForgeMonthlyGbp: 1, Enforced: enforced);

    [Fact]
    public async Task With_enforcement_on_a_reservation_over_the_limits_is_refused()
    {
        var (store, budget) = Create();
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Route, VoiceMode.Everyday, 150m, Tiny(true), default));
        Assert.Equal(429, error.StatusCode);
        Assert.Empty(await store.ReadAsync(s => s.UsageReservations.Values.ToArray()));
    }

    [Theory]
    [InlineData(VoiceMode.Everyday, null)]
    [InlineData(VoiceMode.Serious, null)]
    [InlineData(VoiceMode.Everyday, UsageProgrammes.Forge)]
    public async Task With_enforcement_off_spending_limits_refuse_nothing_and_usage_is_still_recorded(VoiceMode mode, string? programme)
    {
        var (store, budget) = Create();
        for (var i = 0; i < 2; i++)   // two windows, each above the £100 ceiling and every USD, Serious and Forge limit
            await budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Route, mode, 150m, Tiny(false), default, programme: programme);
        var (reservations, commitments, attempts) = await store.ReadAsync(s =>
            (s.UsageReservations.Count, s.GbpCommitments.Count, s.ProviderAttempts.Values.Count(a => a.Outcome == ProviderAttemptOutcome.Preparing)));
        Assert.Equal((2, 2, 2), (reservations, commitments, attempts));
    }

    [Fact]
    public async Task With_enforcement_off_a_text_reservation_over_the_limits_is_admitted()
    {
        var (store, budget) = Create();
        await budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", 150m, Tiny(false), default, UsageLane.Background, ProviderIds.Anthropic);
        Assert.Single(await store.ReadAsync(s => s.UsageReservations.Values.ToArray()));
    }

    [Fact]
    public async Task With_enforcement_off_the_global_pause_and_replay_guards_still_refuse()
    {
        var (store, budget) = Create();
        var id = Guid.NewGuid();
        await budget.ReserveAsync(id, Guid.NewGuid(), "fixture", 1m, Tiny(false), default, UsageLane.Interactive, ProviderIds.OpenAi);
        var replay = await Assert.ThrowsAsync<DomainException>(() =>
            budget.ReserveAsync(id, Guid.NewGuid(), "fixture", 1m, Tiny(false), default, UsageLane.Interactive, ProviderIds.OpenAi));
        Assert.Equal(409, replay.StatusCode);
        await store.UpdateAsync(s => { s.AgentControls = s.AgentControls with { PaidAiPaused = true }; return true; });
        var paused = await Assert.ThrowsAsync<DomainException>(() =>
            budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", 1m, Tiny(false), default, UsageLane.Interactive, ProviderIds.OpenAi));
        Assert.Equal(503, paused.StatusCode);
    }

    [Fact]
    public void The_switch_defaults_to_enforced() => Assert.True(new BudgetLimits(1, 1, 1).Enforced);

    // Review E418-1: the owner's confirmed Serious estimate is consent to a price, not a spending limit, so it still holds when off.
    [Fact]
    public async Task With_enforcement_off_a_Serious_window_above_the_confirmed_estimate_is_refused()
    {
        var (store, budget) = Create();
        var off = new BudgetLimits(1, 1, 1, Enforced: false);   // no Serious cap configured
        var raised = await Assert.ThrowsAsync<DomainException>(() =>
            budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Route, VoiceMode.Serious, 50m, off, default, confirmedWindowGbp: 10m));
        Assert.Equal(409, raised.StatusCode);
        Assert.Empty(await store.ReadAsync(s => s.UsageReservations.Values.ToArray()));
        await budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Route, VoiceMode.Serious, 10m, off, default, confirmedWindowGbp: 10m);
        await budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Route, VoiceMode.Serious, 150m, off, default);
        Assert.Equal(2, await store.ReadAsync(s => s.UsageReservations.Count));
    }

    // Review E418-3: unset is on; true and false are read; anything else refuses paid work with 503, never a 500.
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("true", true)]
    [InlineData("False", false)]
    public void The_setting_is_read_strictly(string? value, bool expected) =>
        Assert.Equal(expected, ConfigKeys.BudgetEnforcedValue(Config(value)));

    [Theory]
    [InlineData("off")]
    [InlineData("no")]
    [InlineData("0")]
    public void A_malformed_setting_refuses_with_503(string value) =>
        Assert.Equal(503, Assert.Throws<DomainException>(() => ConfigKeys.BudgetEnforcedValue(Config(value))).StatusCode);

    private static IConfiguration Config(string? value) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [ConfigKeys.BudgetEnforced] = value }).Build();

    // Review E418-1: with the limits off, Serious voice needs no daily cap to be offered; with them on it still does.
    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    public async Task Serious_voice_needs_a_daily_cap_only_while_limits_are_on(string enforced, bool ready)
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("Provider traffic is not expected."));
        using var host = root.WithWebHostBuilder(builder =>
        {
            var prefix = ConfigKeys.VoiceModes + VoiceMode.Serious + ":";
            builder.UseSetting(prefix + ConfigKeys.Enabled, "true");
            builder.UseSetting(ConfigKeys.BudgetEnforced, enforced);
            VoiceModePolicyTests.Seed((key, value) => builder.UseSetting(key, value), prefix, ConfigKeys.SeriousRealtimeModel);
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        var options = await client.GetFromJsonAsync<JsonElement>("/api/voice/modes?activity=SystemDesign");
        var serious = options.GetProperty("modes").EnumerateArray().Single(mode => mode.GetProperty("mode").ValueEquals("Serious"));
        Assert.Equal(ready, serious.GetProperty("pricingReady").GetBoolean());
    }

    // Review E418-2: the interview-brief provider is ready with zero USD limits only while the limits are off.
    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    public async Task Paid_briefs_need_positive_limits_only_while_limits_are_on(string enforced, bool ready)
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("Provider traffic is not expected."));
        using var host = root.WithWebHostBuilder(b =>
        {
            b.UseSetting("Anthropic:ApiKey", "fixture-anthropic-key"); b.UseSetting("Anthropic:Model", "claude-sonnet-5-5");
            b.UseSetting("PaidAI:Enabled", "true"); b.UseSetting("PaidAI:Provider", "anthropic"); b.UseSetting("PaidAI:Model", "claude-sonnet-5-5");
            b.UseSetting("PaidAI:RateCardModel", "claude-sonnet-5-5"); b.UseSetting("PaidAI:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
            b.UseSetting("PaidAI:InputUsdPerMillion", "2"); b.UseSetting("PaidAI:OutputUsdPerMillion", "4");
            b.UseSetting("PaidAI:AllowedDataClasses:0", "Personal");
            b.UseSetting(ConfigKeys.DailyLimitUsd, "0"); b.UseSetting(ConfigKeys.MonthlyLimitUsd, "0"); b.UseSetting(ConfigKeys.BackgroundLimitUsd, "0");
            b.UseSetting(ConfigKeys.BudgetEnforced, enforced);
        });
        var status = await host.Services.GetRequiredService<PaidAiProvider>().StatusAsync(default);
        Assert.Equal(ready, status.Ready);
    }
}
