using mode13hx.Configuration;
using mode13hx.Input;
using mode13hx.Model;
using Silk.NET.Input;
using Silk.NET.SDL;

namespace mode13hx.Paddle;

// The demo's actions (APP_BASE + n) and their default bindings on keyboard, mouse and gamepad.
public static class PaddleActions
{
    public const ControlEnum PADDLE_X = ControlEnum.APP_BASE + 1;
    public const ControlEnum PADDLE_Y = ControlEnum.APP_BASE + 2;
    public const ControlEnum PADDLE_ANGLE = ControlEnum.APP_BASE + 3;
    public const ControlEnum SPAWN_1 = ControlEnum.APP_BASE + 4;
    public const ControlEnum SPAWN_2 = ControlEnum.APP_BASE + 5;
    public const ControlEnum SPAWN_3 = ControlEnum.APP_BASE + 6;
    public const ControlEnum SPAWN_4 = ControlEnum.APP_BASE + 7;
    public const ControlEnum CLEAR = ControlEnum.APP_BASE + 8;
    public const ControlEnum PAUSE = ControlEnum.APP_BASE + 9;
    public const ControlEnum QUIT = ControlEnum.APP_BASE + 10;

    public static readonly ControlEnum[] Spawns = [SPAWN_1, SPAWN_2, SPAWN_3, SPAWN_4];

    public static IReadOnlyList<ActionInfo> Infos { get; } =
    [
        new(PADDLE_X, "Paddle X", "Paddle", ActionKind.Axis),
        new(PADDLE_Y, "Paddle Y", "Paddle", ActionKind.Axis),
        new(PADDLE_ANGLE, "Paddle angle", "Paddle", ActionKind.Axis),
        new(SPAWN_1, "Spawn green", "Balls", ActionKind.Button),
        new(SPAWN_2, "Spawn red", "Balls", ActionKind.Button),
        new(SPAWN_3, "Spawn blue", "Balls", ActionKind.Button),
        new(SPAWN_4, "Spawn yellow", "Balls", ActionKind.Button),
        new(CLEAR, "Clear balls", "Balls", ActionKind.Button),
        new(PAUSE, "Pause", "Game", ActionKind.Button),
        new(QUIT, "Quit", "Game", ActionKind.Button),
    ];

    public static IReadOnlyList<(ControlEnum, InputSource)> Defaults { get; } =
    [
        (PADDLE_X, InputSource.Key(Key.A) with { Half = AxisHalf.Negative }),
        (PADDLE_X, InputSource.Key(Key.D) with { Half = AxisHalf.Positive }),
        (PADDLE_X, InputSource.PadAxis(GameControllerAxis.Leftx)),
        (PADDLE_Y, InputSource.Key(Key.W) with { Half = AxisHalf.Negative }),
        (PADDLE_Y, InputSource.Key(Key.S) with { Half = AxisHalf.Positive }),
        (PADDLE_Y, InputSource.PadAxis(GameControllerAxis.Lefty)),
        (PADDLE_ANGLE, InputSource.Key(Key.Q) with { Half = AxisHalf.Negative }),
        (PADDLE_ANGLE, InputSource.Key(Key.E) with { Half = AxisHalf.Positive }),
        (PADDLE_ANGLE, InputSource.PadAxis(GameControllerAxis.Rightx)),
        (PADDLE_ANGLE, InputSource.MouseWheelHalf(AxisHalf.Negative)),
        (PADDLE_ANGLE, InputSource.MouseWheelHalf(AxisHalf.Positive)),
        (SPAWN_1, InputSource.Key(Key.Number1)),
        (SPAWN_1, InputSource.PadButton(GameControllerButton.A)),
        (SPAWN_2, InputSource.Key(Key.Number2)),
        (SPAWN_2, InputSource.PadButton(GameControllerButton.B)),
        (SPAWN_3, InputSource.Key(Key.Number3)),
        (SPAWN_3, InputSource.PadButton(GameControllerButton.X)),
        (SPAWN_4, InputSource.Key(Key.Number4)),
        (SPAWN_4, InputSource.PadButton(GameControllerButton.Y)),
        (CLEAR, InputSource.Key(Key.Backspace)),
        (CLEAR, InputSource.PadButton(GameControllerButton.Rightshoulder)),
        (PAUSE, InputSource.Key(Key.P)),
        (PAUSE, InputSource.PadButton(GameControllerButton.Leftshoulder)),
        (QUIT, InputSource.Key(Key.Escape)),
    ];

    // Code defaults (+ the engine UI actions), overlaid with the controls file when there is one.
    public static InputMap BuildMap(PaddleOptions options)
    {
        InputMap defaults = InputMap.Defaults(options, Infos, Defaults);
        return InputMap.Load(options.ControlsPath, defaults);
    }
}
