using Jarvis.Windows.Client;

namespace Jarvis.Windows.Tests;

/// <summary>E402-2: a held Space or Enter presses the voice button once, so a Stop cannot be undone by key repeat.</summary>
public sealed class KeyPressLatchTests
{
    private const int Space = 0x20, Enter = 0x0D;

    [Theory]
    [InlineData(Space)]
    [InlineData(Enter)]
    public async Task A_held_key_stops_listening_once_and_repeats_never_start_it_again(int key)
    {
        await using var fixture = new CompanionTests.Fixture(); var latch = new KeyPressLatch(); var presses = 0;
        async Task Press() { presses++; if (fixture.Wake.Listening) await fixture.Controller.StopAsync(); else await fixture.Controller.ListenAsync(); }

        await fixture.Controller.ListenAsync(); Assert.True(fixture.Wake.Listening);
        if (latch.Down(key)) await Press();                  // first key-down: Stop
        Assert.False(fixture.Wake.Listening);
        for (var i = 0; i < 5; i++) if (latch.Down(key)) await Press();   // auto-repeat while held
        Assert.False(fixture.Wake.Listening); Assert.Equal(1, presses);

        latch.Up(key);
        if (latch.Down(key)) await Press();                  // a new press starts exactly once
        Assert.True(fixture.Wake.Listening); Assert.Equal(2, presses);
    }

    [Fact]
    public void Losing_focus_forgets_a_held_key_and_keys_are_independent()
    {
        var latch = new KeyPressLatch();
        Assert.True(latch.Down(Space)); Assert.False(latch.Down(Space));
        Assert.True(latch.Down(Enter));
        latch.Reset();
        Assert.True(latch.Down(Space)); Assert.True(latch.Down(Enter));
    }
}
