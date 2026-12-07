using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Forge;

// An explicit "Forge practice" request not yet consumed. Identifiers and enums only, never captured text. It records the
// context it was created under (lease, window, utterance, availability), so consumption can prove it is continuous with the
// request that created it.
public sealed record ForgePendingStart(Guid SessionId, Guid OperationId, Guid UtteranceId, TrainingMode Mode, LearningDomain? Topic,
    Guid ProgrammeId, string OwnerScope, int ConfigurationVersion, string DeviceId, long LeaseFence, long CreatingWindow,
    Guid AvailabilityHost, long AvailabilityGeneration, DateTimeOffset CreatedAt,
    // The locale of a language practice request; omitted when null and never set together with Topic. Nothing sets it yet.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Language = null);

// Core-held context of the realtime connection making the request, passed by the gateway like the lease today; never taken
// from a model or request body.
public sealed record ForgeVoiceContext(AudioLease Lease, long Window, bool Continuous);

// Core-held context of the window being admitted or dispatched: its connection lease, window number and Core time. A
// pending-owned binding is continuous only with it; without it pending continuity cannot be proven and fails closed.
public sealed record ForgeWindowContext(AudioLease Lease, long Window, DateTimeOffset Now);

// Records an explicit Forge practice request (VC1) and stops one. Starting binds the conversation pending-owned and writes the
// pending start in one composite transaction after re-validating capture, audio, privacy, availability and the single active
// owner programme. Nothing here creates a drill or reserves paid work; consumption and the voice tool are later slices.
public sealed partial class ForgePracticeStart(ICoreTransaction transaction, IForgeAvailability feature, TimeProvider clock,
    IRuntimeReader? runtime = null)
{
    [GeneratedRegex(@"\bforge\s+practi[cs]e\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitPhrase();

    // The owner's chosen trigger: plain "practise ..." stays ordinary practice.
    public static bool IsExplicit(string? text) => text is not null && ExplicitPhrase().IsMatch(text);

    public const string ChangedRequest = "forge_request_changed";

    // The locales language practice can be started in: a starter profile that the catalogue has items for. Today fr-FR only.
    public static IReadOnlyList<string> PractisableLocales { get; } =
        ForgeLanguageProfiles.All.Select(p => p.Locale).Where(locale => ForgeDrillCatalog.For(locale).Count > 0).Order(StringComparer.Ordinal).ToArray();

    public const int LanguageSteps = 3;

    // A language is a locale, never a topic: it is accepted only with the rapid drill and without a topic.
    public Task<ForgePendingStart> RequestAsync(ForgeVoiceContext context, Guid utteranceId, TrainingMode mode, LearningDomain? topic,
        string? language = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (language is not null)
        {
            Guard.Require(PractisableLocales.Contains(language, StringComparer.Ordinal), 400, "That language isn't available to practise.");
            Guard.Require(topic is null, 400, "Choose a language or a topic, not both.");
            Guard.Require(mode == TrainingMode.RapidDrill, 400, "Language practice is a rapid drill.");
        }
        var held = context.Lease;
        Guard.Require(held.SessionId != Guid.Empty && utteranceId != Guid.Empty, 400, "A conversation and request are required.");
        Guard.Require(context.Continuous, 409, "Forge practice needs continuous voice.");
        ForgeProgrammePolicy.RequireEnabled(feature);
        return transaction.ExecuteAsync(async writes =>
        {
            var s = writes.Runtime;
            var session = held.SessionId;
            // Current capture, read under this transaction: the request must be the latest unrestricted user turn and say
            // "Forge practice". The model's routing flag never authorises anything.
            ChatMessage? latest = null;
            var conversation = await writes.UpdateSessionAsync(session, value => { latest = value.Messages?.LastOrDefault(m => m.Role == ChatRoles.User); return value; });
            Guard.Require(conversation is { Status: SessionStatus.Active }, 409, "Resume the conversation before practising.");
            Guard.Require(latest is { Restricted: false } && latest.RequestId == utteranceId, 409,
                "Use the latest unrestricted captured user utterance, not generated or historical text.");
            Guard.Require(IsExplicit(latest.Text), 409, "Say \"Forge practice\" to start Forge practice.");
            // Audio authority: the held lease is the current canonical lease, unexpired, on the active device.
            var audio = await writes.ReadAudioStateAsync(session);
            Guard.Require(audio is { Status: SessionStatus.Active } && audio.ActiveDeviceId == held.DeviceId, 409, "Audio ownership changed.");
            Guard.Require(s.AudioLease is { } current && AudioFenceChanges.Matches(held, current) && current.ExpiresAt > clock.GetUtcNow(), 409,
                "Audio lease expired.");
            Guard.Require(!s.RetiredSessions.Contains(session), 409, "This session was retired by retention.");
            Guard.Require(!VoiceAccessRules.Restricted(s, session), 403, "Unlock before starting Forge practice.");
            // The canonical private-interview policy, in this transaction: a private conversation only supports its selected
            // coaching activity, so it never records Forge intent.
            Guard.Require(!Recordings.RecordedPracticePrivacy.PrivateSession(s, session), 403,
                "This private interview conversation only supports its selected coaching activity.");
            var availability = feature.Snapshot;
            Guard.Require(availability is { Enabled: true } && availability.HostInstance != Guid.Empty, 503, "Forge availability can't be verified.");
            // The language practice switch, from the same snapshot, inside this transaction. Technical practice ignores it.
            Guard.Require(language is null || availability.LanguagePracticeEnabled, 409, "Language practice is switched off.", LanguagePracticeTurns.SwitchedOff);
            var operation = VoicePracticeService.Operation("start", session, utteranceId);
            if (s.ForgePendingStarts.TryGetValue(session, out var replay) && replay.OperationId == operation)
            {
                // The same capture replays its stored request. Asking for something else under it is a conflict.
                Guard.Require(replay.Mode == mode && replay.Topic == topic && replay.Language == language, 409,
                    "That request already asked for a different practice.", ChangedRequest);
                return replay;
            }
            // No resurrection: a request that was stopped, invalidated or cleared stays ended. Only a new explicit capture (a new
            // operation) can start Forge again; its old utterance never receives fresh continuity.
            // CC1: a consumed request is canonical in its drill (ID = this operation). Replaying its utterance is inert: it never
            // recreates the pending start, refreshes its continuity or replaces the active binding.
            Guard.Require(!s.TrainingDrills.ContainsKey(operation), 409, "That Forge practice request already started its practice.", Consumed);
            Guard.Require(!(s.ForgeEndedStarts.TryGetValue(session, out var ended) && ended == operation), 409,
                "That Forge practice request has ended. Say Forge practice again to start.", Ended);
            // The single active owner programme, resolved in this transaction. None or several refuses.
            var active = (await writes.ReadLiveForgeProgrammesAsync(ForgeProgrammePolicy.OwnerScope)).Where(p => !p.Paused).ToList();
            Guard.Require(active.Count > 0, 409, "There's no active Forge programme.");
            Guard.Require(active.Count == 1, 409, "More than one Forge programme is active. Pause the others first.");
            var programme = active[0];
            Guard.Require(s.ForgeRealtimeBindings.ContainsKey(session) || s.ForgeRealtimeBindings.Count < ForgeRealtimeAdmission.MaximumBindings, 409,
                "Too many conversations are bound to Forge.");
            var now = ForgeProgrammePolicy.Timestamp(clock.GetUtcNow());
            // A newer valid explicit request supersedes an older pending one (a new operation ID).
            var pending = new ForgePendingStart(session, operation, utteranceId, mode, topic, programme.Id, programme.OwnerScope,
                programme.ConfigurationVersion, held.DeviceId, held.Fence, context.Window, availability.HostInstance, availability.Generation, now, language);
            s.ForgePendingStarts[session] = pending;
            s.ForgeRealtimeBindings[session] = new ForgeRealtimeBinding(session, programme.Id, programme.OwnerScope, programme.ConfigurationVersion,
                now, availability.HostInstance, availability.Generation, operation);
            return pending;
        }, ct);
    }

    // Stops Forge practice for the conversation: removes the pending start (even with no drill) and the binding in one
    // transaction. Idempotent; never fails because nothing was pending. Cancelling an active Forge drill stays with the
    // existing practice stop.
    public Task<bool> StopAsync(Guid sessionId, CancellationToken ct = default) =>
        transaction.ExecuteAsync(writes =>
        {
            var pending = EndPending(writes.Runtime, sessionId);
            var bound = writes.Runtime.ForgeRealtimeBindings.Remove(sessionId);
            return Task.FromResult(pending || bound);
        }, ct);

    // VCALL4: the acknowledgement of a request didn't complete (cancelled, failed or incomplete), so the request is not carried
    // forward. Ends exactly the request this window recorded, through the existing compare-and-clear invalidation, and never
    // a newer request. Renewed current intent ("Forge practice" again) is needed to start.
    public Task<bool> AbandonAsync(Guid sessionId, Guid operationId, CancellationToken ct = default) =>
        transaction.ExecuteAsync(async writes =>
        {
            var s = writes.Runtime;
            if (!s.ForgePendingStarts.TryGetValue(sessionId, out var pending) || pending.OperationId != operationId) return false;
            if (s.ForgeRealtimeBindings.GetValueOrDefault(sessionId) is { } binding && binding.PendingOperationId == operationId)
                return await ForgeRealtimeAdmission.InvalidateAsync(writes, binding);
            return EndPending(s, sessionId);
        }, ct);

    public sealed record StopOutcome(bool Pending, bool Bound, TrainingDrill? Cancelled);

    // VCALL2: a spoken stop from the live voice session. In ONE transaction it first proves current authority (the stop is the
    // latest unrestricted captured user turn, on the current audio lease), and only then removes the pending start and the
    // binding and cancels the active drill of this conversation. Any refusal leaves everything unchanged. Programme pause or
    // disable never blocks a stop. Returns null when there's nothing Forge to stop, so the caller keeps the ordinary stop.
    public Task<StopOutcome?> StopCurrentAsync(ForgeVoiceContext context, Guid utteranceId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var held = context.Lease;
        return transaction.ExecuteAsync<StopOutcome?>(async writes =>
        {
            var s = writes.Runtime;
            var session = held.SessionId;
            if (!s.ForgePendingStarts.ContainsKey(session) && !s.ForgeRealtimeBindings.ContainsKey(session)) return null;
            ChatMessage? latest = null;
            await writes.UpdateSessionAsync(session, value => { latest = value.Messages?.LastOrDefault(m => m.Role == ChatRoles.User); return value; });
            Guard.Require(latest is { Restricted: false } && latest.RequestId == utteranceId, 409,
                "Use the latest unrestricted captured user utterance, not generated or historical text.");
            var audio = await writes.ReadAudioStateAsync(session);
            Guard.Require(audio is { Status: SessionStatus.Active } && audio.ActiveDeviceId == held.DeviceId, 409, "Audio ownership changed.");
            Guard.Require(s.AudioLease is { } current && AudioFenceChanges.Matches(held, current) && current.ExpiresAt > clock.GetUtcNow(), 409,
                "Audio lease expired.");
            var pending = EndPending(s, session);
            var bound = s.ForgeRealtimeBindings.Remove(session);
            TrainingDrill? cancelled = null;
            if (s.TrainingDrills.Values.Where(d => d.SessionId == session && d.Status == "Active").OrderByDescending(d => d.CreatedAt).ThenBy(d => d.Id)
                .FirstOrDefault() is { } active)
                s.TrainingDrills[active.Id] = cancelled = GeneratedDrillFlow.Cancel(active);
            return new StopOutcome(pending, bound, cancelled);
        }, ct);
    }

    public const string Ended = "forge_request_ended";
    public const string Consumed = "forge_request_consumed";

    // Atomic consumption (VC3, R3, R4). Run in the Forge-attributed successor window: in ONE composite transaction it proves the
    // pending request is still continuous (capture, lease, immediate successor window, age, current conversation authority and
    // availability), that the current window's frozen attribution equals the binding and the pending request, and that the
    // programme is current. It then creates the drill with ID = the pending operation ID from the STORED mode and topic, tagged
    // with the Forge programme, removes the pending start (consumed, not ended) and makes the binding active. The model's
    // arguments are never used. A duplicate call replays the same drill. A continuity failure commits the invalidation (the
    // request ends) and only then refuses. No paid work is reserved here; the window was already admitted.
    public async Task<TrainingDrill> ConsumeAsync(ForgeVoiceContext context, Guid reservationId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        Guard.Require(context.Continuous, 409, "Forge practice needs continuous voice.");
        var session = context.Lease.SessionId;
        // ADR 0063 §4: a technical drill's selection is read through the narrow ports before the transaction (all authored questions,
        // so the pending mode and topic needn't be known yet). Language drills don't use it.
        var selection = runtime is null ? null : await TrainingDrillService.ReadSelectionAsync(runtime, ct);
        var outcome = await transaction.ExecuteAsync<(TrainingDrill? Drill, DomainException? Refused)>(async writes =>
        {
            var s = writes.Runtime;
            var availability = feature.Snapshot;   // read once for continuity and the language practice switch
            Guard.Require(s.ForgeRealtimeBindings.TryGetValue(session, out var binding), 409, "Forge practice isn't starting in this conversation.");
            // Replay after consumption: the binding is active and its Forge drill exists.
            if (binding.PendingOperationId is null)
            {
                var consumed = s.TrainingDrills.Values.Where(d => d.SessionId == session && d.Forge is { } f && f.ProgrammeId == binding.ProgrammeId &&
                    f.ConfigurationVersion == binding.ConfigurationVersion).OrderByDescending(d => d.CreatedAt).FirstOrDefault();
                Guard.Require(consumed is not null, 409, "Forge practice isn't starting in this conversation.");
                return (consumed, null);
            }
            // The current window is the admitted Forge window of this conversation, frozen to the binding's programme and
            // configuration. A foreign or ordinary window refuses read-only: it never clears current valid intent.
            Guard.Require(s.UsageReservations.TryGetValue(reservationId, out var reservation) && reservation.RunId == session &&
                reservation.Programme == UsageProgrammes.Forge && s.ForgeWindowAttributions.TryGetValue(reservationId, out var frozen) &&
                frozen.SessionId == session && frozen.ProgrammeId == binding.ProgrammeId && frozen.OwnerScope == binding.OwnerScope &&
                frozen.ConfigurationVersion == binding.ConfigurationVersion, 409, "This window isn't the admitted Forge window.",
                ForgeRealtimeAdmission.WindowMismatch);
            try
            {
                // CC2: a missing or mismatched pending record is unprovable continuity, handled exactly like any other loss below
                // (conditional invalidation committed, then refusal), never an early read-only refusal that leaves it dangling.
                Guard.Require(s.ForgePendingStarts.TryGetValue(session, out var owned) && owned.OperationId == binding.PendingOperationId &&
                    owned.ProgrammeId == binding.ProgrammeId && owned.ConfigurationVersion == binding.ConfigurationVersion, 409,
                    "Forge practice was interrupted. Say Forge practice again to continue.", ForgeRealtimeAdmission.ContinuityLost);
                await ForgeRealtimeAdmission.RequireContinuityAsync(writes, availability, binding,
                    new ForgeWindowContext(context.Lease, context.Window, clock.GetUtcNow()));
            }
            catch (DomainException lost) when (lost.Code == ForgeRealtimeAdmission.ContinuityLost)
            {
                await ForgeRealtimeAdmission.InvalidateAsync(writes, binding);
                return (null, lost);
            }
            var pending = s.ForgePendingStarts[session];
            var programme = await ForgeRealtimeAdmission.RequireCurrentAsync(writes, feature, binding);
            Guard.Require(!Recordings.RecordedPracticePrivacy.PrivateSession(s, session), 403,
                "This private interview conversation only supports its selected coaching activity.");
            // Idempotent: the drill for this operation already exists. Complete the consumption anyway, so no pending-owned
            // binding is ever left behind next to its drill (CC1).
            if (s.TrainingDrills.TryGetValue(pending.OperationId, out var existing))
            {
                // VCALL1: only a drill this request created can be replayed. A colliding record (another session, or an ordinary
                // or differently attributed drill) is never blessed as Forge: the request ends and the refusal is reported.
                if (existing.SessionId != session || existing.Forge is not { } tag || tag.ProgrammeId != binding.ProgrammeId ||
                    tag.OwnerScope != binding.OwnerScope || tag.ConfigurationVersion != binding.ConfigurationVersion ||
                    existing.Language?.Locale != pending.Language)   // a technical and a language drill never alias on replay
                {
                    await ForgeRealtimeAdmission.InvalidateAsync(writes, binding);
                    return (null, new DomainException(409, "Forge practice couldn't start because another practice used this request.",
                        ForgeRealtimeAdmission.ContinuityLost));
                }
                s.ForgePendingStarts.Remove(session);
                s.ForgeRealtimeBindings[session] = binding with { PendingOperationId = null };
                return (existing, null);
            }
            Guard.Require(!s.TrainingDrills.Values.Any(d => d.SessionId == session && d.Status == "Active"), 409,
                "A different practice is active. Ask whether to stop it before starting Forge practice.");
            TrainingDrill drill;
            if (pending.Language is { } locale)
            {
                // Language practice (PF-05 languages): the switch from the current snapshot, then a drill built from the catalogue,
                // never from the question bank. Off, or no usable content: the request ends and the binding is invalidated, committed.
                var on = availability.LanguagePracticeEnabled;
                var steps = on && pending.Mode == TrainingMode.RapidDrill && pending.Topic is null ? LanguageDrillSteps(s, locale) : [];
                if (steps.Count == 0)
                {
                    await ForgeRealtimeAdmission.InvalidateAsync(writes, binding);
                    return (null, on
                        ? new DomainException(409, "That language isn't available to practise.", LanguagePracticeTurns.ContentChanged)
                        : new DomainException(409, "Language practice is switched off.", LanguagePracticeTurns.SwitchedOff));
                }
                // The same drill history bound every other drill writer applies. Read-only refusal, as for a technical drill.
                Guard.Require(s.TrainingDrills.Count < TrainingDrillService.MaximumDrills, 409, "Drill history is full.");
                drill = new TrainingDrill(pending.OperationId, session, TrainingMode.RapidDrill, null, 1, "Active", clock.GetUtcNow(), steps, [],
                    Forge: new TrainingDrillForge(programme.Id, programme.OwnerScope, programme.ConfigurationVersion),
                    Language: new TrainingDrillLanguage(locale, ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version));
            }
            else drill = TrainingDrillService.Create(s, new StartTrainingDrillRequest(pending.OperationId, session, pending.Mode, Topic: pending.Topic),
                clock.GetUtcNow(), selection) with { Forge = new TrainingDrillForge(programme.Id, programme.OwnerScope, programme.ConfigurationVersion) };
            s.TrainingDrills.Add(drill.Id, drill);
            s.ForgePendingStarts.Remove(session);   // consumed: not an ended request
            s.ForgeRealtimeBindings[session] = binding with { PendingOperationId = null };
            return (drill, null);
        }, ct);
        if (outcome.Refused is { } refused) throw new DomainException(refused.StatusCode, refused.Message, refused.Code);
        return outcome.Drill!;
    }

    // The steps of a language drill: the locale's items ordered by how many live practice turns each already has (a removed turn
    // doesn't count), then by item key, and the first three taken. Deterministic, with no schedule, due date or card.
    public static IReadOnlyList<TrainingDrillStep> LanguageDrillSteps(RuntimeState s, string locale)
    {
        if (!PractisableLocales.Contains(locale, StringComparer.Ordinal)) return [];
        var practised = s.TrainingAttempts.Values.Where(a => a.Practice is not null && a.DeletedAt is null).GroupBy(a => a.QuestionId).ToDictionary(g => g.Key, g => g.Count());
        return ForgeDrillCatalog.For(locale).OrderBy(item => practised.GetValueOrDefault(item.Id)).ThenBy(item => item.Key, StringComparer.Ordinal).Take(LanguageSteps)
            .Select((item, index) => new TrainingDrillStep(index, item.Id, item.Version, item.Key, item.Instruction, item.ModelAnswer, "")).ToArray();
    }

    // Removes an unconsumed pending start and remembers its operation as ended for that conversation: one identifier per
    // conversation (the latest ended request), never text or history. Since a request must be the latest captured turn, only the
    // most recent request can ever be repeated, so one identifier suffices. Cleared with the conversation on retirement.
    public static bool EndPending(RuntimeState s, Guid sessionId)
    {
        if (!s.ForgePendingStarts.Remove(sessionId, out var pending)) return false;
        s.ForgeEndedStarts[sessionId] = pending.OperationId;
        return true;
    }
}
