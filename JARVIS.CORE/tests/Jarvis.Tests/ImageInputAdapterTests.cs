using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0051 slice 2: the OpenAI and Anthropic adapters send one image on the last user message, in each provider's own shape.
// Their size caps, reservation checks and fingerprints measure text only, with the image priced at the route's reviewed maximum;
// the image goes only into the HTTP body and is kept nowhere. All through the real paid path against fixture providers.
public sealed class ImageInputAdapterTests
{
    private const string Profile = "LabAsk";
    private const string Claude = "claude-sonnet-5-5", Fallback = "claude-opus-5-5";

    private static TextReasoningTask Task(byte[] image) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Profile, TextCapability.Conversation, ReasoningDataClass.Personal, true, "Answer briefly about the selected drawing.",
            [new(ChatRoles.User, "Earlier question."), new(ChatRoles.Assistant, "Earlier answer."), new(ChatRoles.User, "Is this the right shape?")],
            DoNotCacheResult: true, Images: [new ReasoningImage(ReasoningImages.Png, image)]);

    private static async Task AssertKeptNowhere(IServiceProvider services, byte[] image, Guid operation)
    {
        var state = services.GetRequiredService<IRuntimeStore>();
        var everything = await state.ReadAsync(s => JsonSerializer.Serialize(s));
        Assert.DoesNotContain(Convert.ToBase64String(image)[..64], everything);
        Assert.False(await state.ReadAsync(s => s.ProviderResults.ContainsKey(operation)));
        var export = JsonSerializer.Serialize(await services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow));
        Assert.DoesNotContain(Convert.ToBase64String(image)[..64], export);
    }

    [Fact]
    public async Task OpenAI_gets_input_text_then_a_high_detail_input_image_and_reserves_by_the_route_maximum()
    {
        var image = ImageInputGatingTests.Png(1024, 1024, 900_000);
        JsonElement sent = default; decimal reservedAtSend = 0; IRuntimeStore? state = null;
        using var root = new ProviderFactory(async request =>
        {
            sent = (await request.Content!.ReadFromJsonAsync<JsonElement>()).Clone();
            reservedAtSend = Assert.Single(await state!.ReadAsync(s => s.UsageReservations.Values.ToArray())).ReservedUsd;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                """{"status":"completed","usage":{"input_tokens":900,"output_tokens":20},"output":[{"type":"message","content":[{"type":"output_text","text":"Add a queue."}]}]}""",
                Encoding.UTF8, "application/json") };
        });
        using var host = root.WithWebHostBuilder(b =>
        {
            b.UseSetting($"AI:{Profile}:Model", "gpt-4.1-mini"); b.UseSetting($"AI:{Profile}:RateCardModel", "gpt-4.1-mini");
            b.UseSetting($"AI:{Profile}:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
            b.UseSetting($"AI:{Profile}:InputUsdPerMillion", "0.4"); b.UseSetting($"AI:{Profile}:OutputUsdPerMillion", "1.6");
            b.UseSetting($"AI:{Profile}:{RateCard.ImageInputTokensMaxKey}", "1600");
        });
        state = host.Services.GetRequiredService<IRuntimeStore>();
        var task = Task(image);
        var result = await host.Services.GetRequiredService<ITextReasoningProvider>().ReasonAsync(task, default);
        Assert.Equal("Add a queue.", result.Text);

        var input = sent.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(3, input.Length);
        Assert.Equal("Earlier question.", input[0].GetProperty("content").GetString());
        var parts = input[2].GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(("input_text", "Is this the right shape?"), (parts[0].GetProperty("type").GetString(), parts[0].GetProperty("text").GetString()));
        Assert.Equal(("input_image", "high"), (parts[1].GetProperty("type").GetString(), parts[1].GetProperty("detail").GetString()));
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(image), parts[1].GetProperty("image_url").GetString());
        Assert.False(sent.GetProperty("store").GetBoolean());
        // The reservation is the text bound plus one image at the route's maximum, far below the image's own size as text.
        var rates = host.Services.GetRequiredService<RateCard>().ReadText(Profile, TextCapability.Conversation, ReasoningDataClass.Personal);
        Assert.Equal(rates.MaximumCost(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(task)) + 32768, 1), reservedAtSend);
        await AssertKeptNowhere(host.Services, image, task.OperationId);
    }

    [Fact]
    public async Task Anthropic_gets_a_base64_image_block_before_the_text_and_each_hop_is_priced_with_its_own_maximum()
    {
        var image = ImageInputGatingTests.Png(800, 600, 700_000);
        JsonElement sent = default; decimal reservedAtSend = 0; IRuntimeStore? state = null;
        using var root = new ProviderFactory(async request =>
        {
            sent = (await request.Content!.ReadFromJsonAsync<JsonElement>()).Clone();
            reservedAtSend = Assert.Single(await state!.ReadAsync(s => s.UsageReservations.Values.ToArray())).ReservedUsd;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { model = Claude, stop_reason = "end_turn",
                usage = new { input_tokens = 1500, output_tokens = 30, cache_creation_input_tokens = 0, cache_read_input_tokens = 0 },
                content = new[] { new { type = "text", text = "Add a queue." } } }) };
        });
        using var host = root.WithWebHostBuilder(b =>
        {
            b.UseSetting("Anthropic:ApiKey", "fixture-anthropic-key");
            b.UseSetting($"AI:{Profile}:Provider", "anthropic"); b.UseSetting($"AI:{Profile}:Model", Claude); b.UseSetting($"AI:{Profile}:RateCardModel", Claude);
            b.UseSetting($"AI:{Profile}:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
            b.UseSetting($"AI:{Profile}:AllowedDataClasses:0", "Personal");
            b.UseSetting($"AI:{Profile}:InputUsdPerMillion", "2"); b.UseSetting($"AI:{Profile}:OutputUsdPerMillion", "4");
            b.UseSetting($"AI:{Profile}:{RateCard.ImageInputTokensMaxKey}", "1600");
            b.UseSetting($"AI:{Profile}:Fallbacks:0:Model", Fallback); b.UseSetting($"AI:{Profile}:Fallbacks:0:RateCardModel", Fallback);
            b.UseSetting($"AI:{Profile}:Fallbacks:0:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
            b.UseSetting($"AI:{Profile}:Fallbacks:0:InputUsdPerMillion", "5"); b.UseSetting($"AI:{Profile}:Fallbacks:0:OutputUsdPerMillion", "20");
            b.UseSetting($"AI:{Profile}:Fallbacks:0:{RateCard.ImageInputTokensMaxKey}", "4000");
        });
        state = host.Services.GetRequiredService<IRuntimeStore>();
        var task = Task(image);
        var result = await host.Services.GetRequiredService<ITextReasoningProvider>().ReasonAsync(task, default);
        Assert.Equal("Add a queue.", result.Text);

        var last = sent.GetProperty("messages").EnumerateArray().Last().GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal("image", last[0].GetProperty("type").GetString());
        var source = last[0].GetProperty("source");
        Assert.Equal(("base64", "image/png", Convert.ToBase64String(image)),
            (source.GetProperty("type").GetString(), source.GetProperty("media_type").GetString(), source.GetProperty("data").GetString()));
        Assert.Equal(("text", "Is this the right shape?"), (last[1].GetProperty("type").GetString(), last[1].GetProperty("text").GetString()));
        Assert.Equal("Earlier question.", sent.GetProperty("messages")[0].GetProperty("content").GetString());
        // The fallback's larger allowance is in the reservation.
        var rates = host.Services.GetRequiredService<RateCard>().ReadText(Profile, TextCapability.Conversation, ReasoningDataClass.Personal);
        Assert.Equal(4000, rates.Fallbacks.Single().ImageInputTokensMax);
        Assert.Equal(rates.MaximumCost(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(task)) + 32768, 1), reservedAtSend);
        await AssertKeptNowhere(host.Services, image, task.OperationId);
    }

    private static WebApplicationFactory<Program> OpenAi(ProviderFactory root) => root.WithWebHostBuilder(b =>
    {
        b.UseSetting($"AI:{Profile}:Model", "gpt-4.1-mini"); b.UseSetting($"AI:{Profile}:RateCardModel", "gpt-4.1-mini");
        b.UseSetting($"AI:{Profile}:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
        b.UseSetting($"AI:{Profile}:InputUsdPerMillion", "0.4"); b.UseSetting($"AI:{Profile}:OutputUsdPerMillion", "1.6");
        b.UseSetting($"AI:{Profile}:{RateCard.ImageInputTokensMaxKey}", "1600");
    });

    private static WebApplicationFactory<Program> Anthropic(ProviderFactory root) => root.WithWebHostBuilder(b =>
    {
        b.UseSetting("Anthropic:ApiKey", "fixture-anthropic-key");
        b.UseSetting($"AI:{Profile}:Provider", "anthropic"); b.UseSetting($"AI:{Profile}:Model", Claude); b.UseSetting($"AI:{Profile}:RateCardModel", Claude);
        b.UseSetting($"AI:{Profile}:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
        b.UseSetting($"AI:{Profile}:AllowedDataClasses:0", "Personal");
        b.UseSetting($"AI:{Profile}:InputUsdPerMillion", "2"); b.UseSetting($"AI:{Profile}:OutputUsdPerMillion", "4");
        b.UseSetting($"AI:{Profile}:{RateCard.ImageInputTokensMaxKey}", "1600");
    });

    private static HttpResponseMessage OpenAiReply() => new(HttpStatusCode.OK) { Content = new StringContent(
        """{"status":"completed","usage":{"input_tokens":900,"output_tokens":20},"output":[{"type":"message","content":[{"type":"output_text","text":"Fine."}]}]}""",
        Encoding.UTF8, "application/json") };

    private static HttpResponseMessage AnthropicReply() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { model = Claude, stop_reason = "end_turn",
        usage = new { input_tokens = 1500, output_tokens = 30, cache_creation_input_tokens = 0, cache_read_input_tokens = 0 },
        content = new[] { new { type = "text", text = "Fine." } } }) };

    // IMGA1: no text can collide with how the image is put into the request. A message that is exactly the old marker is sent as
    // written, with the image beside it, on both adapters.
    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task Any_message_text_is_sent_as_written_with_the_image(string provider)
    {
        var image = ImageInputGatingTests.Png(64, 48, 2_000); var operation = Guid.NewGuid(); var text = $"jarvis-image:{operation:N}";
        JsonElement sent = default;
        using var root = new ProviderFactory(async request =>
        {
            sent = (await request.Content!.ReadFromJsonAsync<JsonElement>()).Clone();
            return provider == "openai" ? OpenAiReply() : AnthropicReply();
        });
        using var host = provider == "openai" ? OpenAi(root) : Anthropic(root);
        var task = Task(image) with { OperationId = operation, Messages = [new(ChatRoles.User, text)] };
        Assert.Equal("Fine.", (await host.Services.GetRequiredService<ITextReasoningProvider>().ReasonAsync(task, default)).Text);
        var parts = (provider == "openai" ? sent.GetProperty("input") : sent.GetProperty("messages")).EnumerateArray().Last().GetProperty("content").EnumerateArray().ToArray();
        if (provider == "openai")
            Assert.Equal((text, "data:image/png;base64," + Convert.ToBase64String(image)),
                (parts[0].GetProperty("text").GetString(), parts[1].GetProperty("image_url").GetString()));
        else
            Assert.Equal((Convert.ToBase64String(image), text), (parts[0].GetProperty("source").GetProperty("data").GetString(), parts[1].GetProperty("text").GetString()));
    }

    // IMGA-L1 (ADR 0051 §5): after a provider error and after a dropped connection, nothing of the image is kept anywhere, and the
    // error says nothing of it.
    [Theory]
    [InlineData("openai", "error")]
    [InlineData("openai", "dropped")]
    [InlineData("anthropic", "error")]
    [InlineData("anthropic", "dropped")]
    public async Task A_failed_or_uncertain_call_keeps_nothing_of_the_image(string provider, string failure)
    {
        var image = ImageInputGatingTests.Png(64, 48, 3_000);
        using var root = new ProviderFactory(request => failure == "error"
            ? System.Threading.Tasks.Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}", Encoding.UTF8, "application/json") })
            : throw new HttpRequestException("connection dropped"));
        using var host = provider == "openai" ? OpenAi(root) : Anthropic(root);
        var task = Task(image);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => host.Services.GetRequiredService<ITextReasoningProvider>().ReasonAsync(task, default));
        Assert.DoesNotContain(Convert.ToBase64String(image)[..32], error.ToString());
        await AssertKeptNowhere(host.Services, image, task.OperationId);
    }
}
