# Vendored dependency — mode-13hx (feature/vulkan, plus an OpenGL presenter)

Upstream: https://github.com/VasilijP/mode-13hx/tree/feature/vulkan
Vendored at commit `84d209f6e8fb94f381cabc669c934f882640e9ec`, excluding `.git`, `bin`, `obj`.

Role in this repository: the port's **executable host** — window, presentation (OpenGL by default, Vulkan on
request), keyboard, mouse and game controllers. It is an Exe project used as a subproject of `cyac.net.sln`;
`CYAC.Port.Host` references `external/mode-13hx/src/mode13hx.csproj` and supplies its own `Main`.

Rules: treat it as a dependency. No large-scale refactoring. Extensions the port needs (input mapping,
small adjustments) are allowed here and are candidates to **backport upstream**; every local change is
listed below so the diff against upstream stays reviewable (`diff -r` against a fresh checkout of the
commit above).

## The OpenGL presenter (local addition, `--gfx`)

Upstream's presenter is Vulkan, chosen for its compute shaders (the frame-compression path). A game only
needs a presenter, and Vulkan asks things of a player's machine that OpenGL does not: a loader (MoltenVK on
macOS, loaded by hand), and every GPU driver in order — on a laptop with two GPUs the integrated one's
driver must be current too. So this copy carries a second presenter and selects one with `--gfx`: `opengl`
(the default) is a 3.3 core, forward-compatible context, which every desktop driver of the last decade
provides, Apple's frozen 4.1 included; `vulkan` is upstream's presenter, untouched, and the only one
`--frame-compression` works with. Upstream `main` is OpenGL too but on OpenTK, with a frame buffer that needs
a live GL context in its constructor; the port builds frame buffers with no window (`--headless`,
`--preflight --shot`, `--render-scene`), so that code was not taken; its quad, its GLSL 330 shaders and its
texture set-up were.

| File | Change | Why |
|:--|:--|:--|
| `src/Presentation/GlRenderer.cs` | **Added.** One RGBA8 texture (frame-height wide, frame-width tall: the frame is column-major), one full-screen quad with upstream `main`'s vertices, `glTexSubImage2D` per frame, GLSL 330 shaders read from `resources/gl.vert` and `gl.frag`. Logs the renderer and version on start. | The default presenter. Backportable as a second presenter. |
| `src/resources/gl.vert`, `src/resources/gl.frag` | **Added**, upstream `main`'s GLSL 330 shaders under their own names (`shader.vert`/`.frag` stay the Vulkan GLSL 450 sources of the `.spv` files). | |
| `src/Configuration/CommonOptions.cs` | Added `--gfx opengl\|vulkan` (default `opengl`) and `UseVulkan`. | The switch. |
| `src/Presentation/EngineWindow.cs` | Creates one presenter or the other in `OnLoad`; `OnRenderFrame` has a short OpenGL branch (`Use()` → `Present(pixels)` → `ReleaseFrame()`) ahead of the unchanged Vulkan path; both are disposed. `--frame-compression` without `--gfx vulkan` prints a note and presents uncompressed. | |
| `src/Program.cs` | `WindowOptions.Default` or `DefaultVulkan` by `--gfx`. | |
| `src/mode13hx.csproj` | `Silk.NET.OpenGL` 2.22.0 added beside the Vulkan packages; `gl.vert`/`gl.frag` copied to the output. | |

## Local changes vs upstream 84d209f

### Window and controls

| File | Change | Why |
|:--|:--|:--|
| `src/Configuration/CommonOptions.cs`, `src/Presentation/EngineWindow.cs` | Added `CommonOptions.CloseOnEscape` (a plain property, default `true`, no CLI option) and guarded the `Key.Escape → window.Close()` line on it. | `EngineWindow` closed the window on ESC before the control table was updated, so an application could never bind ESC. The port's in-flight menu is the original game's ESC menu, so the host sets it `false` and quits through its own Exit action. Upstream behaviour is unchanged by default. Backportable as-is. |
| `src/Model/Control.cs` | Locked the static control registry: one `private static readonly object ControlsGate`, taken by `Control.Create` around its `TryGetValue`-then-`Add` and by `Control.Reset` around its enumeration. | `Create` was an unsynchronised read-then-insert over a **static** `Dictionary`, and `CommonOptions`' field initialisers call it eight times, so two threads building options at once raced and one threw `"An item with the same key has already been added"`. `Reset` enumerates the same dictionary and would throw if an insert landed mid-walk. Upstream behaviour is unchanged for a single-threaded caller: the lock is uncontended and `Create` runs a handful of times per process. Backportable as-is. |
| `src/Model/Control.cs` | Added `ControlEnum.APP_BASE = 1000` (one enum member + a comment; no code changes). | An application that needs more actions than the built-in five declares them as `APP_BASE + n`. `Control.Create`, `CommonOptions.KbControls` and `Control.Reset` already work with any `ControlEnum` value, so this is a documented anchor rather than new behaviour. The port binds its flight and cockpit controls off it (`src/CYAC.Port.Host/Configuration/FlyOptions.cs`). Backportable as-is. |
| `src/Model/Control.cs` | Added `public float Value` (cleared by `Reset()`) and the engine-reserved `ControlEnum.UI_UP = 900 … UI_RESET` (10 members). | The analog half of an action (stick / trigger) for the action-binding input layer, and the interface actions its dialogs navigate with. On the legacy path nothing writes `Value`, so it stays 0. Backportable as-is. |
| `src/Configuration/CommonOptions.cs` | Added `InputMap InputMap { get; set; }` (null = legacy loops), `IReadOnlyList<ActionInfo> Actions { get; set; }` (optional action table for `InputMap.Defaults`), `InputPoller InputPoller { get; set; }` (set by `EngineWindow.OnLoad` when `InputMap` is set) and `Action ExitAction { get; set; }`. No CLI options. | Opt-in switch for the input layer; a rasterizer that draws the dialogs needs the live poller (devices, capture, typed text); an application that sets `CloseOnEscape = false` needs a way to quit from the render thread. Upstream behaviour is unchanged while `InputMap` is null. Backportable as-is. |
| `src/Presentation/EngineWindow.cs` | When `config.InputMap != null`: builds an `InputPoller` in `OnLoad` (after the cursor grab) and publishes it to `config.InputPoller`; `OnUpdateFrame` runs `CloseOnEscape` then `inputPoller.Poll()` and returns **instead of** the two legacy loops; the poller is disposed (SDL joystick subsystems quit) in `Dispose`. The constructor installs `config.ExitAction ??= () => exitRequested = true` and `OnUpdateFrame` closes the window when it is set. Otherwise the file behaves exactly as before. | Wires the input layer into the window thread; a thread-safe exit hook (the close runs on the window thread). Backportable as-is. |
| `src/mode13hx.csproj` | `PackageReference Silk.NET.SDL 2.22.0` (brings `Ultz.Native.SDL` 2.30.8: osx, win-x64/x86/arm64, linux-x64/arm/arm64). | Gamepad backend = SDL game-controller API. Same version `CYAC.Port.Host` references for audio. Backportable as-is. |
| `.gitignore` | `/tests/*/bin`, `/tests/*/obj`; `paddle-controls.json` (the file the `paddle` verb writes into the working directory). | Build output of the engine's test project (kept out of this repository); a file generated by playing the demo. Backportable as-is. |

### The input layer (`src/Input/`)

| File | Change | Why |
|:--|:--|:--|
| `src/Input/InputSource.cs` (new) | `InputDeviceKind`, `AxisHalf`, `InputSource` (device, device index, element, half): factories, the text form (`kb:Space`, `mouse:wheel+`, `pad:lefty-`, `pad1:a`, `pad:rawbutton7`, `pad:rawaxis3+`, `pad:rawhat0+`, `pad:rawhatx0-`) with `ToString` / `TryParse`, positional default names ("A (bottom)") and `DisplayName(map)`. `TryParse` accepts a half on a digital element (`kb:A-`, `pad:a+`, `mouse:left-`): resolution gives a digital half ±1, and keys may be bound to axis halves. | One addressable vocabulary for every physical input. Backportable as-is. |
| `src/Input/InputMap.cs` (new) | `ActionKind`, `ActionInfo`, `AxisSettings` (dead zone 0.15, invert), `InputMap` (bindings per action, axis settings, per-device element renames, Bind/Unbind/ClearAction/ResetAction/ResetAll/Conflicts/SourcesFor, `Defaults(options, actions, defaults)` seeding from `KbControls`/`MouseControls` + UI actions, JSON `Save`/`Load` version 1 via `System.Text.Json.Nodes`). `Overlaps`: a digital element's two halves overlap (same physical press). `ToJson` writes with `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` (`"pad:lefty+"`, not `"pad:lefty+"`). `MarkAsDefaults()` snapshots bindings AND axis settings as the reset target; `DefaultAxisSettings(source)`; `ResetAll` restores the marked axis settings instead of clearing them; `Clone` carries them. | The binding model and its persistence; a hand-editable controls file; an application sets its axis defaults (per-platform stick inverts) then calls `MarkAsDefaults()` so "Reset all to defaults" keeps them. Backportable as-is. |
| `src/Input/IInputDevice.cs` (new) | `InputElement`, `IInputDevice` (with `Name` and `Detail`), `InputDeviceBase`. | Device abstraction the poller, the capture logic and the tests' fake devices share. Backportable as-is. |
| `src/Input/KeyboardDevice.cs` (new) | Silk `IKeyboard` → one element per supported key; queues `KeyChar` for text entry. `Name` = "Keyboard", Silk's device string in `Detail`. | Keyboard as a device. Backportable as-is. |
| `src/Input/MouseDevice.cs` (new) | Silk `IMouse` → 5 buttons + wheel (sign of this frame's `Scroll` events); also the legacy `MOUSE_DELTA_X/Y/WHEEL` `Control.Delta` accumulation moved here verbatim. `Name` = "Mouse". | Mouse as a device; deltas unchanged. Backportable as-is. |
| `src/Input/GamepadSdlDevice.cs` (new) | `GamepadSdlDevice` (mapped pad: SDL buttons/axes the pad has; unmapped: raw buttons/axes/hats; `Detail` says mapped controller or raw joystick) and `GamepadSdlHub` (`InitSubSystem(JOYSTICK \| GAMECONTROLLER)`, hints `SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS=1` + `SDL_NO_SIGNAL_HANDLERS=1`, joystick events off = polled mode, hot-plug every poll with stable slots, every SDL failure logged once → run without pads). | Gamepads. Backportable as-is. |
| `src/Input/InputState.cs` (new) | Device list (copy-on-write) + press-edge tracking: `ArmCapture` / `TryTakeActivation` / `CancelCapture`, `LastActivated` / `LastActivatedDevice`, `int ActivationSerial` (incremented on every press edge). | "Press an input now" for binding and the monitor's find-it row; a reader comparing `LastActivated` alone would miss a repeated press of the same element. Backportable as-is. |
| `src/Input/InputPoller.cs` (new) | Window-thread pump: devices poll → `Control.Reset()` → mouse deltas → resolve the map (Button: OR; Axis: strongest dead-zoned contribution, digital halves ±1, `Active = \|Value\| > 0.5`) → edges; typed-text drain; headless constructor for tests; the `--input-log` console line (`InputConsoleLog`). | Replaces the legacy loops when `InputMap` is set. Backportable as-is. |
| `src/Input/UiAction.cs` (new) | `UiAction.Infos` (group "Interface") and `UiAction.Defaults` (keyboard / mouse / pad; `mouse:wheel+` → `UI_UP`, `mouse:wheel-` → `UI_DOWN`, a notch toward the user reads −1 in Silk/GLFW scroll Y). | Engine-level dialog navigation from any device; the wheel scrolls every dialog list. Backportable as-is. |
| `src/Configuration/TestOptions.cs`, `src/Program.cs`, `src/TestInput.cs` (new) | `test --input-log` (new bool option): `TestInput.Apply` builds a default map (five legacy actions + UI actions + left-stick/A pad defaults) and turns on the once-per-second console line. Without the flag the options are passed through untouched. | A live check of the input layer with no new verb. Backportable as-is. |

### Dialogs and the paddle demo

| File | Change | Why |
|:--|:--|:--|
| `src/Util/CanvasShapes.cs` (new) | Canvas extension methods: `FillRect`, `DrawRect`, `FillCircle`, `FillQuad`, `FillRotatedRect` (all through Canvas's public clipped API); `DrawStringScaled(canvas, text, x, y, font, scale)` — `Canvas.DrawString`'s glyph lookup with each lit font pixel drawn as a scale×scale block (scale 1 = `SetPixel`, identical to `DrawString`); `'…'` (U+2026, `CanvasShapes.Ellipsis`) drawn as three `.` glyphs squeezed into one cell, because the 256-glyph fonts have none. | Dialog boxes, balls, the rotated paddle and readable dialog text at 1080p / 4K without editing `Canvas.cs`. Backportable as-is. |
| `src/Dialogs/*` (new) | `IDialogStyle` (with `Scale`) + `DefaultDialogStyle(int scale = 1)` (the look: `BaseRowHeight` / `BasePadding` / `BaseColumnGap` are the scale-1 values and `RowHeight` / `Padding` / `ColumnGap` = base × scale; borders, focus boxes, heading rule, axis bar insets / hatch / zero mark, button box, prompt border and pointer all × scale; text through `DrawStringScaled`; `Fit` ellipsises with `…`), `DialogRow`, `DialogList` (scrolling list, focus, hit test, scroll hints placed by the scaled glyph size), `DialogBase` (UI-action navigation with edges + 0.35 s / 0.07 s repeat, pointer hover/click, modal prompt, text entry, `Arrange`/`Draw`/`DrawCentered`; `Style` has a setter so a host swaps the style when its scale changes), `InputMonitorDialog` ("Input devices": live elements, find-it capture, rename, dead zone / invert; the footer follows the focus; a flash on every `ActivationSerial` change), `ControlsDialog` ("Controls": per-kind cells, capture-to-bind with half mode, delete, reset, reset all). | Engine dialogs a game can restyle or subclass, legible at any frame size. Backportable as-is. |
| `src/Program.cs`, `src/Configuration/PaddleOptions.cs` (new) | The `paddle` verb: `--balls N` (3), `--controls <path>` (`paddle-controls.json`), debug `--open-dialog controls\|devices`, `--exit-after <s>`. The options clear the legacy `KbControls` and the two mouse-button entries and set `CloseOnEscape = false`. | A demo of the input layer and the dialogs. Backportable as-is. |
| `src/Paddle/*` (new) | `PaddleActions` (10 actions + keyboard/mouse/pad defaults + `BuildMap`), `PaddleWorld` (pure capsule/ball physics, 1/240 s sub-steps), `PaddleRasterizer` (the demo: world, HUD, F1/F10 dialogs, save on close; dialog style at `max(1, frameHeight / 540)`). | The demo. Backportable as-is. |
| `doc/input.md` (new) | One-page developer guide to the input layer and dialogs. | Backportable as-is. |

## Examined and deliberately NOT changed — the mouse

| Question | Finding |
|:--|:--|
| Read the mouse's ABSOLUTE window position? | **No — there is none to read.** `EngineWindow.OnLoad` puts every mouse in `CursorMode.Raw`, which Silk.NET defines as "cursor is invisible, and is restricted to the center of the screen; mouse motion is not scaled". A locked cursor has no meaningful window position, so DELTAS are what the mode gives and what `OnUpdateFrame` already accumulates into `MOUSE_DELTA_X/Y`. The port integrates them host-side (`FrontEndMouse`), dividing by the front end's integer scale and keeping a fractional position so a slow mouse still moves at scale 10. |
| Hide the OS cursor over the window in menu mode? | **Already hidden**, by the same `CursorMode.Raw` — in every mode, menu and flight alike, and restored by the OS when the window closes. Nothing to add. |
| Upstream defect (reported, not patched) | `CommonOptions.cs` files the left mouse button under the dictionary key `ControlEnum.MOUSE_BUTTON_LEFT` but binds it to `Control.Create(ControlEnum.VK_USE)` — the same `Control` INSTANCE its own default `Key.Space` binding uses. So upstream, a left click and the Space key are indistinguishable, and `Control.Create(MOUSE_BUTTON_RIGHT)` (the neighbouring line, correct) has no left-hand twin. The one-token fix is `{ ControlEnum.MOUSE_BUTTON_LEFT, Control.Create(ControlEnum.MOUSE_BUTTON_LEFT) }`, but it would change behaviour for any upstream application that relies on the alias, so the port does not make it: `FlyOptions` clears `KbControls` and binds no key to `VK_USE`, which makes `VK_USE` the left mouse button and nothing else in this application. |

Everything else the port needs was possible without touching the vendored tree: several keys can share
one control (`Control.Create` returns one instance per `ControlEnum`, and `EngineWindow` OR-s each
bound key into it), and the headless frame dump drives `FrameBuffer` / `Canvas` through their public
API with no window at all.
