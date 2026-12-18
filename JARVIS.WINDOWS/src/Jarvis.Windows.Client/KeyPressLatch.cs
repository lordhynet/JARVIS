namespace Jarvis.Windows.Client;

/// <summary>
/// Turns key-down messages into one activation per physical press. Windows repeats key-down while a key is held; a held key must not
/// press the voice button again, which could undo a Stop. A release, or losing focus, allows the next press.
/// </summary>
public sealed class KeyPressLatch
{
    private readonly HashSet<int> held = [];

    /// <summary>True only for the first key-down of a press.</summary>
    public bool Down(int key) => held.Add(key);

    public void Up(int key) => held.Remove(key);

    /// <summary>Forget held keys, for example when focus moves away and the release would never arrive.</summary>
    public void Reset() => held.Clear();
}
