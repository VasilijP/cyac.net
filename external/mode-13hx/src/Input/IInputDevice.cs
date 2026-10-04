namespace mode13hx.Input;

// One element of a device and its live value this frame: a button reads 0 / 1, an axis -1..1 (a trigger 0..1),
// a hat direction -1 / 0 / 1, the mouse wheel the sign of this frame's scroll.
public sealed record InputElement(int Element, string DefaultName, bool IsAxis, float Value)
{
    public float Value { get; set; } = Value;
}

public interface IInputDevice
{
    InputDeviceKind Kind { get; }
    int Index { get; }                          // slot within its kind; what "pad1:" addresses
    string Id { get; }                          // gamepad GUID string, or "keyboard" / "mouse"
    string Name { get; }                        // what the dialogs show: "Keyboard", "Mouse", a pad's SDL name
    string Detail { get; }                      // the backend's own description (Silk's device string, SDL's mapping), may be null
    bool IsConnected { get; }
    IReadOnlyList<InputElement> Elements { get; }

    void Poll();                                // refresh Elements' values (window thread)
    float GetValue(int element);                // live value of one element, 0 when the device has no such element
}

// Shared bookkeeping for devices: an element list plus an index by element id.
public abstract class InputDeviceBase : IInputDevice
{
    public abstract InputDeviceKind Kind { get; }
    public int Index { get; protected set; }
    public string Id { get; protected set; }
    public string Name { get; protected set; }
    public string Detail { get; protected set; }
    public bool IsConnected { get; protected set; } = true;
    public IReadOnlyList<InputElement> Elements => elements;

    private InputElement[] elements = [];
    private Dictionary<int, InputElement> byElement = new();

    protected void SetElements(IEnumerable<InputElement> list)
    {
        InputElement[] array = list.ToArray();
        Dictionary<int, InputElement> index = new();
        foreach (InputElement e in array) index.TryAdd(e.Element, e);
        byElement = index;
        elements = array;
    }

    protected InputElement Find(int element) => byElement.GetValueOrDefault(element);

    public abstract void Poll();

    public float GetValue(int element) => byElement.TryGetValue(element, out InputElement e) ? e.Value : 0f;
}
