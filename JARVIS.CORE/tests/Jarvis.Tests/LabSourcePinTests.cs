using Jarvis.Orchestrator.Lab;

namespace Jarvis.Tests;

// ADR 0046, option C: the Lab-sources PIN rules (format, storage hash, and the wrong-guess lockout). Pure.
public sealed class LabSourcePinTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 22, 0, 0, TimeSpan.Zero);
    private const string Pin = "271828";
    // One state for the whole class: deriving a PIN is deliberately slow.
    private static readonly LabSourcePinState Fresh = LabSourcePin.Create(Pin, Now);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]                // too short
    [InlineData("1234567890123")]        // too long
    [InlineData("27182a")]               // not all digits
    [InlineData("２７１８２８")]          // full-width digits aren't accepted
    [InlineData("000000")]               // one digit repeated
    [InlineData("123456")]               // a rising run
    [InlineData("987654")]               // a falling run
    [InlineData("890123")]               // a run that wraps
    public void A_weak_or_malformed_PIN_is_refused(string? pin)
    {
        Assert.NotNull(LabSourcePin.Problem(pin));
        if (pin is not null) Assert.Throws<ArgumentException>(() => LabSourcePin.Create(pin, Now));
    }

    [Fact]
    public void The_PIN_is_stored_only_as_a_slow_salted_hash()
    {
        Assert.Null(LabSourcePin.Problem(Pin));
        Assert.Equal((LabSourcePin.MinimumIterations, LabSourcePin.SaltBytes, LabSourcePin.HashBytes, 0, true),
            (Fresh.Iterations, Fresh.Salt.Length, Fresh.Hash.Length, Fresh.Failures, Fresh.Enabled));
        Assert.True(LabSourcePin.MinimumIterations >= 600_000);
        Assert.DoesNotContain(Pin, Convert.ToHexString(Fresh.Hash) + Convert.ToHexString(Fresh.Salt) + Fresh);
        // The same PIN set again has a different salt and hash.
        var again = LabSourcePin.Create(Pin, Now);
        Assert.NotEqual(Convert.ToHexString(Fresh.Salt), Convert.ToHexString(again.Salt));
        Assert.NotEqual(Convert.ToHexString(Fresh.Hash), Convert.ToHexString(again.Hash));
        Assert.Throws<ArgumentOutOfRangeException>(() => LabSourcePin.Create(Pin, Now, iterations: 1_000));
        Assert.Equal("lab.sources.manage", LabSourcePin.Scope);
    }

    [Fact]
    public void Wrong_PINs_count_lock_from_the_fifth_and_disable_at_the_tenth()
    {
        var state = Fresh; var now = Now;
        for (var wrong = 1; wrong <= 4; wrong++)
        {
            (var right, state) = LabSourcePin.Check(state, "314159", now);
            Assert.False(right);
            Assert.Equal((wrong, LabSourcePinGate.Open), (state.Failures, LabSourcePin.Gate(state, now)));
        }
        (_, state) = LabSourcePin.Check(state, "314159", now);                                    // the fifth
        Assert.Equal((5, LabSourcePinGate.Locked, now + LabSourcePin.LockDuration), (state.Failures, LabSourcePin.Gate(state, now), state.LockedUntil!.Value));
        // While locked, nothing is checked or counted, even the right PIN.
        var (rightWhileLocked, unchanged) = LabSourcePin.Check(state, Pin, now.AddMinutes(14));
        Assert.False(rightWhileLocked); Assert.Same(state, unchanged);
        // After the lock, each further wrong PIN locks again; the tenth disables.
        for (var wrong = 6; wrong <= 9; wrong++)
        {
            now = state.LockedUntil!.Value;
            Assert.Equal(LabSourcePinGate.Open, LabSourcePin.Gate(state, now));
            (_, state) = LabSourcePin.Check(state, "314159", now);
            Assert.Equal((wrong, LabSourcePinGate.Locked), (state.Failures, LabSourcePin.Gate(state, now)));
        }
        now = state.LockedUntil!.Value;
        (_, state) = LabSourcePin.Check(state, "314159", now);
        Assert.Equal((10, false, LabSourcePinGate.Disabled), (state.Failures, state.Enabled, LabSourcePin.Gate(state, now.AddDays(30))));
        // Disabled: the right PIN does nothing until the owner re-enables in the browser, which keeps the PIN.
        Assert.False(LabSourcePin.Check(state, Pin, now.AddDays(30)).Right);
        var reenabled = LabSourcePin.Reenable(state);
        Assert.Equal((0, true, LabSourcePinGate.Open), (reenabled.Failures, reenabled.Enabled, LabSourcePin.Gate(reenabled, now)));
        Assert.True(LabSourcePin.Check(reenabled, Pin, now).Right);
    }

    [Fact]
    public void A_right_PIN_clears_the_count_and_malformed_input_is_just_wrong()
    {
        var (_, one) = LabSourcePin.Check(Fresh, "314159", Now);
        var (_, two) = LabSourcePin.Check(one, null, Now);                                         // null counts as a wrong PIN
        var (_, three) = LabSourcePin.Check(two, "not digits at all", Now);
        Assert.Equal(3, three.Failures);
        var (right, cleared) = LabSourcePin.Check(three, Pin, Now);
        Assert.True(right);
        Assert.Equal((0, null, true), (cleared.Failures, cleared.LockedUntil, cleared.Enabled));
        Assert.Equal(LabSourcePinGate.NotSet, LabSourcePin.Gate(null, Now));
        Assert.Equal(LabSourcePinGate.Disabled, LabSourcePin.Gate(LabSourcePin.Disable(Fresh), Now));
        Assert.False(LabSourcePin.Check(LabSourcePin.Disable(Fresh), Pin, Now).Right);
    }
}
