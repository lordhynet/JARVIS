using Jarvis.Windows.Client;

namespace Jarvis.Windows.Tests;

/// <summary>
/// E402-2: Space and Enter press the voice button once per physical press. The messages are laid out as Windows sends them: lParam holds
/// the repeat count, the scan code, and bit 30 when the key was already down.
/// </summary>
public sealed class KeyPressLatchTests
{
    private const int Down = KeyPressLatch.KeyDownMessage, Up = KeyPressLatch.KeyUpMessage;
    private static nint First(int key) => key == KeyPressLatch.Space ? 0x00390001 : 0x001C0001;
    private static nint Repeat(int key) => First(key) | (1 << 30);
    private static nint Release(int key) => First(key) | unchecked((int)0xC0000000);

    [Theory]
    [InlineData(KeyPressLatch.Space)]
    [InlineData(KeyPressLatch.Enter)]
    public async Task A_held_key_stops_listening_once_even_when_focus_leaves_and_comes_back(int key)
    {
        await using var fixture = new CompanionTests.Fixture(); var presses = 0;
        async Task Message(int message, nint lParam)
        {
            Assert.True(KeyPressLatch.Owns(message, key));
            if (!KeyPressLatch.Presses(message, key, lParam)) return;
            presses++; if (fixture.Wake.Listening) await fixture.Controller.StopAsync(); else await fixture.Controller.ListenAsync();
        }

        await fixture.Controller.ListenAsync(); Assert.True(fixture.Wake.Listening);
        await Message(Down, First(key));                                         // the press: Stop
        for (var i = 0; i < 5; i++) await Message(Down, Repeat(key));            // held: repeats
        // Focus leaves and comes back (a click on the background) while the key is still held: the repeats that follow are still repeats.
        for (var i = 0; i < 5; i++) await Message(Down, Repeat(key));
        Assert.False(fixture.Wake.Listening); Assert.Equal(1, presses);

        // The release happens while another window has focus, so it never arrives here. The next physical press still starts exactly once.
        await Message(Down, First(key)); Assert.True(fixture.Wake.Listening); Assert.Equal(2, presses);
        await Message(Down, Repeat(key)); await Message(Up, Release(key));
        Assert.True(fixture.Wake.Listening); Assert.Equal(2, presses);
    }

    [Fact]
    public void Only_space_and_enter_are_owned_and_only_their_first_down_presses()
    {
        Assert.False(KeyPressLatch.Owns(Down, 0x41)); Assert.False(KeyPressLatch.Presses(Down, 0x41, 0x001E0001));
        Assert.False(KeyPressLatch.Owns(0x0102, KeyPressLatch.Space));           // WM_CHAR is left alone
        Assert.True(KeyPressLatch.Presses(Down, KeyPressLatch.Enter, First(KeyPressLatch.Enter)));
        Assert.False(KeyPressLatch.Presses(Up, KeyPressLatch.Enter, Release(KeyPressLatch.Enter)));
        Assert.False(KeyPressLatch.Presses(Down, KeyPressLatch.Space, Repeat(KeyPressLatch.Space)));
    }
}
