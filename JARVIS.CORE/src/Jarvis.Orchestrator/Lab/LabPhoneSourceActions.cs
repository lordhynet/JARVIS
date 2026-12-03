using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>
/// ADR 0046 (accepted, option C): the phone's two requests for one source action, joined to the registry.
/// <list type="number">
/// <item><see cref="ChallengeAsync"/>: the phone sends the action it wants. Core validates it, works out what the challenge is
/// bound to (the phone never computes the payload hash) and returns a one-time challenge.</item>
/// <item><see cref="ApplyAsync"/>: the phone sends the same action, the challenge and the PIN. The PIN check commits first, as its
/// own step; only a committed success is followed by the action's transaction, which re-checks the device's authority, the
/// epoch, the revision and the payload.</item>
/// </list>
/// The proof of a verified PIN never leaves Core. Adding a source from the phone is not offered.
/// </summary>
public sealed class LabPhoneSourceActions(LabSourcePinVerification verification, LabSourceService sources)
{
    public Task<LabSourcePinChallenge> ChallengeAsync(LabActor actor, string key, LabSourceCommand command, CancellationToken ct = default)
    {
        LabSourceService.Validate(command);
        return verification.ChallengeAsync(actor, LabSourceService.TargetOf(key, command), ct);
    }

    public async Task<LabSourceView> ApplyAsync(LabActor actor, string key, LabSourceCommand command, string? challenge, string? pin, CancellationToken ct = default)
    {
        LabSourceService.Validate(command);
        var proof = await verification.VerifyAsync(actor, challenge, pin, LabSourceService.TargetOf(key, command), ct);
        return await sources.ApplyFromPhoneAsync(actor, proof, key, command, ct);
    }
}
