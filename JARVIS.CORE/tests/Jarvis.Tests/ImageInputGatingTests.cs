using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jarvis.Tests;

// ADR 0051 slice 1: an image on a reasoning task is validated, gated by route, data class, caching and adapter before any attempt
// or reservation; reserved at each hop's reviewed per-image maximum, never by its bytes; fingerprinted by its hash; never
// serialised or kept. Text-only tasks and routes are byte-identical. No adapter sends images yet; a fixture adapter stands in.
public sealed class ImageInputGatingTests
{
    private const string Profile = "LabAsk";

    internal static byte[] Png(int width = 64, int height = 48, int total = 200)
    {
        var data = new byte[total];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(data, 0);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 13); "IHDR"u8.CopyTo(data.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), (uint)width); BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), (uint)height);
        for (var i = 33; i < total; i++) data[i] = (byte)(i * 7);
        return data;
    }

    private static TextReasoningTask Task(byte[]? image = null, Guid? operation = null, bool noCache = true, ReasoningDataClass data = ReasoningDataClass.Personal,
        string lastRole = ChatRoles.User) =>
        new(operation ?? Guid.NewGuid(), Guid.NewGuid(), Profile, TextCapability.Conversation, data, true, "Answer briefly about the selected drawing.",
            lastRole == ChatRoles.User ? [new(ChatRoles.User, "Is this the right shape for the write path?")]
                : [new(ChatRoles.User, "Is this right?"), new(ChatRoles.Assistant, "Let me look.")],
            DoNotCacheResult: noCache, Images: image is null ? null : [new ReasoningImage(ReasoningImages.Png, image)]);

    private static (int, string) Refusal(Action act) { var e = Assert.Throws<DomainException>(act); return (e.StatusCode, e.Message); }

    [Fact]
    public void Only_a_small_png_with_a_valid_header_is_accepted()
    {
        Assert.Equal((64, 48), ReasoningImages.Validate(new(ReasoningImages.Png, Png())));
        Assert.Equal((1024, 1024), ReasoningImages.Validate(new(ReasoningImages.Png, Png(1024, 1024))));
        Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new("image/jpeg", Png()))).Item1);
        Assert.Equal(400, Refusal(() => ReasoningImages.Validate(null)).Item1);
        Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, null!))).Item1);
        Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, Png(total: 32)))).Item1);
        Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, Png(total: ReasoningImages.MaximumBytes + 1)))).Item1);
        Assert.Equal((64, 48), ReasoningImages.Validate(new(ReasoningImages.Png, Png(total: ReasoningImages.MaximumBytes))));
        var bad = Png(); bad[0] = 0; Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, bad))).Item1);
        var length = Png(); length[11] = 12; Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, length))).Item1);
        var chunk = Png(); chunk[12] = (byte)'X'; Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, chunk))).Item1);
        Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, Png(0, 10)))).Item1);
        Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, Png(1025, 10)))).Item1);
        Assert.Equal(400, Refusal(() => ReasoningImages.Validate(new(ReasoningImages.Png, Png(10, 1025)))).Item1);
    }

    [Fact]
    public void A_text_only_task_and_route_serialise_exactly_as_before()
    {
        var image = Png();
        var withImage = Task(image); var without = withImage with { Images = null };
        Assert.Equal(JsonSerializer.Serialize(without), JsonSerializer.Serialize(withImage));                // the image is never serialised
        Assert.DoesNotContain(Convert.ToBase64String(image), JsonSerializer.Serialize(withImage));
        var route = new ModelRoute("openai", "m", Profile, "p", "r", new DateOnly(2026, 12, 1), 1, 2, 100);
        Assert.DoesNotContain("ImageInputTokensMax", JsonSerializer.Serialize(route));
        Assert.Contains("\"ImageInputTokensMax\":1600", JsonSerializer.Serialize(route with { ImageInputTokensMax = 1600 }));
    }

    [Fact]
    public void Each_hop_is_priced_with_its_own_per_image_maximum()
    {
        var route = new ModelRoute("anthropic", "primary", Profile, "p", "r", new DateOnly(2026, 12, 1), 2, 4, 1000, ImageInputTokensMax: 1600);
        var fallback = route with { Model = "fallback", InputUsdPerMillion = 3, ImageInputTokensMax = 4000 };
        var rates = new ReviewedTextRates(route, 0, new BudgetLimits(1, 1, 1, 1, 1)) { Fallbacks = [fallback] };
        // Text cost is unchanged by images = 0.
        Assert.Equal(((10_000m * 2 + 1000 * 4) + (10_000m * 3 + 1000 * 4)) / 1_000_000m, rates.MaximumCost(10_000));
        Assert.Equal((((10_000m + 1600) * 2 + 1000 * 4) + ((10_000m + 4000) * 3 + 1000 * 4)) / 1_000_000m, rates.MaximumCost(10_000, 1));
        var missing = rates with { Fallbacks = [fallback with { ImageInputTokensMax = null }] };
        Assert.Equal(403, Refusal(() => missing.MaximumCost(10_000, 1)).Item1);
    }

    private static ProviderFactory Root() => new(_ => throw new InvalidOperationException("No provider call"));

    private static WebApplicationFactory<Program> Host(ProviderFactory root, string? imageMax, Fixture? adapter = null) => root.WithWebHostBuilder(b =>
    {
        b.UseSetting($"AI:{Profile}:Model", "gpt-4.1-mini"); b.UseSetting($"AI:{Profile}:RateCardModel", "gpt-4.1-mini");
        b.UseSetting($"AI:{Profile}:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
        b.UseSetting($"AI:{Profile}:InputUsdPerMillion", "0.4"); b.UseSetting($"AI:{Profile}:OutputUsdPerMillion", "1.6");
        if (imageMax is not null) b.UseSetting($"AI:{Profile}:{RateCard.ImageInputTokensMaxKey}", imageMax);
        if (adapter is not null) b.ConfigureTestServices(s => { s.RemoveAll<ITextReasoningAdapter>(); s.AddSingleton<ITextReasoningAdapter>(adapter); });
    });

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("100001")]
    [InlineData("1.5")]
    [InlineData("lots")]
    public void A_bad_per_image_maximum_is_a_configuration_error(string value)
    {
        using var root = Root(); using var host = Host(root, value);
        Assert.Equal(503, Refusal(() => host.Services.GetRequiredService<RateCard>().ReadText(Profile, TextCapability.Conversation, ReasoningDataClass.Personal)).Item1);
    }

    [Fact]
    public void The_per_image_maximum_is_on_the_route_and_in_its_revision_only_when_set()
    {
        using var root = Root();
        using var plain = Host(root, null); using var set = Host(root, "1600"); using var other = Host(root, "1700");
        RateCard Card(WebApplicationFactory<Program> h) => h.Services.GetRequiredService<RateCard>();
        var a = Card(plain).ReadText(Profile, TextCapability.Conversation, ReasoningDataClass.Personal).Route;
        var b = Card(set).ReadText(Profile, TextCapability.Conversation, ReasoningDataClass.Personal).Route;
        var c = Card(other).ReadText(Profile, TextCapability.Conversation, ReasoningDataClass.Personal).Route;
        Assert.Equal(((int?)null, 1600, 1700), (a.ImageInputTokensMax, b.ImageInputTokensMax, c.ImageInputTokensMax));
        Assert.NotEqual(a.RateCardRevision, b.RateCardRevision);
        Assert.NotEqual(b.RateCardRevision, c.RateCardRevision);
    }

    // A stand-in for a future image-capable adapter: records what it was given and answers without any network or storage.
    internal sealed class Fixture(bool acceptsImages = true) : ITextReasoningAdapter
    {
        public readonly List<TextReasoningTask> Tasks = [];
        public string Provider => ProviderIds.OpenAi;
        public IReadOnlySet<TextCapability> Capabilities { get; } = new HashSet<TextCapability> { TextCapability.Conversation };
        public bool AcceptsImages => acceptsImages;
        public Task<AdapterTextResult> ExecuteAsync(TextReasoningTask task, ReviewedTextRates rates, CancellationToken ct)
        { Tasks.Add(task); return System.Threading.Tasks.Task.FromResult(new AdapterTextResult("Looks right; add a queue.", [])); }
    }

    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Every_refusal_comes_before_any_attempt_or_reservation()
    {
        using var root = Root();
        using var withMax = Host(root, "1600", new Fixture(acceptsImages: false));   // an adapter that sends no images
        using var noMax = Host(root, null, new Fixture());
        var reasoning = withMax.Services.GetRequiredService<ITextReasoningProvider>();
        Assert.Equal(400, await Status(() => reasoning.ReasonAsync(Task(Png()) with { Images = [new(ReasoningImages.Png, Png()), new(ReasoningImages.Png, Png())] }, default)));
        Assert.Equal(400, await Status(() => reasoning.ReasonAsync(Task(Png(2000, 10)), default)));
        Assert.Equal(400, await Status(() => reasoning.ReasonAsync(Task(Png(), lastRole: ChatRoles.Assistant), default)));
        Assert.Equal(400, await Status(() => reasoning.ReasonAsync(Task(Png(), noCache: false), default)));
        Assert.Equal(403, await Status(() => reasoning.ReasonAsync(Task(Png(), data: ReasoningDataClass.Public), default)));
        Assert.Equal(403, await Status(() => reasoning.ReasonAsync(Task(Png()), default)));                                       // adapter
        Assert.Equal(403, await Status(() => noMax.Services.GetRequiredService<ITextReasoningProvider>().ReasonAsync(Task(Png()), default)));   // route
        foreach (var host in new[] { withMax, noMax })
        {
            var state = host.Services.GetRequiredService<IRuntimeStore>();
            Assert.Empty(await state.ReadAsync(s => s.ProviderAttempts.Values.ToArray()));
            Assert.Empty(await state.ReadAsync(s => s.UsageReservations.Values.ToArray()));
        }
    }

    [Fact]
    public async Task An_image_task_is_reserved_by_its_route_maximum_fingerprinted_by_its_hash_and_never_kept_or_replayed()
    {
        using var root = Root(); var adapter = new Fixture();
        using var host = Host(root, "1600", adapter);
        var reasoning = host.Services.GetRequiredService<ITextReasoningProvider>();
        var state = host.Services.GetRequiredService<IRuntimeStore>();
        var image = Png(1024, 1024, 900_000); var operation = Guid.NewGuid(); var task = Task(image, operation);
        Assert.True(Convert.ToBase64String(image).Length > 180_000);                                            // far over the text cap
        var result = await reasoning.ReasonAsync(task, default);
        Assert.Equal("Looks right; add a queue.", result.Text);
        Assert.Same(image, Assert.Single(adapter.Tasks).Images![0].Data);

        // Reserved at the text bytes plus 32,768 plus one image at the route's maximum, not at the image's bytes.
        var rates = host.Services.GetRequiredService<RateCard>().ReadText(Profile, TextCapability.Conversation, ReasoningDataClass.Personal);
        var reservation = Assert.Single(await state.ReadAsync(s => s.UsageReservations.Values.ToArray()));
        Assert.Equal(rates.MaximumCost(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(task)) + 32768, 1), reservation.ReservedUsd);
        Assert.True(reservation.ReservedUsd * 10 < rates.MaximumCost(Convert.ToBase64String(image).Length));   // far below counting the bytes as text

        // Nothing of the image is kept: no reply cached, nothing in state.
        var everything = await state.ReadAsync(s => JsonSerializer.Serialize(s));
        Assert.DoesNotContain(Convert.ToBase64String(image)[..64], everything);
        Assert.False(await state.ReadAsync(s => s.ProviderResults.ContainsKey(operation)));
        // The same operation with another image is a reuse; with the same image it is never sent again.
        var other = Png(1024, 1024, 900_001);
        var reused = await Assert.ThrowsAsync<DomainException>(() => reasoning.ReasonAsync(task with { Images = [new(ReasoningImages.Png, other)] }, default));
        Assert.Equal((409, "Reasoning request ID was reused for another task or route."), (reused.StatusCode, reused.Message));
        var blocked = await Assert.ThrowsAsync<DomainException>(() => reasoning.ReasonAsync(task, default));
        Assert.Equal(409, blocked.StatusCode);
        Assert.Contains("Automatic replay is blocked", blocked.Message);
        Assert.Single(adapter.Tasks);
    }
}
