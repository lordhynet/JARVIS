using System.Text;
using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0086 slice 4: the read-only core_routines voice tool, through the real tool dispatch.</summary>
public sealed class HouseholdVoiceTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly JarvisApiFactory _root = new(); private readonly WebApplicationFactory<Program> _host;
        public readonly HouseholdReminderTests.Clock Clock = new();   // Thursday 17 December 2026, 17:59 in London
        public readonly Guid Session = Guid.NewGuid();
        public Fixture() => _host = HouseholdReminderTests.Quiesced(_root).WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Clock)));
        public HouseholdRoutineService Service => _host.Services.GetRequiredService<HouseholdRoutineService>();
        public IRuntimeStore Store => _host.Services.GetRequiredService<IRuntimeStore>();
        public void Dispose() { _host.Dispose(); _root.Dispose(); }
        public Task Audio(double minutes = 5) => Store.UpdateAsync(s => { s.AudioLease = new(Session, "voice-fixture", 1, Clock.Now.AddMinutes(minutes)); return 0; });
        public Task<HouseholdRoutineView> Add(HouseholdRoutineInput input) => Service.CreateAsync(new(Guid.NewGuid(), input), default);

        public async Task<JsonElement> Call(object args, bool audio = true, InvocationOrigin origin = InvocationOrigin.Voice)
        {
            using var _ = CoreInvocationContext.Enter(origin);
            var json = await _host.Services.GetRequiredService<CoreVoiceTools>().ExecuteAsync(HouseholdRoutineService.VoiceToolName, JsonSerializer.Serialize(args), Session,
                new HashSet<Guid>(), default, default, _ => Task.FromResult(audio));
            Assert.True(Encoding.UTF8.GetByteCount(json) <= CoreVoiceTools.MaxOutputBytes, $"{Encoding.UTF8.GetByteCount(json)} bytes");
            Assert.DoesNotContain("exceeds this voice window", json);
            using var document = JsonDocument.Parse(json); return document.RootElement.Clone();
        }
        public async Task<JsonElement> Ok(object args) { var r = await Call(args); Assert.True(r.GetProperty("ok").GetBoolean(), r.ToString()); return r.GetProperty("result"); }
        public async Task<string> Refused(object args, bool audio = true, InvocationOrigin origin = InvocationOrigin.Voice)
        {
            var r = await Call(args, audio, origin); Assert.False(r.GetProperty("ok").GetBoolean(), r.ToString()); return r.GetProperty("error").GetString()!;
        }
    }
    private static object List(Guid? after = null) => new { action = "list", routine_id = after, step = (int?)null };
    private static object Read(Guid id, int? step = null) => new { action = "read", routine_id = id, step };
    private static HouseholdRoutineInput Allowed(string title) => HouseholdRoutineTests.Input(title) with { VoiceAllowed = true };
    private static Guid? Next(JsonElement list) => list.GetProperty("continueAfter") is { ValueKind: JsonValueKind.String } id ? id.GetGuid() : null;

    [Fact]
    public async Task Voice_reads_only_todays_enabled_routines_that_the_owner_allows()
    {
        using var f = new Fixture(); await f.Audio();
        var later = await f.Add(Allowed("Evening") with { Time = new(20, 0) }); var first = await f.Add(Allowed("Reset"));
        var silent = await f.Add(HouseholdRoutineTests.Input("PRIVATE_SILENT")); var off = await f.Add(Allowed("PRIVATE_OFF") with { Enabled = false });
        var friday = await f.Add(Allowed("Friday only") with { Days = [DayOfWeek.Friday] }); var gone = await f.Add(Allowed("PRIVATE_GONE"));
        await f.Service.DeleteAsync(gone.Id, 1, default); await f.Service.TickAsync(first.Id, new(1, 2, true, first.Today), default);

        var list = await f.Ok(List()); var routines = list.GetProperty("routines").EnumerateArray().ToArray();
        Assert.Equal([first.Id, later.Id], routines.Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal(("Reset", "18:00", 1, 3), (routines[0].GetProperty("title").GetString(), routines[0].GetProperty("time").GetString(), routines[0].GetProperty("stepsDone").GetInt32(), routines[0].GetProperty("steps").GetInt32()));
        Assert.Equal((2, 0), (list.GetProperty("total").GetInt32(), list.GetProperty("leftOut").GetInt32())); Assert.Null(Next(list));
        Assert.DoesNotContain("PRIVATE", list.GetRawText()); Assert.DoesNotContain("laundry", list.GetRawText());   // no step text in the list

        var read = await f.Ok(Read(first.Id));
        Assert.Equal([(1, "Start the laundry", false), (2, "Change the bedding", true), (3, "Plan the week's meals", false)],
            read.GetProperty("steps").EnumerateArray().Select(s => (s.GetProperty("number").GetInt32(), s.GetProperty("text").GetString()!, s.GetProperty("done").GetBoolean())));
        Assert.Equal(JsonValueKind.Null, read.GetProperty("nextStep").ValueKind);
        // Without consent, switched off, deleted or unknown: the same answer.
        var unknown = await f.Refused(Read(Guid.NewGuid()));
        foreach (var id in new[] { silent.Id, off.Id, gone.Id }) Assert.Equal(unknown, await f.Refused(Read(id)));
        Assert.Equal("Friday only", (await f.Ok(Read(friday.Id))).GetProperty("title").GetString());
        // Taking the consent back works at once. Reading changed nothing.
        await f.Service.UpdateAsync(first.Id, new(2, HouseholdRoutineTests.Input("Reset")), default);
        Assert.Equal(unknown, await f.Refused(Read(first.Id))); Assert.Equal(1, (await f.Ok(List())).GetProperty("total").GetInt32());
        Assert.Equal(1, (await f.Service.ListAsync(default)).Single(r => r.Id == later.Id).Revision);
    }

    [Fact]
    public async Task Voice_needs_live_unlocked_audio_and_the_declared_arguments()
    {
        using var f = new Fixture(); var routine = await f.Add(Allowed("Reset"));
        Assert.NotEmpty(await f.Refused(List()));                                                         // no audio window
        await f.Audio(-1); Assert.NotEmpty(await f.Refused(List())); await f.Audio();
        Assert.Contains("live audio", await f.Refused(List(), audio: false)); Assert.Contains("live audio", await f.Refused(List(), origin: InvocationOrigin.Agent));
        Assert.Equal(1, (await f.Ok(List())).GetProperty("total").GetInt32());
        foreach (var bad in new object[]
        {
            new { action = "tick", routine_id = routine.Id, step = 1 }, new { action = "list", routine_id = (Guid?)null, step = 1 }, new { action = "read", routine_id = (Guid?)null, step = (int?)null },
            new { action = "list" }, new { action = "read", routine_id = "not an id", step = (int?)null }, Read(routine.Id, 0), Read(routine.Id, 4),
        }) Assert.NotEmpty(await f.Refused(bad));
        Assert.Contains("list has changed", await f.Refused(List(Guid.NewGuid())));
    }

    // Twenty routines with the longest titles and twelve of the longest steps, plain and in text that escapes to the most bytes.
    [Theory, InlineData("a"), InlineData("日"), InlineData("\U0001F9FA"), InlineData("\"")]
    public async Task Every_page_fits_and_the_pages_return_everything_once(string character)
    {
        using var f = new Fixture(); await f.Audio(); var ids = new List<Guid>();
        string Fill(int length, int number) => $"{number:00}" + string.Concat(Enumerable.Repeat(character, (length - 2) / character.Length));
        for (var i = 0; i < HouseholdLimits.Routines; i++)
            ids.Add((await f.Add(Allowed(Fill(HouseholdLimits.Title, i)) with { Time = new(18, i), Steps = Enumerable.Range(1, HouseholdLimits.Steps).Select(n => Fill(HouseholdLimits.Step, n)).ToArray() })).Id);

        var listed = new List<Guid>(); Guid? after = null;
        do
        {
            var page = await f.Ok(List(after)); var got = page.GetProperty("routines").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToArray();
            Assert.NotEmpty(got); listed.AddRange(got); after = Next(page);
            Assert.Equal((HouseholdLimits.Routines, HouseholdLimits.Routines - listed.Count), (page.GetProperty("total").GetInt32(), page.GetProperty("leftOut").GetInt32()));
            Assert.Equal(listed.Count < HouseholdLimits.Routines ? listed[^1] : null, after);
        } while (after is not null);
        Assert.Equal(ids, listed);

        var steps = new List<(int, string)>(); int? next = null;
        do
        {
            var page = await f.Ok(Read(ids[0], next)); var got = page.GetProperty("steps").EnumerateArray().Select(s => (s.GetProperty("number").GetInt32(), s.GetProperty("text").GetString()!)).ToArray();
            Assert.NotEmpty(got); steps.AddRange(got); Assert.Equal(HouseholdLimits.Steps, page.GetProperty("total").GetInt32());
            next = page.GetProperty("nextStep") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : null;
        } while (next is not null);
        Assert.Equal(Enumerable.Range(1, HouseholdLimits.Steps).Select(n => (n, Fill(HouseholdLimits.Step, n))), steps);
    }

    [Fact]
    public void The_tool_only_reads_and_is_hidden_while_locked()
    {
        static string[] Names(bool locked) => CoreVoiceTools.DefinitionsFor(locked).Select(t => JsonSerializer.SerializeToElement(t).GetProperty("name").GetString()!).ToArray();
        Assert.Contains(HouseholdRoutineService.VoiceToolName, Names(false)); Assert.DoesNotContain(HouseholdRoutineService.VoiceToolName, Names(true));
        var capability = CoreVoiceTools.Capabilities.Single(c => c.Key == HouseholdRoutineService.VoiceToolName);
        Assert.Equal(CapabilityRisk.ReadOnly, capability.Risk); Assert.Contains("never turns anything on or off", capability.Description);
    }
}
