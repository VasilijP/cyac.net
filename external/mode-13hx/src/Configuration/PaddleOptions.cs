using CommandLine;
using mode13hx.Model;

namespace mode13hx.Configuration;

// Local extension (see VENDOR.md): the input-layer demo verb.
[Verb("paddle", HelpText = "Paddle and bouncing balls: the input-layer demo (keyboard, mouse, gamepads; F1 input devices, F10 controls).")]
public class PaddleOptions : CommonOptions
{
    [Option("balls", Default = 3, HelpText = "Balls at start.")]
    public int Balls { get; set; }

    [Option("controls", Default = "paddle-controls.json", HelpText = "Controls file (bindings, axis settings, input names); loaded at start, saved when a dialog closes.")]
    public string ControlsPath { get; set; }

    [Option("open-dialog", Default = null, HelpText = "Debug: open a dialog at start: controls | devices.")]
    public string OpenDialog { get; set; }

    [Option("exit-after", Default = 0.0, HelpText = "Debug: quit after this many seconds (0 = never).")]
    public double ExitAfter { get; set; }

    public PaddleOptions()
    {
        // The demo declares all of its actions through the input layer; the legacy test bindings would only add
        // W/A/S/D/Space/click duplicates to the controls dialog. Mouse deltas stay (the paddle and the pointer use them).
        KbControls.Clear();
        MouseControls.Remove(ControlEnum.MOUSE_BUTTON_LEFT);
        MouseControls.Remove(ControlEnum.MOUSE_BUTTON_RIGHT);
        CloseOnEscape = false; // Esc backs out of dialogs; the demo quits through its own QUIT action
    }
}
