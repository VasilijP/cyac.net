# mode13hx input layer and dialogs

`mode13hx.Input` binds **actions** (`ControlEnum` values) to any number of **sources** on keyboard, mouse and gamepads at
once; `mode13hx.Dialogs` gives the player two engine dialogs to inspect devices and rebind. The `paddle` verb is the
working example (`src/Paddle/`).

## 1. Declare actions

Application actions are `ControlEnum.APP_BASE + n`. Describe each one for the dialogs:

```csharp
public const ControlEnum Steer = ControlEnum.APP_BASE + 1;
ActionInfo[] actions = [ new(Steer, "Steer", "Flight", ActionKind.Axis), new(Fire, "Fire", "Weapons", ActionKind.Button) ];
```

`ActionKind.Button` reads `Control.Active`. `ActionKind.Axis` reads `Control.Value` (-1..1; `Active` = |Value| > 0.5).
An axis action takes the strongest bound contribution: a whole axis (dead-zoned, optionally inverted), an axis half, or
a digital input bound to a half (-1 / +1).

## 2. Build, load, save the map

```csharp
(ControlEnum, InputSource)[] defaults =
[
    (Steer, InputSource.Key(Key.A) with { Half = AxisHalf.Negative }),
    (Steer, InputSource.Key(Key.D) with { Half = AxisHalf.Positive }),
    (Steer, InputSource.PadAxis(GameControllerAxis.Leftx)),
    (Fire,  InputSource.PadAxis(GameControllerAxis.Triggerright, AxisHalf.Positive)),
];
InputMap defaultsMap = InputMap.Defaults(options, actions, defaults); // + legacy KbControls/MouseControls + UI actions
options.InputMap = InputMap.Load("controls.json", defaultsMap);      // missing / corrupt file → the defaults
...
options.InputMap.Save("controls.json");                               // atomic; full map + version
```

Setting `CommonOptions.InputMap` switches `EngineWindow` to the `InputPoller` (window thread, every update): devices
poll → `Control.Reset()` → the map is resolved into the `Control` table → press edges for capture. With `InputMap` null
the legacy `KbControls` / `MouseControls` loops run unchanged. Mouse deltas (`MOUSE_DELTA_X/Y/WHEEL`) work either way.

## 3. Poll

Rasterizers read controls as before: `Control.Create(Steer).Value`, `Control.Create(Fire).Active`. Once the window has
loaded, `CommonOptions.InputPoller` is the live poller (`State.Devices`, capture, typed text). An app that sets
`CloseOnEscape = false` quits with `CommonOptions.ExitAction()` (safe from the render thread).

## 4. Open the dialogs

```csharp
InputMonitorDialog devices = new(options.InputPoller, new DefaultDialogStyle());
ControlsDialog controls = new(options.InputPoller, new DefaultDialogStyle());
controls.Closed += () => options.InputMap.Save("controls.json");     // saving is the host's job
controls.Open();
// every frame while open, on the render thread:
controls.Update(dt, new UiPointer(mouseX, mouseY, true));             // the host integrates MOUSE_DELTA_X/Y
controls.DrawCentered(frame.Canvas, width, height);                   // or Draw(canvas, x, y, w, h)
```

Navigation uses the engine UI actions (`ControlEnum.UI_*`, defaults in `UiAction`): arrows / D-pad / left stick (and the
mouse wheel for up / down: `mouse:wheel+` → `UI_UP`, `mouse:wheel-` → `UI_DOWN`; a notch toward the player reads −1), Enter /
A / left click = accept, Esc / B / right click = back, Delete / X, R / Y, F10 / Start = `UI_MENU`, F1 / Back =
`UI_MONITOR` (the host decides what the last two open). Directions repeat after 0.35 s, then every 0.07 s. A moving
pointer focuses the row under it; a click acts on the row it is over. Capture prompts end on Esc (keyboard) or after
10 s, so a pad's B and the right mouse button stay bindable.

- **Input devices**: device list | the device's elements live (axis bars with the dead zone, button boxes). Enter
  renames an element (stored per device), Left/Right step an axis dead zone (0..0.5 by 0.05), Delete toggles invert;
  "Press any input to find it" captures the next press and jumps to it. Every press on the selected device flashes its
  row, a repeated press of the same element too (`InputState.ActivationSerial` counts press edges). The footer hint
  follows the focus (device pane / find row / axis row / button row). Devices show `IInputDevice.Name` ("Keyboard",
  "Mouse", the pad's SDL name); the backend's own description is `IInputDevice.Detail`.
- **Controls**: one row per action, grouped; cells = keyboard / mouse / gamepad sources. Enter captures the next press
  on that device kind and binds it (shared sources are allowed and reported); on an Axis action Right/Left first
  choose which half a digital input will drive. Delete clears the cell, R resets the row, the last row resets all.

## 5. Restyle or extend

Pass your own `IDialogStyle` (panel, row, text, axis bar, button box, prompt, pointer + metrics) to keep the behaviour
with your look; `DefaultDialogStyle` also takes colour/metric overrides through `init` properties.

**Scale.** `new DefaultDialogStyle(scale)` (integer ≥ 1, default 1) multiplies every metric — row height, padding, column
gap (`Base*` hold the scale-1 values), borders, bars, boxes, the pointer — and draws text scale× through
`CanvasShapes.DrawStringScaled` (nearest-neighbour, the same glyph lookup as `Canvas.DrawString`, plus a drawn `…` for
cut text). `IDialogStyle.Scale` is what `DialogBase` uses for the spacing it derives from the font, and what row painters
use for their insets. Pick it from the frame: the paddle demo uses `max(1, frameHeight / 540)`; the port uses its menu's
integer scale. `DialogBase.Style` is settable, so a host can swap in a new scale while a dialog is open. For new dialogs derive
from `DialogBase`: fill `Rows` with `DialogRow`s (label, cells, `Tag`, `OnAccept/OnDelete/OnReset(cell)`,
`OnLeft/OnRight(cell) → handled`, an optional `Painter` for live indicators) in `OnOpened` / `OnUpdated`; use
`BeginPrompt` and `EditText` for modal steps; override `Lists` + `LayoutContent` for several panes.

## 6. Source strings (controls file, logs)

| form | meaning |
|:--|:--|
| `kb:Space`, `kb:A-` | a Silk.NET `Key`; a half on a key = drives -1 / +1 on an axis action |
| `mouse:left` … `mouse:button5`, `mouse:wheel+` | buttons; the wheel as an axis (+ = scrolled up this frame) |
| `pad:a`, `pad:start`, `pad:dpup` | SDL game-controller buttons (face buttons by POSITION: a = bottom) |
| `pad:leftx`, `pad:lefty-`, `pad:righttrigger+` | SDL axes, whole or one half (SDL: stick up = negative Y) |
| `pad:rawbutton7`, `pad:rawaxis3+`, `pad:rawhat0+`, `pad:rawhatx0-` | unmapped joysticks |
| `pad1:a` | only gamepad slot 1 (no digit = any pad) |

The file: `{ "version": 1, "bindings": { "<action id>": [sources] }, "axes": { "pad:leftx": { "deadZone", "invert" } },
"names": { "<device id>": { "pad:a": "Fire" } } }`.
