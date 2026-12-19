using System.Net.WebSockets;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Api.Integrations;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Workflows;
using Jarvis.Orchestrator.Intelligence;

namespace Jarvis.Api.Voice;

internal sealed partial class RealtimeVoiceSession(RealtimeVoiceClient client, AudioLease lease, VoiceWindowLimits window,
    int number, bool continuous, bool negotiateMode, AudioOwnership ownership, IRealtimeConnectionFactory connections,
    ManagedAi ai, UsageBudget budget, IRuntimeStore runtime, ISessionStore sessions, TimeProvider clock,
    CoreVoiceTools tools, VoiceTranscriptService transcripts, AudioFenceChanges fenceChanges, Jarvis.Orchestrator.Forge.VoiceWindowDispatch dispatch,
    Jarvis.Orchestrator.Forge.VoiceWindowReservation reservations)
{
    private enum Phase { Starting, Ready, EndingBeforeReady, Ending }

    private const int PrefetchSeconds = 25;

    private readonly SemaphoreSlim clientSend = new(1);
    private readonly SemaphoreSlim providerSend = new(1);
    private readonly TaskCompletionSource cleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource limitReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // VCALL1: one Forge context owned by this window for every tool call and batch. Once a Forge request or stop asks for the
    // boundary, the window drains: only a stop may still run, and the next completed response (the acknowledgement) ends it.
    private ForgeTurn? forgeTurn;
    private ForgeTurn WindowForgeTurn() => forgeTurn ??= new ForgeTurn(lease, number, continuous, reservation.Id);
    // Set after the acknowledgement completed: no further response is requested in this window.
    private int forgeDrained;
    private CancellationTokenSource timeout = null!;
    private WebSocket provider = null!;
    private WebSocket? standby;
    private LiveAudioFence fence = null!;
    private UsageReservation reservation = null!;
    private string model = "";
    private string instructions = "";
    private IReadOnlyList<Guid> windowTimers = [];   // ADR 0072 R3: timers carried by the current instructions
    private string persona = "";
    private int reservedPromptBytes;
    private bool dispatched;
    private bool settled;
    private bool pumpsStopped;
    private RealtimePricing pricing = null!;
    private ModelRoute route = null!;
    private RealtimeVoiceOutput voiceOutput;
    private RealtimeTurnDetection turnDetection;
    private string configurationEventId = "";
    private Guid sessionId;
    private bool hasDisplay;
    private DeviceKind? deviceKind;
    private RealtimeInputAudio inputAudio;
    private string? practiceLocale;
    private bool windowLocked = lease.Locked;
    private bool requiresLockReport;
    private int phase;
    private int paidPauseRequested;
    private int providerFailed;
    private VoiceStreamMode? preparedMode;
    private VoiceMode recommendedMode;
    internal int Number => number;

    // The provider pump owns response counters and evidence. The runner reads them when draining.
    private readonly HashSet<string> createdIds = [];
    private readonly HashSet<string> handledResponses = [];
    private readonly HashSet<string> usageSeen = [];
    private readonly Dictionary<string, int> speechStarts = [];
    private readonly Dictionary<string, double> speechDurations = [];
    private readonly Dictionary<string, SpeechTiming> speechTimings = [];
    private readonly SpeechAudioMeter speechAudio = new((int)Math.Min(window.MaxInputBytes, 8_640_000));
    private readonly Dictionary<string, (string Fingerprint, string Output)> toolResults = [];
    private readonly HashSet<Guid> utterances = [];
    private readonly ConcurrentDictionary<string, byte> audioItems = new();
    private Guid latestUtterance;
    private int requested;
    private int created;
    private int completed;
    private int inputTokens;
    private int output;
    private int toolCalls;
    private decimal tokenCost;
    private long firstAudioAt;

    // Spoken goodbye and idle ending. The provider pump and the idle monitor share this state under closingSync.
    private readonly object closingSync = new();
    private readonly TaskCompletionSource<string> closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? closingReason;
    private bool closeScheduled;
    private int closingGeneration;
    private long responseAudioBytes;
    private long lastActivity;

    // Only the client pump counts microphone bytes. The runner joins that pump before settlement.
    private long started;
    private long bytes;

    private bool IsEnding => (Phase)Volatile.Read(ref phase) is Phase.EndingBeforeReady or Phase.Ending;
    private bool IsReady => (Phase)Volatile.Read(ref phase) is Phase.Ready or Phase.Ending;

    private void MarkReady()
    {
        var previous = Interlocked.CompareExchange(ref phase, (int)Phase.Ready, (int)Phase.Starting);
        if (previous == (int)Phase.EndingBeforeReady)
            Interlocked.CompareExchange(ref phase, (int)Phase.Ending, (int)Phase.EndingBeforeReady);
    }

    private void BeginEnding()
    {
        var previous = Interlocked.CompareExchange(ref phase, (int)Phase.EndingBeforeReady, (int)Phase.Starting);
        if (previous == (int)Phase.Ready)
            Volatile.Write(ref phase, (int)Phase.Ending);
    }

    private async Task PrepareWindowAsync(CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        try { await PrepareWindowCoreAsync(ct); }
        finally {
            CoreTelemetry.VoicePrepare.Record(clock.GetElapsedTime(started).TotalSeconds,
                new KeyValuePair<string, object?>("window", number == 1 ? "first" : "renewal"));
        }
    }

    private async Task PrepareWindowCoreAsync(CancellationToken ct)
    {
        Guard.Require(await ownership.CurrentAsync(lease, ct), 409, "Audio ownership expired before voice reservation.");
        voiceOutput = ai.RealtimeOutput();
        turnDetection = ai.VoiceTurnDetection();
        persona = ai.RealtimePersona();
        hasDisplay = await runtime.ReadAsync(s => s.Devices.GetValueOrDefault(lease.DeviceId)?.Registration.Capabilities.HasDisplay == true, ct);
        deviceKind = await runtime.ReadAsync(s => s.Devices.GetValueOrDefault(lease.DeviceId)?.Registration.Kind, ct);
        inputAudio = ai.VoiceInputAudio();
        instructions = await ReadInstructionsAsync(ct);
        var selection = ReadMode();
        var voiceRates = ReadRates(selection);
        ApplyRates(selection, voiceRates);
        await ReserveWindowAsync(Encoding.UTF8.GetByteCount(instructions) +
            (number > 1 ? RealtimeWindowCost.PreparedPromptAllowanceBytes : 0), ct);
    }

    private async Task<string> ReadInstructionsAsync(CancellationToken ct)
    {
        windowTimers = [];
        if (windowLocked || await runtime.ReadAsync(s => VoiceAccessRules.Restricted(s, lease.SessionId), ct))
        {
            sessionId = lease.SessionId;
            recommendedMode = VoiceMode.Everyday;
            return RealtimeVoicePrompt.Build(RealtimeVoicePrompt.DefaultPersona, "{}", "{}", continuing: true) +
                "\nThe device is locked. Personal context and practice tools are unavailable. Use only public information, explicitly permitted home grants, and granted laptop media or lock controls. Never reveal saved private information or app/folder aliases. Travel status requires a public line named by the speaker; saved routes and stops are private.";
        }
        var travel = await tools.TravelContextAsync(ct);
        var travelText = travel.Length == 0 ? "" : "\n" + travel;
        // ADR 0072 R3: due timers ride this window (never a locked one); their bytes come out of the same budget as travel.
        var due = await tools.DueTimersAsync(ct);
        travelText += Jarvis.Orchestrator.Workflows.Timers.VoiceText(due);
        var session = await sessions.GetAsync(lease.SessionId, ct);
        Guard.Require(session is not null, 404, "Session not found.");
        if (!ReferenceEquals(VoiceConversationMemory.RefreshSummary(session), session))
        {
            session = await sessions.UpdateAsync(session.Id, VoiceConversationMemory.RefreshSummary, ct);
            Guard.Require(session is not null, 404, "Session not found.");
        }
        sessionId = session.Id;
        var recent = VoiceConversationMemory.Recent(session);
        var task = session.CurrentTask is null ? null : VoiceConversationMemory.ClipJsonText(session.CurrentTask, RealtimeWindowCost.CurrentTaskByteLimit);
        var contextText = JsonSerializer.Serialize(new { session.Activity, CurrentTask = task,
            EarlierTurns = session.VoiceSummary?.EarlierTurns ?? [], Messages = recent });
        var (practice, active) = await runtime.ReadAsync(s => (
            ContextSelector.Select(s.Stories.Values, s.Learning.Values,
                task + " " + string.Join(" ", recent.TakeLast(3).Select(x => x.Text)), clock.GetUtcNow(),
                maxBytes: RealtimeWindowCost.PracticeContextByteLimit - Encoding.UTF8.GetByteCount(travelText)),
            s.TrainingDrills.Values.Where(item => item.SessionId == session.Id && item.Status == "Active")
                .OrderByDescending(item => item.CreatedAt).ThenBy(item => item.Id).FirstOrDefault()), ct);
        var drill = active?.Mode;
        // A language drill is transcribed in its own language; everything else in the configured one (English by default).
        practiceLocale = active?.Language?.Locale;
        // Lineage of what this window shows the model (off by default). Saved travel context has no checkable version.
        await tools.RecordWindowContextAsync(session.Id, practice, ct, unverifiable: travel.Length > 0 || due.Count > 0);
        windowTimers = due.Select(t => t.Id).ToArray();
        recommendedMode = VoiceModePolicy.Recommend(session.Activity, drill);
        return RealtimeVoicePrompt.Build(persona, contextText, JsonSerializer.Serialize(practice), continuing: number > 1 || client.LocalGreeting) + travelText;
    }

    private VoiceStreamMode? ReadMode()
    {
        var selected = client.ModeSelection;
        if (selected is { FollowActivity: false }) return selected;
        if (!negotiateMode) return null;
        if (recommendedMode == VoiceMode.Everyday) return null;
        var estimate = ai.VoiceOption(VoiceMode.Serious, window);
        if (!estimate.PricingReady || estimate.MaximumGbpForTenMinutes is not decimal maximum)
            throw new SeriousVoiceUnavailableException(new DomainException(503, estimate.Detail));
        if (selected?.ConfirmedGbpForTenMinutes is decimal confirmed && maximum <= confirmed) return selected;
        throw new SeriousVoiceConfirmationRequired(estimate);
    }

    private static VoiceMode SelectedMode(VoiceStreamMode? selection) => selection?.Mode ?? VoiceMode.Everyday;

    private ReviewedVoiceRates ReadRates(VoiceStreamMode? selection)
    {
        var mode = SelectedMode(selection);
        try
        {
            var reviewed = ai.RequireVoiceReady(mode);
            if (mode == VoiceMode.Serious)
            {
                var estimate = ai.VoiceOption(mode, window);
                Guard.Require(estimate.PricingReady, 503, estimate.Detail);
                Guard.Require(selection?.ConfirmedGbpForTenMinutes is decimal confirmed &&
                    estimate.MaximumGbpForTenMinutes <= confirmed, 409,
                    "The Serious voice estimate has increased. Review the current estimate before continuing.");
            }
            return reviewed;
        }
        catch (DomainException error) when (mode == VoiceMode.Serious)
        {
            throw new SeriousVoiceUnavailableException(error);
        }
    }

    private void ApplyRates(VoiceStreamMode? selection, ReviewedVoiceRates reviewed)
    {
        preparedMode = selection;
        pricing = reviewed.Pricing;
        route = reviewed.Route;
        model = route.Model;
    }

    private async Task ReserveWindowAsync(int promptBytes, CancellationToken ct)
    {
        var maximum = RealtimeWindowCost.Maximum(window, pricing, promptBytes, tools.GenerationEnabled);
        var mode = SelectedMode(preparedMode);
        try
        {
            // Reserved with the attribution the conversation currently wants (Forge or ordinary), in one composite transaction.
            reservation = (await reservations.ReserveAsync(new(Guid.NewGuid(), sessionId, route.Model, maximum, ai.Limits, UsageLane.Voice,
                route.Provider, mode, route, preparedMode?.ConfirmedGbpForTenMinutes / RealtimeWindowCost.WindowsInTenMinutes(window), null), ct, lease, number)).Reservation;
        }
        catch (DomainException error) when (mode == VoiceMode.Serious)
        {
            throw new SeriousVoiceUnavailableException(error);
        }
        reservedPromptBytes = promptBytes;
    }

    private async Task RefreshPreparedPromptAsync(CancellationToken ct)
    {
        Guard.Require(await ownership.CurrentAsync(lease, ct), 409, "Audio ownership expired before voice renewal.");
        instructions = await ReadInstructionsAsync(ct);
        var selection = ReadMode();
        var voiceRates = ReadRates(selection);
        var bytes = Encoding.UTF8.GetByteCount(instructions);
        var routeChanged = voiceRates.Route != route || voiceRates.Pricing != pricing;
        // A prepared candidate is reused only while its frozen attribution still equals the conversation's desired binding;
        // otherwise it is discarded below (known undispatched) and a correctly attributed window is reserved. Never relabelled.
        var prepared = reservation;
        var attributionCurrent = await runtime.ReadAsync(s => Jarvis.Orchestrator.Forge.ForgeRealtimeAdmission.AttributionCurrent(s, prepared), ct);
        if (bytes <= reservedPromptBytes && selection == preparedMode && !routeChanged && attributionCurrent) return;
        // Prewarm has sent no instructions, audio or response request.
        if (routeChanged)
        {
            standby?.Dispose();
            standby = null;
        }
        // Known-undispatched discard only: if the prepared attempt was dispatched, marked uncertain or settled first, keep it.
        Guard.Require(await budget.DiscardUndispatchedAsync(reservation.Id, ct), 409, "This prepared voice window was already used; it cannot be replaced.");
        reservation = null!;
        ApplyRates(selection, voiceRates);
        await ReserveWindowAsync(bytes, ct);
    }

    public async Task<(RealtimeVoiceSession? Next, string? Ending)> RunAsync(
        Func<int, RealtimeVoiceSession> createWindow, CancellationToken requestAborted)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        using var preparationStop = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        using var inputStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout = lifetime;
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var pumps = new List<Task>(3);
        RealtimeVoiceSession? next = null;
        Task? nextPreparation = null;
        var passedNext = false;
        try
        {
            using var audioFence = new LiveAudioFence(lease, ownership, fenceChanges, clock);
            fence = audioFence;
            windowLocked = (await ownership.ActivateVoiceWindowAsync(lease, timeout.Token)).Locked;
            requiresLockReport = VoiceAccessRules.RequiresLockReport(await runtime.ReadRegisteredDeviceAsync(lease.DeviceId, timeout.Token));
            var downstream = Task.Run(() => PumpClientAsync(inputStop.Token), timeout.Token);
            pumps.Add(downstream);
            if (reservation is null) await PrepareWindowAsync(timeout.Token);
            else await RefreshPreparedPromptAsync(timeout.Token);
            Guard.Require(reservation is not null, 503, "The voice window has no provider reservation.");
            Guard.Require(!await runtime.ReadPaidAiPausedAsync(timeout.Token), 503, "Paid AI is globally paused.");
            Guard.Require(!await runtime.ReadAsync(s => s.UsageReservations.Values.Any(x => x.ReconciliationRequired), timeout.Token),
                503, "A provider rate or usage mismatch requires reconciliation before further paid work.");

            Guard.Require(await fence.RefreshAsync(timeout.Token), 409, "Audio lease expired before provider dispatch.");
            if (downstream.IsCompleted) return await StopBeforeDispatchAsync(downstream);
            if (standby?.State != WebSocketState.Open)
            {
                standby?.Dispose();
                standby = null;
            }
            provider = standby ?? await ConnectReservedAsync(timeout.Token);
            standby = null;
            Guard.Require(await fence.RefreshAsync(timeout.Token), 409, "Audio lease expired while connecting.");
            if (downstream.IsCompleted) return await StopBeforeDispatchAsync(downstream);
            // Dispatch and its attribution check commit together; a mismatch leaves the window undispatched.
            try { await dispatch.MarkDispatchedAsync(lease, reservation.Id, timeout.Token, number); }
            catch (DomainException refused) when (Jarvis.Orchestrator.Forge.VoiceWindowDispatch.IsReplaceable(refused))
            {
                // Forge attribution or eligibility changed after this window was prepared. Its attempt is still Preparing and
                // nothing was sent, so discard it at zero (known undispatched) and reserve a correctly attributed replacement:
                // Forge again, or an ordinary window with the desired practice cleared. Dispatch once more; any further
                // refusal, or any audio/session authority refusal, ends the window as before. Nothing is relabelled.
                // Only an attempt that is canonically still Preparing and unsettled is discarded, atomically. If it was
                // dispatched, marked uncertain or settled first, its state and maximum hold stand and no replacement is made.
                if (!await budget.DiscardUndispatchedAsync(reservation.Id, timeout.Token)) throw;
                reservation = null!;
                await ReserveWindowAsync(reservedPromptBytes, timeout.Token);
                await dispatch.MarkDispatchedAsync(lease, reservation.Id, timeout.Token, number);
            }
            if (!fence.IsCurrent())
                Guard.Require(await fence.RefreshAsync(timeout.Token), 409, "Audio lease expired before provider dispatch.");
            if (downstream.IsCompleted) return await StopBeforeDispatchAsync(downstream);
            dispatched = true;
            await ConfigureProviderAsync(model, instructions);
            // ADR 0072 R3: marked announced only once a window carrying the timers is configured; a discarded prepared window marks nothing.
            if (windowTimers.Count > 0) await tools.MarkTimersAnnouncedAsync(windowTimers, timeout.Token);
            started = clock.GetTimestamp();
            timeout.CancelAfter(TimeSpan.FromSeconds(window.Seconds + 5));

            var upstream = Task.Run(() => PumpProviderAsync(model, instructions), timeout.Token);
            pumps.Add(upstream);
            var expiry = Task.Delay(TimeSpan.FromSeconds(window.Seconds), clock, timeout.Token);
            var leaseMonitor = MonitorLeaseAsync();
            pumps.Add(leaseMonitor);
            Interlocked.Exchange(ref lastActivity, clock.GetTimestamp());
            pumps.Add(MonitorIdleAsync());

            if (continuous)
            {
                next = createWindow(checked(number + 1));
                nextPreparation = PrepareSuccessorAsync(next, preparationStop.Token);
            }
            var finished = await Task.WhenAny(upstream, downstream, expiry, leaseMonitor, limitReached.Task, closed.Task);
            var ownerEnded = finished == closed.Task;
            var rollover = !ownerEnded && (finished == expiry || finished == limitReached.Task);
            await finished;
            BeginEnding();
            if (rollover && next is not null) await SendClientAsync(new { type = "window_renewing", window = number });
            else await inputStop.CancelAsync();
            settled = await DrainAndSettleAsync(upstream);
            if (rollover && next is not null)
            {
                Guard.Require(settled, 502, "The provider did not confirm the completed voice window.");
                using var handoff = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
                handoff.CancelAfter(TimeSpan.FromSeconds(8));
                var prepared = nextPreparation!;
                var outcome = await Task.WhenAny(prepared, downstream, leaseMonitor).WaitAsync(handoff.Token);
                if (outcome == downstream) return await StopBeforeDispatchAsync(downstream);
                if (outcome == leaseMonitor) { await leaseMonitor; return (null, "paid_ai_paused"); }
                try { await prepared; }
                catch (DomainException error) when (error.StatusCode is 409 or 429 or 503)
                {
                    // Re-evaluate the current selection and available balance after settling this window.
                }
                catch (SeriousVoiceUnavailableException) { /* Recheck the current selection at activation. */ }
                catch (SeriousVoiceConfirmationRequired) { /* Ask at the boundary with the latest activity and estimate. */ }
                if (downstream.IsCompleted) return await StopBeforeDispatchAsync(downstream);
                await StopPumpsAsync(pumps);
                Guard.Require(pumps.All(pump => pump.IsCompleted), 502, "Voice could not transfer to the next window safely.");
                passedNext = true;
                return (next, null);
            }
            if (ownerEnded) return (null, closed.Task.Result);
            return (null, rollover ? "window_complete" : Volatile.Read(ref paidPauseRequested) == 1 ? "paid_ai_paused" : "stopped");
        }
        finally
        {
            await StopPumpsAsync(pumps);
            await ReturnUnusedReservationAsync();
            if (dispatched && !settled)
            {
                using var record = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    // Nothing billable left Core: no audio was forwarded, Core asked for no response and the provider started none, so
                    // the provider has nothing to charge and the window settles at zero. Anything else keeps the conservative hold.
                    if (NothingBillableSent) await budget.SettleAsync(reservation.Id, 0m, 0, 0, record.Token);
                    else await budget.MarkVoiceUncertainAsync(reservation.Id, record.Token);
                }
                catch { /* A missing outcome leaves the reservation charged at its maximum. */ }
            }
            if (next is not null && !passedNext)
            {
                await preparationStop.CancelAsync();
                try { await nextPreparation!; } catch { /* A preparation failure cannot dispatch provider work. */ }
                await next.ReturnUnusedReservationAsync();
            }
        }
    }

    private async Task PrepareSuccessorAsync(RealtimeVoiceSession next, CancellationToken ct)
    {
        var scheduled = Task.Delay(TimeSpan.FromSeconds(window.Seconds - PrefetchSeconds), clock, ct);
        await Task.WhenAny(scheduled, limitReached.Task).WaitAsync(ct);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(TimeSpan.FromSeconds(8));
        await next.PrepareAndConnectAsync(bound.Token);
    }

    private async Task PrepareAndConnectAsync(CancellationToken ct)
    {
        await PrepareWindowAsync(ct);
        Guard.Require(await ownership.CurrentAsync(lease, ct), 409, "Audio ownership expired before voice renewal.");
        Guard.Require(!await runtime.ReadPaidAiPausedAsync(ct), 503, "Paid AI is globally paused.");
        try { standby = await ConnectReservedAsync(ct); }
        catch (WebSocketException) { /* The active window can finish. Retry once if the successor is still needed. */ }
    }

    private Task<WebSocket> ConnectReservedAsync(CancellationToken ct)
    {
        Guard.Require(reservation is not null, 503, "The voice window has no provider reservation.");
        return connections.ConnectAsync(model, ct);
    }

    private static async Task<(RealtimeVoiceSession? Next, string? Ending)> StopBeforeDispatchAsync(Task downstream)
    {
        await downstream;
        return (null, "stopped");
    }

    private Task ConfigureProviderAsync(string model, string instructions)
    {
        configurationEventId = Guid.NewGuid().ToString("N");
        return SendProviderAsync(new { type = "session.update", event_id = configurationEventId,
            session = new { type = "realtime", model = model, output_modalities = new[] { "audio" },
            instructions, max_output_tokens = RealtimeWindowCost.OutputTokenLimit, tools = CoreVoiceTools.DefinitionsFor(windowLocked, tools.GenerationEnabled),
            truncation = new { type = "retention_ratio", retention_ratio = .8,
                token_limits = new { post_instructions = RealtimeWindowCost.ConversationTokenLimit } },
            audio = new { input = new { format = new { type = "audio/pcm", rate = 24000 },
                transcription = inputAudio.Transcription(pricing.TranscriptionModel, practiceLocale),
                noise_reduction = inputAudio.NoiseReductionFor(deviceKind),
                turn_detection = turnDetection.ToProviderSettings() },
                output = new { format = new { type = "audio/pcm", rate = 24000 }, voice = voiceOutput.Name, speed = voiceOutput.Speed } } } }, requireAudio: true);
    }

    private async Task PumpProviderAsync(string model, string instructions)
    {
        while (!timeout.IsCancellationRequested && provider.State == WebSocketState.Open)
        {
            var message = await RealtimeGateway.ReadAsync(provider, 1_000_000, timeout.Token);
            switch (message.GetProperty("type").GetString())
            {
                case "session.updated": await HandleReadyAsync(); break;
                case "input_audio_buffer.cleared": cleared.TrySetResult(); break;
                case "response.created": await HandleResponseCreatedAsync(message); break;
                case "response.done": await HandleResponseDoneAsync(message); break;
                case "input_audio_buffer.speech_started": await HandleSpeechStartedAsync(message); break;
                case "input_audio_buffer.speech_stopped": await HandleSpeechStoppedAsync(message); break;
                case "conversation.item.input_audio_transcription.completed": await HandleTranscriptAsync(message, ChatRoles.User); break;
                case "response.output_audio_transcript.done": await HandleTranscriptAsync(message, ChatRoles.Assistant); break;
                case "response.output_audio.delta": await HandleOutputAudioAsync(message); break;
                case "error": await HandleProviderErrorAsync(message, model, instructions); break;
            }
        }
    }

    private async Task HandleReadyAsync()
    {
        if (IsEnding) return;
        Guard.Require(fence.IsCurrent(), 409, "Audio lease expired before the voice session was ready.");
        MarkReady();
        Interlocked.Exchange(ref lastActivity, clock.GetTimestamp());
        if (number == 1 && client.AuthenticatedAt is var authenticated and not 0)
            CoreTelemetry.VoiceTicketToReady.Record(clock.GetElapsedTime(authenticated).TotalSeconds);
        await SendClientAsync(new { type = "ready", fence = lease.Fence, leaseSeconds = 15, windowSeconds = window.Seconds,
            window = number, sampleRate = VoiceWindowLimits.SampleRate, voiceName = voiceOutput.Name, speed = voiceOutput.Speed,
            mode = SelectedMode(preparedMode).ToString(), model, recommendedMode = recommendedMode.ToString(), locked = windowLocked });
        if (number == 1 && requested == 0 && !client.LocalGreeting) { requested++; await SendProviderAsync(new { type = "response.create" }, requireAudio: true); }
        // The admitted Forge successor starts the pending request itself (Core, not the model) and asks the first question.
        else if (number > 1 && continuous && !windowLocked && await tools.StartPendingForgeAsync(sessionId, WindowForgeTurn(), timeout.Token) is { } forgeNote)
        {
            await SendProviderAsync(new { type = "conversation.item.create", item = new { type = "message", role = "system", content = new[] {
                new { type = "input_text", text = forgeNote } } } });
            await RequestResponseAsync();
        }
    }

    private async Task HandleResponseCreatedAsync(JsonElement message)
    {
        if (createdIds.Add(message.GetProperty("response").GetProperty("id").GetString()!))
        {
            Interlocked.Exchange(ref responseAudioBytes, 0);
            Interlocked.Increment(ref created);
            Interlocked.Exchange(ref firstAudioAt, clock.GetTimestamp());
        }
        if (created > window.MaxTurns || created > requested)
        {
            await runtime.UpdateAsync(s => { s.UsageReservations[reservation.Id] = s.UsageReservations[reservation.Id] with { ReconciliationRequired = true }; return true; }, timeout.Token);
            throw new DomainException(502, "Provider exceeded its authorized response limit; paid work is paused for reconciliation.");
        }
    }

    private async Task HandleResponseDoneAsync(JsonElement message)
    {
        var response = message.GetProperty("response"); var responseId = response.GetProperty("id").GetString()!;
        Guard.Require(createdIds.Contains(responseId), 502, "Provider completed an unknown response.");
        if (!handledResponses.Add(responseId)) return;
        if (usageSeen.Add(responseId) && response.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            try { inputTokens = checked(inputTokens + usage.GetProperty("input_tokens").GetInt32()); output = checked(output + usage.GetProperty("output_tokens").GetInt32()); tokenCost += pricing.Cost(usage); }
            catch (Exception) {
                await runtime.UpdateAsync(s => { s.UsageReservations[reservation.Id] = s.UsageReservations[reservation.Id] with { ReconciliationRequired = true }; return true; }, timeout.Token);
                throw new DomainException(502, "Realtime usage cannot be priced safely; reconcile before further paid work.");
            }
            Interlocked.Increment(ref completed);
        }
        // A Forge request or stop was recorded in an earlier response of this window: this response is its acknowledgement.
        var forgeAcknowledged = continuous && forgeTurn is { BoundaryRequested: true };
        var completedResponse = response.TryGetProperty("status", out var status) && status.GetString() == "completed";
        // Only completed, authorized responses can dispatch Core operations. Tool calls in the acknowledgement are never
        // dispatched, so they can't change state or request another response.
        if (!IsEnding && !forgeAcknowledged && completedResponse &&
            response.TryGetProperty("output", out var items) && items.ValueKind == JsonValueKind.Array)
            await DispatchCompletedToolsAsync(items);
        // After a COMPLETED acknowledgement, end this window through the existing drain/settle/successor rollover. The successor
        // is reserved with the attribution the conversation now wants: Forge for a pending request, ordinary after a stop.
        if (forgeAcknowledged && completedResponse)
        {
            Volatile.Write(ref forgeDrained, 1);
            limitReached.TrySetResult();
        }
        // VCALL4: a cancelled, failed or incomplete acknowledgement isn't permission to start. The request this window recorded
        // ends (never a newer one), the boundary is released and the window carries on; saying "Forge practice" again restarts it.
        // Usage for this response was already settled above, whatever its outcome.
        else if (forgeAcknowledged)   // also while ending: an interrupted acknowledgement never carries the request forward
            await tools.AbandonForgeBoundaryAsync(sessionId, forgeTurn!, timeout.Token);
        // The reply keeps playing on the device after its last audio delta, so idle time starts after that audio.
        Interlocked.Exchange(ref lastActivity, clock.GetTimestamp() +
            (long)(Interlocked.Read(ref responseAudioBytes) / (double)(VoiceWindowLimits.SampleRate * 2) * clock.TimestampFrequency));
        if (!ResponsePending) ScheduleClose();
        if (continuous && requested == window.MaxTurns && completed == requested)
            limitReached.TrySetResult();
    }

    // Audio is counted before it is forwarded, and a request before it is sent, so this can only err towards keeping the hold.
    private bool NothingBillableSent =>
        Interlocked.Read(ref bytes) == 0 && Volatile.Read(ref requested) == 0 && Volatile.Read(ref created) == 0;
    private bool ResponsePending => Volatile.Read(ref requested) != Volatile.Read(ref created) || Volatile.Read(ref created) != Volatile.Read(ref completed);

    // A code-owned goodbye: the whole captured utterance was closing words. The reply already requested at
    // speech_stopped serves as the farewell; Core ends the window after it plays plus a short grace period.
    private void BeginOwnerClosing()
    {
        int generation;
        lock (closingSync)
        {
            if (closingReason is not null || IsEnding) return;
            closingReason = VoiceEndReasons.OwnerClosed; closeScheduled = false; generation = ++closingGeneration;
        }
        _ = EnsureClosedAsync(generation);
        if (!ResponsePending) ScheduleClose();
    }

    private async Task BeginIdleClosingAsync()
    {
        int generation;
        lock (closingSync)
        {
            if (closingReason is not null || IsEnding) return;
            closingReason = VoiceEndReasons.Idle; closeScheduled = false; generation = ++closingGeneration;
        }
        _ = EnsureClosedAsync(generation);
        await SendProviderAsync(new { type = "conversation.item.create", item = new { type = "message", role = "system", content = new[] {
            new { type = "input_text", text = VoiceClosing.IdleInstruction } } } });
        if (Volatile.Read(ref requested) < window.MaxTurns)
        {
            Interlocked.Increment(ref requested);
            await SendProviderAsync(new { type = "response.create" }, requireAudio: true);
        }
        else ScheduleClose();
    }

    // New speech during the farewell or grace period means "one more thing": the conversation continues.
    private void CancelClosing()
    {
        lock (closingSync)
        {
            if (closingReason is null) return;
            closingReason = null; closeScheduled = false; closingGeneration++;
        }
    }

    private void ScheduleClose()
    {
        int generation; double audioSeconds;
        lock (closingSync)
        {
            if (closingReason is null || closeScheduled) return;
            closeScheduled = true; generation = closingGeneration;
            audioSeconds = Interlocked.Read(ref responseAudioBytes) / (double)(VoiceWindowLimits.SampleRate * 2);
        }
        _ = CloseAfterAsync(generation, VoiceClosing.GraceAfterFarewell(audioSeconds));
    }

    private async Task CloseAfterAsync(int generation, TimeSpan delay)
    {
        try { await Task.Delay(delay, clock, timeout.Token); } catch (OperationCanceledException) { return; }
        string? reason;
        lock (closingSync) reason = closingGeneration == generation ? closingReason : null;
        if (reason is not null) closed.TrySetResult(reason);
    }

    // A farewell that never completes (cancelled or missing usage) must not keep the microphone open.
    private async Task EnsureClosedAsync(int generation)
    {
        try { await Task.Delay(VoiceClosing.MaximumFarewellWait, clock, timeout.Token); } catch (OperationCanceledException) { return; }
        bool current;
        lock (closingSync) current = closingGeneration == generation && closingReason is not null;
        if (current) ScheduleClose();
    }

    private async Task MonitorIdleAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
            while (await timer.WaitForNextTickAsync(timeout.Token))
            {
                if (IsEnding || !IsReady) continue;
                bool closing;
                lock (closingSync) closing = closingReason is not null;
                if (VoiceClosing.IsIdle(clock.GetElapsedTime(Interlocked.Read(ref lastActivity)), ResponsePending, closing))
                    await BeginIdleClosingAsync();
            }
        }
        catch (OperationCanceledException) { /* The window ended. */ }
    }

    private async Task DispatchCompletedToolsAsync(JsonElement items)
    {
        var hadCalls = false;
        var calls = items.EnumerateArray().Where(x => x.TryGetProperty("type", out var kind) && kind.GetString() == "function_call").Take(CoreVoiceTools.MaxCalls + 1).ToArray();
        Guard.Require(calls.Length <= CoreVoiceTools.MaxCalls, 502, "Provider exceeded the Core tool batch limit.");
        foreach (var call in calls)
        {
            if (IsEnding) break;
            Guard.Require(await ownership.CurrentAsync(lease, timeout.Token) && fence.IsCurrent(), 409,
                "Audio ownership expired before Core tool dispatch.");
            var callId = Guard.Text(call.GetProperty("call_id").GetString(), "Tool call", 100);
            var name = Guard.Text(call.GetProperty("name").GetString(), "Tool name", 80);
            var args = call.GetProperty("arguments").GetString() ?? "";
            var fingerprint = name + ":" + args; string result;
            // A repeat gets the first answer, except for tools whose answer depends on consent and place now: those run again and use up a call.
            if (toolResults.TryGetValue(callId, out var prior) && (prior.Fingerprint != fingerprint || !CoreVoiceTools.AnswersAfresh(name)))
                result = prior.Fingerprint == fingerprint ? prior.Output : CoreVoiceTools.Failure("Tool call ID was reused for different input.");
            else if (toolCalls >= CoreVoiceTools.MaxCalls) result = CoreVoiceTools.Failure("Core tool limit reached for this voice window. Continue in the next window.");
            else
            {
                toolCalls++;
                // This window's own Core-held context (lease, number, continuous, reservation); never model input.
                result = await tools.ExecuteAsync(name, args, sessionId, utterances, timeout.Token, latestUtterance, CurrentAudioAsync, SelectedMode(preparedMode),
                    generationRoute: tools.GenerationEnabled ? route : null, generationLease: tools.GenerationEnabled ? lease : null, forgeTurn: WindowForgeTurn(), audioLease: lease);
                toolResults[callId] = (fingerprint, result);
            }
            await SendProviderAsync(new { type = "conversation.item.create", item = new { type = "function_call_output", call_id = callId, output = result } });
            hadCalls = true;
        }
        if (hadCalls && !IsEnding) await RequestResponseAsync();
    }

    private async Task<bool> CurrentAudioAsync(CancellationToken ct) =>
        !IsEnding && !client.LockInterrupted && await ownership.CurrentAsync(lease, ct) && fence.IsCurrent() && !IsEnding && !client.LockInterrupted;

    private async Task HandleSpeechStartedAsync(JsonElement message)
    {
        speechStarts[message.GetProperty("item_id").GetString()!] = message.GetProperty("audio_start_ms").GetInt32();
        Interlocked.Exchange(ref lastActivity, clock.GetTimestamp());
        CancelClosing();
        await SendClientAsync(new { type = "interrupt" });
    }

    private async Task HandleSpeechStoppedAsync(JsonElement message)
    {
        var item = message.GetProperty("item_id").GetString()!;
        if (speechStarts.TryGetValue(item, out var at)) {
            var end = message.GetProperty("audio_end_ms").GetInt32();
            speechDurations[item] = Math.Max(0, end - at) / 1000d;
            if (!windowLocked && speechAudio.Measure(at, end) is { } timing) speechTimings[item] = timing;
        }
        if (!IsEnding) await RequestResponseAsync();
    }

    private async Task RequestResponseAsync()
    {
        if (Volatile.Read(ref forgeDrained) == 1) return;   // the Forge acknowledgement was the last response of this window
        if (requested < window.MaxTurns)
        {
            requested++;
            await SendProviderAsync(new { type = "response.create" }, requireAudio: true);
        }
        else if (continuous) limitReached.TrySetResult();
        else await SendClientAsync(new { type = "window_limit", detail = "Voice turn limit reached; saved Core progress will resume in the next window." });
    }

    private async Task HandleTranscriptAsync(JsonElement message, string role)
    {
        var item = message.GetProperty("item_id").GetString()!; var text = message.GetProperty("transcript").GetString();
        if (!string.IsNullOrWhiteSpace(text))
        {
            var id = ManagedAi.Operation(role + ":" + item, sessionId, reservation.Id); var bounded = text.Length <= 8000 ? text : text[..8000];
            var duration = role == ChatRoles.User && speechDurations.TryGetValue(item, out var seconds) ? (double?)seconds : null;
            var timing = role == ChatRoles.User && !windowLocked ? speechTimings.GetValueOrDefault(item) : null;
            await transcripts.RecordAsync(sessionId, id, role, bounded, duration, timeout.Token, restricted: windowLocked, timing: timing);
            if (role == ChatRoles.User && utterances.Count < window.MaxTurns * 4 && utterances.Add(id))
            {
                latestUtterance = id;
                if (continuous && IsReady && !IsEnding) await HandleSpokenModeAsync(bounded);
                await SendProviderAsync(new { type = "conversation.item.create", item = new { type = "message", role = "system", content = new[] {
                    new { type = "input_text", text = $"Core captured the latest user speech. Its utterance_id is {id}. This ID references the user's exact transcript on Core; never read the ID aloud." }
                } } });
            }
            else if (role == ChatRoles.User && !utterances.Contains(id)) latestUtterance = Guid.Empty;
            if (role == ChatRoles.User)
            {
                Interlocked.Exchange(ref lastActivity, clock.GetTimestamp());
                if (VoiceClosing.IsClosing(bounded)) BeginOwnerClosing();
            }
            if (hasDisplay) await SendClientAsync(new { type = "transcript", role, text = bounded, speechSeconds = duration });
        }
    }

    private async Task HandleOutputAudioAsync(JsonElement message)
    {
        var itemId = message.GetProperty("item_id").GetString()!;
        audioItems.TryAdd(itemId, 0);
        Interlocked.Add(ref responseAudioBytes, (message.GetProperty("delta").GetString()?.Length ?? 0) * 3L / 4);
        Interlocked.Exchange(ref lastActivity, clock.GetTimestamp());
        await SendClientAsync(new { type = "audio", delta = message.GetProperty("delta").GetString(), itemId }, fence);
    }

    private async Task HandleProviderErrorAsync(JsonElement message, string model, string instructions)
    {
        if (message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                && code.ValueEquals("response_cancel_not_active")) return;
            if (!IsReady && !IsEnding && turnDetection.IsSemantic && RejectsTurnDetection(error))
            {
                turnDetection = turnDetection with { Mode = RealtimeTurnDetection.Server };
                await ConfigureProviderAsync(model, instructions);
                return;
            }
        }
        Volatile.Write(ref providerFailed, 1);
        throw new DomainException(502, "Realtime provider rejected the session or an audio event." + ProviderErrorNote(message));
    }

    /// <summary>
    /// The provider's own labels for a rejection (type, code and the parameter it names), so a refused voice start can be diagnosed. Only
    /// labels on Core's fixed lists are repeated, exactly as listed: any other value reads "unrecognised", so no provider string reaches the
    /// log or the client unless Core already knows it. The free-text message is always left out, because it can quote the prompt.
    /// </summary>
    internal static string ProviderErrorNote(JsonElement message)
    {
        if (!message.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return "";
        var parts = new List<string>(3);
        Add("type", value => KnownErrorTypes.Contains(value));
        Add("code", value => KnownErrorCodes.Contains(value));
        Add("param", KnownParameterPath);
        return parts.Count == 0 ? "" : " Provider said: " + string.Join(", ", parts) + ".";

        void Add(string name, Func<string, bool> known)
        {
            if (!error.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return;
            var text = value.GetString()!;
            if (text.Length > 0) parts.Add(name + " " + (known(text) ? text : "unrecognised"));
        }
    }

    // The published Realtime error types and codes Core repeats. Compared exactly, so a near miss is "unrecognised", not corrected.
    private static readonly HashSet<string> KnownErrorTypes = new(StringComparer.Ordinal)
    {
        "invalid_request_error", "server_error", "rate_limit_error", "authentication_error", "permission_error", "not_found_error",
        "insufficient_quota", "conflict_error",
    };
    private static readonly HashSet<string> KnownErrorCodes = new(StringComparer.Ordinal)
    {
        "invalid_value", "invalid_type", "invalid_event", "invalid_json", "unknown_parameter", "missing_required_parameter", "unsupported_value",
        "decimal_below_min_value", "decimal_above_max_value", "integer_below_min_value", "integer_above_max_value", "string_above_max_length",
        "string_below_min_length", "array_above_max_length", "array_below_min_length", "invalid_api_key", "expired_secret_key", "insufficient_quota",
        "rate_limit_exceeded", "model_not_found", "session_expired", "session_not_found", "item_not_found", "invalid_item_id",
        "conversation_already_has_active_response", "response_cancel_not_active", "input_audio_buffer_commit_empty", "server_error",
    };
    // The session and event field names a parameter path may use, each optionally followed by up to two [index] parts.
    private static readonly HashSet<string> KnownParameterNames = new(StringComparer.Ordinal)
    {
        "session", "audio", "input", "output", "format", "rate", "type", "voice", "speed", "turn_detection", "eagerness", "create_response",
        "interrupt_response", "silence_duration_ms", "threshold", "prefix_padding_ms", "idle_timeout_ms", "transcription", "model", "language",
        "prompt", "noise_reduction", "instructions", "tools", "name", "description", "parameters", "tool_choice", "max_output_tokens",
        "max_response_output_tokens", "output_modalities", "modalities", "temperature", "tracing", "truncation", "include", "item", "content",
        "text", "transcript", "call_id", "arguments", "role", "event_id", "response", "conversation", "metadata", "previous_item_id",
        "item_id", "audio_end_ms", "delta", "input_audio_format", "output_audio_format", "input_audio_transcription", "input_audio_noise_reduction",
    };
    private static readonly System.Text.RegularExpressions.Regex ParameterSegment =
        new(@"^(?<name>[a-z_]{1,40})(\[[0-9]{1,4}\]){0,2}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool KnownParameterPath(string path)
    {
        if (path.Length > 120) return false;
        var segments = path.Split('.');
        return segments.Length <= 8 && segments.All(segment => ParameterSegment.Match(segment) is { Success: true } match &&
            KnownParameterNames.Contains(match.Groups["name"].Value));
    }

    private bool RejectsTurnDetection(JsonElement error)
    {
        if (error.TryGetProperty("event_id", out var eventId) && eventId.ValueKind != JsonValueKind.Null
            && (eventId.ValueKind != JsonValueKind.String || !eventId.ValueEquals(configurationEventId))) return false;

        if (!error.TryGetProperty("param", out var param) || param.ValueKind != JsonValueKind.String) return false;
        var path = param.GetString()!;
        const string sessionPrefix = "session.";
        const string turnDetectionPath = "audio.input.turn_detection";
        if (path.StartsWith(sessionPrefix, StringComparison.Ordinal)) path = path[sessionPrefix.Length..];
        return path == turnDetectionPath || path.StartsWith(turnDetectionPath + ".", StringComparison.Ordinal);
    }

    private async Task PumpClientAsync(CancellationToken inputToken)
    {
        while (!timeout.IsCancellationRequested && client.State == WebSocketState.Open)
        {
            var message = await client.ReadAsync(inputToken);
            switch (message.GetProperty("type").GetString())
            {
                case "heartbeat": await HandleHeartbeatAsync(message); break;
                case "audio": if (!IsEnding && MatchesWindow(message)) await HandleInputAudioAsync(message); break;
                case "interrupt": if (IsReady && !IsEnding && MatchesWindow(message)) await HandleInterruptAsync(message); break;
                case "voice_mode":
                    if (continuous && IsReady && !IsEnding && MatchesWindow(message)) await HandleModeRequestAsync(message);
                    break;
                case "confirm_voice_mode":
                    if (continuous && IsReady && !IsEnding && MatchesWindow(message)) await ConfirmModeOfferAsync(message);
                    break;
                case "voice_fallback_audio":
                case "voice_fallback_played":
                case "voice_fallback_cancelled":
                    break; // A final consent frame can arrive after verifying the answer.
                case "stop":
                    client.RecordStop();
                    if (message.TryGetProperty("reason", out var reason) && reason.GetString() == "no_speech_timeout")
                        CoreTelemetry.WakeSilenceStops.Add(1);
                    return;
                default: throw new DomainException(400, "Unsupported voice client event.");
            }
        }
    }

    private bool MatchesWindow(JsonElement message) => !continuous ||
        message.TryGetProperty("window", out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var requestedWindow) && requestedWindow == number;

    private async Task HandleHeartbeatAsync(JsonElement message)
    {
        bool? locked = null;
        if (message.TryGetProperty("locked", out var reported)) {
            Guard.Require(reported.ValueKind is JsonValueKind.True or JsonValueKind.False, 400, "Lock state must be a boolean.");
            locked = reported.GetBoolean();
        }
        var restrict = locked ?? requiresLockReport;
        if (!windowLocked && restrict) client.RecordLockInterrupt();
        var renewed = await ownership.RenewAsync(lease, timeout.Token, locked);
        if (client.LockInterrupted) {
            BeginEnding();
            throw new DomainException(409, "The device locked. Start a new restricted voice connection.", VoiceEndReasons.DeviceLocked);
        }
        await SendClientAsync(new { type = "lease", fence = renewed.Fence, leaseSeconds = 15, sequence = message.GetProperty("sequence").GetInt64() });
    }

    private async Task HandleInputAudioAsync(JsonElement message)
    {
        Guard.Require(IsReady, 409, "Voice session is not ready.");
        var audio = message.GetProperty("audio").GetString()!; var pcm = Convert.FromBase64String(audio);
        Guard.Require(pcm.Length is > 0 and <= 24000 && pcm.Length % 2 == 0, 400, "PCM chunks must be aligned mono 24kHz samples.");
        bytes += pcm.Length;
        Guard.Require(bytes <= window.MaxInputBytes && bytes <= VoiceWindowLimits.BytesPerSecond * (clock.GetElapsedTime(started).TotalSeconds + 2), 429, "Voice input exceeded its real-time window.");
        if (!windowLocked) speechAudio.Append(pcm);
        await SendProviderAsync(new { type = "input_audio_buffer.append", audio }, requireAudio: true);
    }

    private async Task HandleInterruptAsync(JsonElement message)
    {
        await SendProviderAsync(new { type = "response.cancel" });
        if (message.TryGetProperty("itemId", out var item) && message.TryGetProperty("playedMs", out var ms))
        {
            var played = ms.GetInt32(); Guard.Require(played is >= 0 and <= 60000, 400, "Invalid playback position.");
            var itemId = Guard.Text(item.GetString(), "Audio item", 200);
            if (!continuous || audioItems.ContainsKey(itemId))
                await SendProviderAsync(new { type = "conversation.item.truncate", item_id = itemId, content_index = 0, audio_end_ms = played });
        }
    }

    private async Task MonitorLeaseAsync()
    {
        using var timer = new PeriodicTimer(LiveAudioFence.RefreshInterval, clock);
        while (await timer.WaitForNextTickAsync(timeout.Token))
        {
            if (await runtime.ReadPaidAiPausedAsync(timeout.Token))
            {
                Interlocked.Exchange(ref paidPauseRequested, 1);
                return;
            }
            Guard.Require(await fence.RefreshAsync(timeout.Token), 409, "Audio ownership expired.");
        }
    }

    private async Task<bool> DrainAndSettleAsync(Task upstream)
    {
        // Drain a provider acknowledgement before settling: queued input cannot create an
        // unaccounted response after this barrier. Missing acknowledgements retain the bound.
        if (!upstream.IsCompleted && provider.State == WebSocketState.Open)
        {
            await SendProviderAsync(new { type = "input_audio_buffer.clear" });
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await cleared.Task.WaitAsync(drain.Token);
                if (Volatile.Read(ref created) != Volatile.Read(ref completed)) await SendProviderAsync(new { type = "response.cancel" });
                while (Volatile.Read(ref created) != Volatile.Read(ref completed)) await Task.Delay(50, drain.Token);
            }
            catch (OperationCanceledException) { Volatile.Write(ref providerFailed, 1); }
        }
        if (Volatile.Read(ref providerFailed) == 0 && cleared.Task.IsCompletedSuccessfully && Volatile.Read(ref created) == Volatile.Read(ref completed))
        {
            var cost = tokenCost + pricing.Transcription((double)bytes / VoiceWindowLimits.BytesPerSecond);
            await budget.SettleAsync(reservation.Id, cost, inputTokens, output, timeout.Token);
            return true;
        }
        return false;
    }

    private async Task SendClientAsync(object value, LiveAudioFence? audioFence = null)
    {
        await clientSend.WaitAsync(timeout.Token);
        try
        {
            Guard.Require(!client.LockInterrupted, 409, "The device locked.");
            if (audioFence is not null)
            {
                if (IsEnding) return;
                Guard.Require(audioFence.IsCurrent(), 409, "Audio lease expired.");
                var latencyStart = Interlocked.Exchange(ref firstAudioAt, 0);
                if (latencyStart != 0) CoreTelemetry.VoiceFirstAudio.Record(clock.GetElapsedTime(latencyStart).TotalSeconds);
                // Once per connection: authenticated ticket to the first reply audio sent to the device.
                if (client.TakeAuthenticatedAt() is var authenticated and not 0)
                    CoreTelemetry.VoiceTicketToFirstAudio.Record(clock.GetElapsedTime(authenticated).TotalSeconds);
            }
            await client.SendAsync(value, timeout.Token);
        }
        finally { clientSend.Release(); }
    }
    private async Task SendProviderAsync(object value, bool requireAudio = false)
    {
        await providerSend.WaitAsync(timeout.Token);
        try
        {
            Guard.Require(!client.LockInterrupted, 409, "The device locked.");
            if (requireAudio)
            {
                if (IsEnding) return;
                Guard.Require(fence.IsCurrent(), 409, "Audio lease expired.");
            }
            await SendAsync(provider, value, timeout.Token);
        }
        finally { providerSend.Release(); }
    }

    private async Task ReturnUnusedReservationAsync()
    {
        standby?.Dispose();
        if (reservation is null || dispatched) return;
        try
        {
            using var budgetRelease = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            // Only a canonically Preparing, unsettled attempt is released; any other state keeps its conservative hold.
            await budget.DiscardUndispatchedAsync(reservation.Id, budgetRelease.Token);
        }
        catch { /* A failed refund retains the conservative reservation. */ }
    }

    private async Task StopPumpsAsync(List<Task> pumps)
    {
        if (pumpsStopped) return;
        pumpsStopped = true;
        await timeout.CancelAsync();
        provider?.Abort();
        try { await Task.WhenAll(pumps).WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* Every pump is cancelled; unknown provider usage retains its reserved charge. */ }
        provider?.Dispose();
        speechAudio.Dispose();
    }

    private static Task SendAsync(WebSocket socket, object value, CancellationToken ct) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value), WebSocketMessageType.Text, true, ct);
}
