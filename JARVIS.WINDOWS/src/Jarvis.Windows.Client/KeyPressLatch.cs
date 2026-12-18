namespace Jarvis.Windows.Client;

/// <summary>
/// Decides which native key messages press the voice button. Windows repeats WM_KEYDOWN while a key is held and marks each repeat with
/// bit 30 of lParam (the key was already down). Only a down with that bit clear is a new physical press, so a held key can't press again,
/// even after focus leaves and comes back mid-hold; and a release the window never saw (focus was elsewhere) doesn't block the next press,
/// because that press arrives with the bit clear (E402-2).
/// </summary>
public static class KeyPressLatch
{
    public const int KeyDownMessage = 0x0100, KeyUpMessage = 0x0101, Space = 0x20, Enter = 0x0D;
    private const long WasDown = 1L << 30;

    /// <summary>True for a key-down or key-up of Space or Enter: the button owns these and nothing else should act on them.</summary>
    public static bool Owns(int message, nint wParam) => message is KeyDownMessage or KeyUpMessage && (int)wParam is Space or Enter;

    /// <summary>True only for the first key-down of a physical press of Space or Enter.</summary>
    public static bool Presses(int message, nint wParam, nint lParam) =>
        message == KeyDownMessage && (int)wParam is Space or Enter && ((long)lParam & WasDown) == 0;
}
