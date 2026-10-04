using mode13hx.Model;
using Silk.NET.Input;
using Silk.NET.SDL;

namespace mode13hx.Input;

// Engine-reserved interface actions: the engine's dialogs navigate with these, so they work from any device.
// InputMap.Defaults always adds them; an application may list UiAction.Infos in its own controls dialog.
public static class UiAction
{
    public const string Group = "Interface";

    public static IReadOnlyList<ActionInfo> Infos { get; } =
    [
        new(ControlEnum.UI_UP, "Up", Group, ActionKind.Button),
        new(ControlEnum.UI_DOWN, "Down", Group, ActionKind.Button),
        new(ControlEnum.UI_LEFT, "Left", Group, ActionKind.Button),
        new(ControlEnum.UI_RIGHT, "Right", Group, ActionKind.Button),
        new(ControlEnum.UI_ACCEPT, "Accept", Group, ActionKind.Button),
        new(ControlEnum.UI_BACK, "Back", Group, ActionKind.Button),
        new(ControlEnum.UI_MENU, "Menu", Group, ActionKind.Button),
        new(ControlEnum.UI_MONITOR, "Input devices", Group, ActionKind.Button),
        new(ControlEnum.UI_DELETE, "Delete", Group, ActionKind.Button),
        new(ControlEnum.UI_RESET, "Reset", Group, ActionKind.Button),
    ];

    // Stick halves follow SDL's documented convention (up = negative Y). Some platform drivers report the
    // opposite (the Apple Xbox 360 driver: forward = +1); the D-pad is sign-free and the user can rebind.
    public static IReadOnlyList<(ControlEnum Action, InputSource Source)> Defaults { get; } =
    [
        (ControlEnum.UI_UP, InputSource.Key(Key.Up)),
        (ControlEnum.UI_UP, InputSource.PadButton(GameControllerButton.DpadUp)),
        (ControlEnum.UI_UP, InputSource.PadAxis(GameControllerAxis.Lefty, AxisHalf.Negative)),
        (ControlEnum.UI_DOWN, InputSource.Key(Key.Down)),
        (ControlEnum.UI_DOWN, InputSource.PadButton(GameControllerButton.DpadDown)),
        (ControlEnum.UI_DOWN, InputSource.PadAxis(GameControllerAxis.Lefty, AxisHalf.Positive)),
        // The wheel scrolls lists: a notch away from the user reads +1 (Silk / GLFW scroll Y), toward the user -1.
        (ControlEnum.UI_UP, InputSource.MouseWheelHalf(AxisHalf.Positive)),
        (ControlEnum.UI_DOWN, InputSource.MouseWheelHalf(AxisHalf.Negative)),
        (ControlEnum.UI_LEFT, InputSource.Key(Key.Left)),
        (ControlEnum.UI_LEFT, InputSource.PadButton(GameControllerButton.DpadLeft)),
        (ControlEnum.UI_LEFT, InputSource.PadAxis(GameControllerAxis.Leftx, AxisHalf.Negative)),
        (ControlEnum.UI_RIGHT, InputSource.Key(Key.Right)),
        (ControlEnum.UI_RIGHT, InputSource.PadButton(GameControllerButton.DpadRight)),
        (ControlEnum.UI_RIGHT, InputSource.PadAxis(GameControllerAxis.Leftx, AxisHalf.Positive)),
        (ControlEnum.UI_ACCEPT, InputSource.Key(Key.Enter)),
        (ControlEnum.UI_ACCEPT, InputSource.Key(Key.KeypadEnter)),
        (ControlEnum.UI_ACCEPT, InputSource.MouseButton(0)),
        (ControlEnum.UI_ACCEPT, InputSource.PadButton(GameControllerButton.A)),
        (ControlEnum.UI_BACK, InputSource.Key(Key.Escape)),
        (ControlEnum.UI_BACK, InputSource.MouseButton(1)),
        (ControlEnum.UI_BACK, InputSource.PadButton(GameControllerButton.B)),
        (ControlEnum.UI_MENU, InputSource.Key(Key.F10)),
        (ControlEnum.UI_MENU, InputSource.PadButton(GameControllerButton.Start)),
        (ControlEnum.UI_MONITOR, InputSource.Key(Key.F1)),
        (ControlEnum.UI_MONITOR, InputSource.PadButton(GameControllerButton.Back)),
        // Pad Delete / Reset are an addition to the brief's list so a pad-only session can edit bindings.
        (ControlEnum.UI_DELETE, InputSource.Key(Key.Delete)),
        (ControlEnum.UI_DELETE, InputSource.PadButton(GameControllerButton.X)),
        (ControlEnum.UI_RESET, InputSource.Key(Key.R)),
        (ControlEnum.UI_RESET, InputSource.PadButton(GameControllerButton.Y)),
    ];
}
