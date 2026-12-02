using System.Security.Cryptography;
using System.Text;

namespace Jarvis.Orchestrator.Lab;

/// <summary>
/// The stored Lab-sources PIN and its guessing state (ADR 0046, option C). Only a slow salted hash is kept, never the PIN.
/// <paramref name="Failures"/> counts wrong PINs since the last right one or the last re-enable.
/// </summary>
public sealed record LabSourcePinState(byte[] Hash, byte[] Salt, int Iterations, int Failures, DateTimeOffset? LockedUntil, bool Enabled,
    DateTimeOffset SetAt);

/// <summary>Whether a PIN attempt may be made right now, and why not.</summary>
public enum LabSourcePinGate { Open, NotSet, Disabled, Locked }

/// <summary>
/// ADR 0046 (accepted, option C): the rules for the dedicated Lab-sources PIN. Pure; storage, the one-time challenge, browser
/// owner step-up for managing the PIN and the phone route are the callers'.
/// <list type="bullet">
/// <item>The PIN is 6 to 12 digits and authorises only the scope <see cref="Scope"/>. It is not the owner management key.</item>
/// <item>It is stored as PBKDF2-SHA256 with at least <see cref="MinimumIterations"/> iterations and a random salt of at least
/// <see cref="SaltBytes"/> bytes, and compared in constant time.</item>
/// <item>Every wrong PIN counts. From the fifth, phone approvals lock for fifteen minutes after each wrong PIN; the tenth disables
/// them until the owner re-enables them in the browser. A right PIN resets the count.</item>
/// </list>
/// The caller must store the state returned by <see cref="Check"/> before answering, so a wrong PIN can never go uncounted.
/// </summary>
public static class LabSourcePin
{
    public const string Scope = "lab.sources.manage";
    /// <summary>The browser owner step-up scope needed to set, reset, disable or re-enable the PIN.</summary>
    public const string ManageScope = "lab.sources.pin";
    public const int MinimumDigits = 6, MaximumDigits = 12;
    public const int MinimumIterations = 600_000;
    public const int SaltBytes = 16, HashBytes = 32;
    public const int LockAfterFailures = 5, DisableAfterFailures = 10;
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(15);

    /// <summary>Null when the PIN is acceptable; otherwise why it isn't.</summary>
    public static string? Problem(string? pin)
    {
        if (pin is null || pin.Length is < MinimumDigits or > MaximumDigits || !pin.All(char.IsAsciiDigit))
            return $"The PIN must be {MinimumDigits} to {MaximumDigits} digits.";
        if (pin.Distinct().Count() == 1) return "The PIN can't be one digit repeated.";
        if (IsRun(pin, 1) || IsRun(pin, -1)) return "The PIN can't be a simple run of digits.";
        return null;
    }

    private static bool IsRun(string pin, int step)
    {
        for (var i = 1; i < pin.Length; i++) if ((pin[i] - pin[i - 1] + 10) % 10 != (step + 10) % 10) return false;
        return true;
    }

    /// <summary>A new enabled PIN state with a fresh random salt. Throws for an unacceptable PIN.</summary>
    public static LabSourcePinState Create(string pin, DateTimeOffset now, int iterations = MinimumIterations)
    {
        if (Problem(pin) is { } problem) throw new ArgumentException(problem, nameof(pin));
        if (iterations < MinimumIterations) throw new ArgumentOutOfRangeException(nameof(iterations), "Too few iterations.");
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return new(Derive(pin, salt, iterations), salt, iterations, 0, null, true, now);
    }

    public static LabSourcePinGate Gate(LabSourcePinState? state, DateTimeOffset now) =>
        state is null ? LabSourcePinGate.NotSet
        : !state.Enabled ? LabSourcePinGate.Disabled
        : state.LockedUntil is { } until && until > now ? LabSourcePinGate.Locked
        : LabSourcePinGate.Open;

    /// <summary>
    /// Checks one PIN attempt. Returns whether it was right and the state to store: a right PIN clears the count and any lock; a
    /// wrong one counts, locks from the fifth and disables at the tenth. When the gate isn't open nothing is checked or changed.
    /// </summary>
    public static (bool Right, LabSourcePinState State) Check(LabSourcePinState state, string? pin, DateTimeOffset now)
    {
        if (Gate(state, now) != LabSourcePinGate.Open) return (false, state);
        // The same work is done for any input, including a malformed one, so timing says nothing about the PIN's shape.
        var candidate = Derive(pin ?? "", state.Salt, state.Iterations);
        if (CryptographicOperations.FixedTimeEquals(candidate, state.Hash))
            return (true, state with { Failures = 0, LockedUntil = null });
        var failures = state.Failures + 1;
        return (false, state with
        {
            Failures = failures,
            LockedUntil = failures >= LockAfterFailures ? now + LockDuration : state.LockedUntil,
            Enabled = failures < DisableAfterFailures,
        });
    }

    /// <summary>The owner re-enables phone approvals in the browser: the count and any lock are cleared; the PIN is unchanged.</summary>
    public static LabSourcePinState Reenable(LabSourcePinState state) => state with { Enabled = true, Failures = 0, LockedUntil = null };

    /// <summary>The owner switches phone approvals off without removing the PIN.</summary>
    public static LabSourcePinState Disable(LabSourcePinState state) => state with { Enabled = false };

    private static byte[] Derive(string pin, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, iterations, HashAlgorithmName.SHA256, HashBytes);
}
