namespace mode13hx.Input;

// The sampled world: the devices and their live element values, plus press-edge tracking for "press an input now"
// (activation capture) and the monitor's "find it" row. Written on the window thread (Update after the devices polled);
// Devices / LastActivated / TryTakeActivation are safe to read from another thread.
public sealed class InputState
{
    public const float ActivationThreshold = 0.5f;

    private volatile IInputDevice[] devices = [];
    private readonly Dictionary<(InputDeviceKind, int, int), sbyte> previous = new();  // -1 / 0 / +1 per element
    private readonly Lock gate = new();

    private bool armed;
    private InputDeviceKind? armedKind;
    private InputSource? captured;
    private InputSource? lastActivated;
    private IInputDevice lastActivatedDevice;
    private int activationSerial;

    public InputState(IEnumerable<IInputDevice> devices = null)
    {
        if (devices != null) this.devices = devices.ToArray();
    }

    public IReadOnlyList<IInputDevice> Devices => devices;

    public void SetDevices(IEnumerable<IInputDevice> list) => devices = list.ToArray();
    public void AddDevice(IInputDevice device) => devices = [..devices, device];
    public void RemoveDevice(IInputDevice device) => devices = devices.Where(d => d != device).ToArray();

    // The most recent press edge on any device (DeviceIndex -1: bindings made from it are portable).
    public InputSource? LastActivated { get { lock (gate) return lastActivated; } }
    public IInputDevice LastActivatedDevice { get { lock (gate) return lastActivatedDevice; } }

    // Counts every activation (press edge), so a second press of the same element is still news to a reader that
    // compares LastActivated alone.
    public int ActivationSerial { get { lock (gate) return activationSerial; } }

    public bool IsArmed { get { lock (gate) return armed; } }

    // Start listening: the first press edge after this call (on a device of kindFilter, or any) is captured. An input
    // already held while arming does not count until it is released and pressed again.
    public void ArmCapture(InputDeviceKind? kindFilter)
    {
        lock (gate) { armed = true; armedKind = kindFilter; captured = null; }
    }

    public void CancelCapture()
    {
        lock (gate) { armed = false; captured = null; }
    }

    public bool TryTakeActivation(out InputSource source)
    {
        lock (gate)
        {
            if (armed && captured is { } value)
            {
                source = value;
                armed = false;
                captured = null;
                return true;
            }
        }
        source = default;
        return false;
    }

    // Edge detection over every element of every connected device. For an axis-like element the half that crossed
    // ±0.5 is reported ("pad:lefty+"); a button reports itself.
    public void Update()
    {
        foreach (IInputDevice device in devices)
        {
            if (!device.IsConnected) continue;
            foreach (InputElement element in device.Elements)
            {
                float v = element.Value;
                bool axis = element.IsAxis || InputSource.IsAxisElement(device.Kind, element.Element);
                sbyte state = v >= ActivationThreshold ? (sbyte)1 : axis && v <= -ActivationThreshold ? (sbyte)-1 : (sbyte)0;
                (InputDeviceKind, int, int) key = (device.Kind, device.Index, element.Element);
                bool known = previous.TryGetValue(key, out sbyte before);
                if (state == before && known) continue;
                previous[key] = state;
                if (!known || state == 0) continue; // first sighting is a baseline, release is not an activation

                AxisHalf half = !axis ? AxisHalf.None : state > 0 ? AxisHalf.Positive : AxisHalf.Negative;
                InputSource source = new(device.Kind, -1, element.Element, half);
                lock (gate)
                {
                    lastActivated = source;
                    lastActivatedDevice = device;
                    activationSerial++;
                    if (armed && captured == null && (armedKind == null || armedKind == device.Kind)) captured = source;
                }
            }
        }
    }

    // The value of a source's element on the device(s) it addresses, as (device, raw value) pairs; connected devices only.
    public IEnumerable<(IInputDevice Device, float Value)> Read(InputSource source)
    {
        foreach (IInputDevice device in devices)
        {
            if (!device.IsConnected || device.Kind != source.Device) continue;
            if (source.DeviceIndex >= 0 && device.Index != source.DeviceIndex) continue;
            yield return (device, device.GetValue(source.Element));
        }
    }
}
