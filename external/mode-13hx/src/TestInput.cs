using mode13hx.Configuration;
using mode13hx.Input;
using mode13hx.Model;
using Silk.NET.SDL;

namespace mode13hx;

// `test --input-log`: the test verb's input goes through mode13hx.Input (the five legacy actions + the UI actions, with pad
// defaults added to the legacy keys) and the poller prints devices and control changes once per second. Without the flag
// the options are returned untouched (InputMap stays null → the legacy loops).
public static class TestInput
{
    public static IReadOnlyList<ActionInfo> Actions { get; } =
    [
        new(ControlEnum.VK_FORWARD, "Forward", "Test", ActionKind.Button),
        new(ControlEnum.VK_BACKWARD, "Backward", "Test", ActionKind.Button),
        new(ControlEnum.VK_TURN_LEFT, "Turn left", "Test", ActionKind.Button),
        new(ControlEnum.VK_TURN_RIGHT, "Turn right", "Test", ActionKind.Button),
        new(ControlEnum.VK_USE, "Use", "Test", ActionKind.Button),
    ];

    public static IReadOnlyList<(ControlEnum, InputSource)> PadDefaults { get; } =
    [
        (ControlEnum.VK_FORWARD, InputSource.PadAxis(GameControllerAxis.Lefty, AxisHalf.Negative)),
        (ControlEnum.VK_BACKWARD, InputSource.PadAxis(GameControllerAxis.Lefty, AxisHalf.Positive)),
        (ControlEnum.VK_TURN_LEFT, InputSource.PadAxis(GameControllerAxis.Leftx, AxisHalf.Negative)),
        (ControlEnum.VK_TURN_RIGHT, InputSource.PadAxis(GameControllerAxis.Leftx, AxisHalf.Positive)),
        (ControlEnum.VK_USE, InputSource.PadButton(GameControllerButton.A)),
    ];

    public static TestOptions Apply(TestOptions options)
    {
        if (!options.InputLog) return options;
        options.InputMap = InputMap.Defaults(options, Actions, PadDefaults);
        options.InputMap.LogToConsole = true;
        return options;
    }
}
