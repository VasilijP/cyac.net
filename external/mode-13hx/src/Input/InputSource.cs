using System.Globalization;
using Silk.NET.Input;
using Silk.NET.SDL;

namespace mode13hx.Input;

public enum InputDeviceKind { Keyboard, Mouse, Gamepad }

// Which half of an axis-like element a source means. None = the whole axis (analog use) or a plain button.
public enum AxisHalf { None, Positive, Negative }

// One physical input: a key, a mouse button / the wheel, a gamepad button / axis / hat direction.
//
// Element encoding per device kind:
//   Keyboard  the Silk.NET Key value.
//   Mouse     0..4 = left, right, middle, button4, button5; 100 = the wheel (axis-like: + = scrolled up this frame).
//   Gamepad   (kind << 16) | index with kind
//               0 = SDL GameControllerButton (mapped pad)      "pad:a"
//               1 = SDL GameControllerAxis (mapped pad)        "pad:lefty-"
//               2 = raw joystick button                        "pad:rawbutton7"
//               3 = raw joystick axis                          "pad:rawaxis3+"
//               4 = raw hat, vertical  (+ = up,    - = down)   "pad:rawhat0+"
//               5 = raw hat, horizontal (+ = right, - = left)  "pad:rawhatx0-"
// DeviceIndex -1 = any device of that kind ("pad:a"); n >= 0 = that device only ("pad1:a").
public readonly record struct InputSource(InputDeviceKind Device, int DeviceIndex, int Element, AxisHalf Half)
{
    public const int MouseWheel = 100;
    public const int PadButtonKind = 0, PadAxisKind = 1, RawButtonKind = 2, RawAxisKind = 3, RawHatKind = 4, RawHatXKind = 5;

    internal static readonly string[] PadButtonNames =
    [
        "a", "b", "x", "y", "back", "guide", "start", "leftstick", "rightstick", "leftshoulder", "rightshoulder",
        "dpup", "dpdown", "dpleft", "dpright", "misc1", "paddle1", "paddle2", "paddle3", "paddle4", "touchpad",
    ];

    // Face buttons are named by POSITION: SDL reports Xbox positions, and a pad's printed letters may differ.
    internal static readonly string[] PadButtonFriendly =
    [
        "A (bottom)", "B (right)", "X (left)", "Y (top)", "Back", "Guide", "Start", "Left stick click", "Right stick click",
        "Left shoulder", "Right shoulder", "D-pad up", "D-pad down", "D-pad left", "D-pad right", "Misc 1",
        "Paddle 1", "Paddle 2", "Paddle 3", "Paddle 4", "Touchpad",
    ];

    internal static readonly string[] PadAxisNames = ["leftx", "lefty", "rightx", "righty", "lefttrigger", "righttrigger"];
    internal static readonly string[] PadAxisFriendly = ["Left stick X", "Left stick Y", "Right stick X", "Right stick Y", "Left trigger", "Right trigger"];

    internal static readonly string[] MouseButtonNames = ["left", "right", "middle", "button4", "button5"];
    internal static readonly string[] MouseButtonFriendly = ["Left button", "Right button", "Middle button", "Button 4", "Button 5"];

    // ---- factories -------------------------------------------------------------------------------------------

    public static InputSource Key(Key key, int deviceIndex = -1) => new(InputDeviceKind.Keyboard, deviceIndex, (int)key, AxisHalf.None);
    public static InputSource MouseButton(int button, int deviceIndex = -1) => new(InputDeviceKind.Mouse, deviceIndex, button, AxisHalf.None);
    public static InputSource MouseWheelHalf(AxisHalf half, int deviceIndex = -1) => new(InputDeviceKind.Mouse, deviceIndex, MouseWheel, half);
    public static InputSource PadButton(GameControllerButton button, int deviceIndex = -1) => Pad(PadButtonKind, (int)button, AxisHalf.None, deviceIndex);
    public static InputSource PadAxis(GameControllerAxis axis, AxisHalf half = AxisHalf.None, int deviceIndex = -1) => Pad(PadAxisKind, (int)axis, half, deviceIndex);
    public static InputSource RawButton(int index, int deviceIndex = -1) => Pad(RawButtonKind, index, AxisHalf.None, deviceIndex);
    public static InputSource RawAxis(int index, AxisHalf half = AxisHalf.None, int deviceIndex = -1) => Pad(RawAxisKind, index, half, deviceIndex);
    public static InputSource RawHat(int index, AxisHalf half, int deviceIndex = -1) => Pad(RawHatKind, index, half, deviceIndex);
    public static InputSource RawHatX(int index, AxisHalf half, int deviceIndex = -1) => Pad(RawHatXKind, index, half, deviceIndex);
    public static InputSource Pad(int kind, int index, AxisHalf half = AxisHalf.None, int deviceIndex = -1) => new(InputDeviceKind.Gamepad, deviceIndex, PadElement(kind, index), half);

    public static int PadElement(int kind, int index) => (kind << 16) | (index & 0xFFFF);

    // ---- element properties ----------------------------------------------------------------------------------

    public int PadKind => Element >> 16;
    public int PadIndex => Element & 0xFFFF;

    // Axis-like = has a signed value that halves can select: pad axes, raw axes, hats, the mouse wheel.
    public bool IsAxisLike => IsAxisElement(Device, Element);

    public static bool IsAxisElement(InputDeviceKind device, int element) => device switch
    {
        InputDeviceKind.Mouse => element == MouseWheel,
        InputDeviceKind.Gamepad => (element >> 16) is PadAxisKind or RawAxisKind or RawHatKind or RawHatXKind,
        _ => false,
    };

    // The element itself: any device, no half. Keys axis settings and user renames.
    public InputSource ElementKey => this with { DeviceIndex = -1, Half = AxisHalf.None };

    // ---- text form -------------------------------------------------------------------------------------------

    public override string ToString()
    {
        string prefix = Device switch { InputDeviceKind.Keyboard => "kb", InputDeviceKind.Mouse => "mouse", _ => "pad" };
        string index = DeviceIndex >= 0 ? DeviceIndex.ToString(CultureInfo.InvariantCulture) : "";
        string half = Half switch { AxisHalf.Positive => "+", AxisHalf.Negative => "-", _ => "" };
        return $"{prefix}{index}:{ElementText()}{half}";
    }

    private string ElementText()
    {
        switch (Device)
        {
            case InputDeviceKind.Keyboard:
                return ((Key)Element).ToString();
            case InputDeviceKind.Mouse:
                if (Element == MouseWheel) return "wheel";
                return Element >= 0 && Element < MouseButtonNames.Length ? MouseButtonNames[Element] : $"button{Element + 1}";
            default:
                int index = PadIndex;
                return PadKind switch
                {
                    PadButtonKind when index < PadButtonNames.Length => PadButtonNames[index],
                    PadAxisKind when index < PadAxisNames.Length => PadAxisNames[index],
                    RawButtonKind => $"rawbutton{index}",
                    RawAxisKind => $"rawaxis{index}",
                    RawHatKind => $"rawhat{index}",
                    RawHatXKind => $"rawhatx{index}",
                    _ => $"element{Element}",
                };
        }
    }

    public static InputSource Parse(string text) => TryParse(text, out InputSource source) ? source : throw new FormatException($"Not an input source: '{text}'");

    public static bool TryParse(string text, out InputSource source)
    {
        source = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        int colon = text.IndexOf(':');
        if (colon <= 0 || colon == text.Length - 1) return false;

        string head = text[..colon].ToLowerInvariant();
        string body = text[(colon + 1)..];

        // Device prefix + optional index.
        InputDeviceKind device;
        string indexText;
        if (head.StartsWith("mouse", StringComparison.Ordinal)) { device = InputDeviceKind.Mouse; indexText = head[5..]; }
        else if (head.StartsWith("kb", StringComparison.Ordinal)) { device = InputDeviceKind.Keyboard; indexText = head[2..]; }
        else if (head.StartsWith("pad", StringComparison.Ordinal)) { device = InputDeviceKind.Gamepad; indexText = head[3..]; }
        else return false;

        int deviceIndex = -1;
        if (indexText.Length > 0 && (!int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out deviceIndex))) return false;

        // Optional half suffix.
        AxisHalf half = AxisHalf.None;
        char last = body[^1];
        if (last is '+' or '-')
        {
            half = last == '+' ? AxisHalf.Positive : AxisHalf.Negative;
            body = body[..^1];
            if (body.Length == 0) return false;
        }

        // A half on a digital element (a key, a button) is legal: bound to an Axis action it drives -1 ("kb:A-") or +1.
        if (!TryParseElement(device, body, out int element)) return false;

        source = new InputSource(device, deviceIndex, element, half);
        return true;
    }

    private static bool TryParseElement(InputDeviceKind device, string body, out int element)
    {
        element = 0;
        string lower = body.ToLowerInvariant();
        switch (device)
        {
            case InputDeviceKind.Keyboard:
                if (!Enum.TryParse(body, true, out Key key)) return false;
                element = (int)key;
                return true;

            case InputDeviceKind.Mouse:
                if (lower == "wheel") { element = MouseWheel; return true; }
                int button = Array.IndexOf(MouseButtonNames, lower);
                if (button >= 0) { element = button; return true; }
                if (lower.StartsWith("button", StringComparison.Ordinal) && int.TryParse(lower[6..], NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1 && n < MouseWheel)
                {
                    element = n - 1;
                    return true;
                }
                return false;

            default:
                int named = Array.IndexOf(PadButtonNames, lower);
                if (named >= 0) { element = PadElement(PadButtonKind, named); return true; }
                named = Array.IndexOf(PadAxisNames, lower);
                if (named >= 0) { element = PadElement(PadAxisKind, named); return true; }
                // Longest prefixes first: "rawhatx" before "rawhat".
                (string Prefix, int Kind)[] raw = [("rawbutton", RawButtonKind), ("rawaxis", RawAxisKind), ("rawhatx", RawHatXKind), ("rawhat", RawHatKind)];
                foreach ((string prefix, int kind) in raw)
                {
                    if (!lower.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (!int.TryParse(lower[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index > 0xFFFF) return false;
                    element = PadElement(kind, index);
                    return true;
                }
                return false;
        }
    }

    // ---- display ---------------------------------------------------------------------------------------------

    // A friendly default name for the element (positions for face buttons), with the half appended.
    public string DefaultName => DefaultElementName(Device, Element) + HalfSuffix();

    public static string DefaultElementName(InputDeviceKind device, int element)
    {
        switch (device)
        {
            case InputDeviceKind.Keyboard:
                return ((Key)element).ToString();
            case InputDeviceKind.Mouse:
                if (element == MouseWheel) return "Wheel";
                return element >= 0 && element < MouseButtonFriendly.Length ? MouseButtonFriendly[element] : $"Button {element + 1}";
            default:
                int index = element & 0xFFFF;
                return (element >> 16) switch
                {
                    PadButtonKind when index < PadButtonFriendly.Length => PadButtonFriendly[index],
                    PadAxisKind when index < PadAxisFriendly.Length => PadAxisFriendly[index],
                    RawButtonKind => $"Button {index}",
                    RawAxisKind => $"Axis {index}",
                    RawHatKind => $"Hat {index} vertical",
                    RawHatXKind => $"Hat {index} horizontal",
                    _ => $"Element {element}",
                };
        }
    }

    private string HalfSuffix()
    {
        if (Half == AxisHalf.None) return "";
        bool positive = Half == AxisHalf.Positive;
        if (Device == InputDeviceKind.Mouse && Element == MouseWheel) return positive ? " up" : " down";
        if (Device == InputDeviceKind.Gamepad && PadKind == RawHatKind) return positive ? " up" : " down";
        if (Device == InputDeviceKind.Gamepad && PadKind == RawHatXKind) return positive ? " right" : " left";
        return positive ? "+" : "-";
    }

    // The user's rename for this element (searched in deviceId's names, or for keyboard/mouse their fixed ids, or
    // for a gamepad any device that has one), else DefaultName. The half is always appended.
    public string DisplayName(InputMap map, string deviceId = null)
    {
        string renamed = map?.FindElementName(ElementKey, deviceId);
        return renamed != null ? renamed + HalfSuffix() : DefaultName;
    }
}
