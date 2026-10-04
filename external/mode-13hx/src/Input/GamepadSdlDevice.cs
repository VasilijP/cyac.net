using Silk.NET.SDL;

namespace mode13hx.Input;

// One SDL joystick. A pad SDL recognises (a game-controller mapping exists) exposes SDL's Xbox-layout buttons and axes
// ("pad:a", "pad:lefty"); any other joystick exposes its raw buttons / axes / hats by index ("pad:rawbutton7").
public sealed unsafe class GamepadSdlDevice : InputDeviceBase
{
    private readonly Sdl sdl;
    private GameController* controller;
    private Joystick* joystick;

    public override InputDeviceKind Kind => InputDeviceKind.Gamepad;
    public int InstanceId { get; private set; } = -1;
    public bool IsMapped => controller != null;

    internal GamepadSdlDevice(Sdl sdl, int slot, string guid)
    {
        this.sdl = sdl;
        Index = slot;
        Id = guid;
        IsConnected = false;
    }

    // Opens SDL device `deviceIndex` into this slot. Returns false (device stays disconnected) when SDL cannot open it.
    internal bool Open(int deviceIndex)
    {
        Close();
        if (sdl.IsGameController(deviceIndex) == SdlBool.True) controller = sdl.GameControllerOpen(deviceIndex);
        joystick = controller != null ? sdl.GameControllerGetJoystick(controller) : sdl.JoystickOpen(deviceIndex);
        if (joystick == null) { Close(); return false; }

        InstanceId = sdl.JoystickInstanceID(joystick);
        Name = controller != null ? sdl.GameControllerNameS(controller) : sdl.JoystickNameS(joystick);
        if (string.IsNullOrWhiteSpace(Name)) Name = $"Gamepad {Index}";
        Detail = controller != null ? "SDL game controller (mapped)" : "SDL joystick (raw, unmapped)";

        List<InputElement> list = [];
        if (controller != null)
        {
            for (int b = 0; b < InputSource.PadButtonNames.Length; b++)
                if (sdl.GameControllerHasButton(controller, (GameControllerButton)b) == SdlBool.True)
                    list.Add(Element(InputSource.PadButtonKind, b, false));
            for (int a = 0; a < InputSource.PadAxisNames.Length; a++)
                if (sdl.GameControllerHasAxis(controller, (GameControllerAxis)a) == SdlBool.True)
                    list.Add(Element(InputSource.PadAxisKind, a, true));
        }
        else
        {
            int buttons = sdl.JoystickNumButtons(joystick), axes = sdl.JoystickNumAxes(joystick), hats = sdl.JoystickNumHats(joystick);
            for (int b = 0; b < buttons; b++) list.Add(Element(InputSource.RawButtonKind, b, false));
            for (int a = 0; a < axes; a++) list.Add(Element(InputSource.RawAxisKind, a, true));
            for (int h = 0; h < hats; h++)
            {
                list.Add(Element(InputSource.RawHatKind, h, true));
                list.Add(Element(InputSource.RawHatXKind, h, true));
            }
        }
        SetElements(list);
        IsConnected = true;
        return true;
    }

    private static InputElement Element(int kind, int index, bool axis)
    {
        int element = InputSource.PadElement(kind, index);
        return new InputElement(element, InputSource.DefaultElementName(InputDeviceKind.Gamepad, element), axis, 0f);
    }

    internal void Close()
    {
        if (controller != null) sdl.GameControllerClose(controller);        // closes its joystick too
        else if (joystick != null) sdl.JoystickClose(joystick);
        controller = null;
        joystick = null;
        InstanceId = -1;
        IsConnected = false;
        foreach (InputElement e in Elements) e.Value = 0f;
    }

    public override void Poll()
    {
        if (!IsConnected) return;
        foreach (InputElement e in Elements)
        {
            int index = e.Element & 0xFFFF;
            e.Value = (e.Element >> 16) switch
            {
                InputSource.PadButtonKind => sdl.GameControllerGetButton(controller, (GameControllerButton)index) != 0 ? 1f : 0f,
                InputSource.PadAxisKind => AxisValue(sdl.GameControllerGetAxis(controller, (GameControllerAxis)index)),
                InputSource.RawButtonKind => sdl.JoystickGetButton(joystick, index) != 0 ? 1f : 0f,
                InputSource.RawAxisKind => AxisValue(sdl.JoystickGetAxis(joystick, index)),
                InputSource.RawHatKind => HatVertical(sdl.JoystickGetHat(joystick, index)),
                InputSource.RawHatXKind => HatHorizontal(sdl.JoystickGetHat(joystick, index)),
                _ => 0f,
            };
        }
    }

    private static float AxisValue(short raw) => Math.Max(-1f, raw / 32767f);
    private static float HatVertical(byte hat) => (hat & Sdl.HatUp) != 0 ? 1f : (hat & Sdl.HatDown) != 0 ? -1f : 0f;
    private static float HatHorizontal(byte hat) => (hat & Sdl.HatRight) != 0 ? 1f : (hat & Sdl.HatLeft) != 0 ? -1f : 0f;
}

// SDL joystick + game-controller subsystems, hot-plug and the pad list. Created on the window thread; every call stays on
// it. Any SDL failure (no native, no permission) is logged once and leaves an empty hub; the app runs without pads.
public sealed unsafe class GamepadSdlHub : IDisposable
{
    private const uint Subsystems = Sdl.InitJoystick | Sdl.InitGamecontroller;

    private Sdl sdl;
    private bool initialised;
    private readonly List<GamepadSdlDevice> pads = [];
    private readonly HashSet<int> liveInstances = [];

    public IReadOnlyList<GamepadSdlDevice> Pads => pads;
    public bool Available => initialised;
    public string Failure { get; private set; }

    public GamepadSdlHub()
    {
        try
        {
            sdl = Sdl.GetApi();
            sdl.SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
            // Joystick init brings up SDL's event subsystem, which would otherwise install SIGINT/SIGTERM handlers and turn
            // Ctrl+C into an SDL_QUIT nobody reads.
            sdl.SetHint("SDL_NO_SIGNAL_HANDLERS", "1");
            if (sdl.InitSubSystem(Subsystems) < 0)
            {
                Fail($"SDL could not start its joystick subsystem ({sdl.GetErrorS()})");
                return;
            }
            initialised = true;
            // Polled mode: no joystick events are queued (nobody pumps them); state is read after JoystickUpdate().
            sdl.JoystickEventState(0);
            sdl.GameControllerEventState(0);
        }
        catch (Exception e)
        {
            Fail($"SDL unavailable ({e.GetType().Name}: {e.Message})");
        }
    }

    private void Fail(string message)
    {
        Failure = message;
        initialised = false;
        Console.WriteLine($"[input] gamepads disabled: {message}");
    }

    // Updates SDL's state, opens new pads, closes gone ones, polls the rest. Returns true when the pad list changed.
    public bool Poll()
    {
        if (!initialised) return false;
        bool changed = false;
        try
        {
            sdl.GameControllerUpdate();
            sdl.JoystickUpdate();

            liveInstances.Clear();
            int count = sdl.NumJoysticks();
            for (int i = 0; i < count; i++)
            {
                int instance = sdl.JoystickGetDeviceInstanceID(i);
                if (instance < 0) continue;
                liveInstances.Add(instance);
                if (pads.Any(p => p.IsConnected && p.InstanceId == instance)) continue;
                changed |= Attach(i);
            }

            foreach (GamepadSdlDevice pad in pads)
            {
                if (pad.IsConnected && !liveInstances.Contains(pad.InstanceId))
                {
                    pad.Close();
                    changed = true;
                    Console.WriteLine($"[input] pad{pad.Index} disconnected: {pad.Name}");
                }
                pad.Poll();
            }
        }
        catch (Exception e)
        {
            Fail($"SDL failed while polling ({e.GetType().Name}: {e.Message})");
            foreach (GamepadSdlDevice pad in pads) { try { pad.Close(); } catch (Exception) { /* SDL is gone */ } }
            changed = true;
        }
        return changed;
    }

    private bool Attach(int deviceIndex)
    {
        string guid = GuidString(sdl.JoystickGetDeviceGUID(deviceIndex));
        // Re-plugged pad → its old slot (same GUID, disconnected); otherwise the lowest free slot.
        GamepadSdlDevice pad = pads.FirstOrDefault(p => !p.IsConnected && p.Id == guid);
        if (pad == null)
        {
            int slot = 0;
            while (pads.Any(p => p.Index == slot)) slot++;
            pad = new GamepadSdlDevice(sdl, slot, guid);
            pads.Add(pad);
            pads.Sort((a, b) => a.Index.CompareTo(b.Index));
        }
        if (!pad.Open(deviceIndex)) return false;
        Console.WriteLine($"[input] pad{pad.Index} connected: {pad.Name} ({(pad.IsMapped ? "mapped" : "raw")}, {guid})");
        return true;
    }

    private string GuidString(GUID guid)
    {
        byte* buffer = stackalloc byte[33];
        sdl.JoystickGetGUIDString(guid, buffer, 33);
        return new string((sbyte*)buffer);
    }

    public void Dispose()
    {
        if (sdl == null) return;
        try
        {
            foreach (GamepadSdlDevice pad in pads) pad.Close();
            // Reference-counted: an application that also started SDL audio keeps it.
            if (initialised) sdl.QuitSubSystem(Subsystems);
        }
        catch (Exception) { /* shutting down; nothing to recover */ }
        initialised = false;
        sdl = null;
    }
}
