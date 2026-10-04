using System.Collections.Concurrent;
using System.Text;
using Silk.NET.Input;

namespace mode13hx.Input;

// The Silk keyboard: one element per supported Key (value 0/1), plus the typed-character queue for text entry.
public sealed class KeyboardDevice : InputDeviceBase, IDisposable
{
    private const int MaxQueuedChars = 256;

    private readonly IKeyboard keyboard;
    private readonly ConcurrentQueue<char> typed = new();

    public override InputDeviceKind Kind => InputDeviceKind.Keyboard;
    public IKeyboard Keyboard => keyboard;

    public KeyboardDevice(IKeyboard keyboard, int index = 0)
    {
        this.keyboard = keyboard;
        Index = index;
        Id = InputMap.KeyboardDeviceId;
        Name = "Keyboard";
        Detail = keyboard.Name;
        SetElements(keyboard.SupportedKeys.Where(k => k != Key.Unknown).Distinct()
            .Select(k => new InputElement((int)k, k.ToString(), false, 0f)));
        keyboard.KeyChar += OnKeyChar;
    }

    private void OnKeyChar(IKeyboard kb, char c)
    {
        typed.Enqueue(c);
        while (typed.Count > MaxQueuedChars && typed.TryDequeue(out _)) { }
    }

    public void DrainTypedText(StringBuilder into)
    {
        while (typed.TryDequeue(out char c)) into?.Append(c);
    }

    public override void Poll()
    {
        IsConnected = keyboard.IsConnected;
        foreach (InputElement e in Elements) e.Value = keyboard.IsKeyPressed((Key)e.Element) ? 1f : 0f;
    }

    public void Dispose() => keyboard.KeyChar -= OnKeyChar;
}
