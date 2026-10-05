using CYAC.Port.Host.Configuration;
using mode13hx.Dialogs;
using mode13hx.Input;
using mode13hx.Util;

namespace CYAC.Port.Host.Menu;

/// <summary>Which engine dialog the ESC menu opens.</summary>
public enum InputDialogKind
{
    /// <summary>mode-13hx's <c>ControlsDialog</c>: every action, its keyboard / mouse / pad bindings.</summary>
    Controls = 0,

    /// <summary>mode-13hx's <c>InputMonitorDialog</c>: the devices live, renames, dead zones, invert.</summary>
    Devices = 1,
}

/// <summary>
/// The two ENGINE input dialogs as modals over the ESC menu's frozen frame: a PORT ADDITION (the
/// original's only input setup is the joystick calibration screen).
/// </summary>
/// <remarks>
/// <para>
/// They are mode-13hx's own (<c>external/mode-13hx/</c>), drawn in its <c>DefaultDialogStyle</c> over the
/// frame's <see cref="Canvas"/> at 80 % of the frame, after the frozen scene and the menu bar, at the
/// menu's integer scale (the style is rebuilt when that scale changes).  Their door to the devices is
/// the live <c>InputPoller</c> the engine window publishes on <c>CommonOptions.InputPoller</c> once
/// it has loaded — the same door the engine's <c>paddle</c> demo uses — so a run without an input map
/// (headless) has no poller and the rows only say so.  Both dialogs navigate on the engine's
/// UI actions (arrows / Enter / Esc, the pad's D-pad / A / B, the mouse), which the menu's own keys
/// never see while one is up.
/// </para>
/// <para>
/// The pointer is the menu's: the window's mouse is in raw mode (hidden and locked,
/// <c>EngineWindow.OnLoad</c>), so the frame's mouse deltas are integrated here, starting at the
/// dialog's centre, and the pointer is shown only once the mouse has moved since the dialog opened.
/// </para>
/// <para>
/// Every close SAVES <c>controls.json</c> (<see cref="Settings.ControlsStore"/>); a change also marks
/// the store so the window's exit path saves anything a close did not.
/// </para>
/// </remarks>
public sealed class InputDialogHost
{
    /// <summary>The share of the frame a dialog covers.</summary>
    public const float FrameFraction = 0.8f;

    private readonly FlyOptions _options;
    private InputPoller? _poller;
    private ControlsDialog? _controls;
    private InputMonitorDialog? _devices;
    private DialogBase? _open;
    private int _pointerX;
    private int _pointerY;
    private bool _pointerMoved;
    private int _width;
    private int _height;
    private int _scale = 1;

    // Built with the dialogs, never before: the style's font is the engine Canvas's, whose textures
    // load on first touch, and a run without an input layer must not touch them.
    private DefaultDialogStyle? _style;

    /// <summary>Creates the host; nothing is built until a dialog is first opened.</summary>
    /// <param name="options">The options whose <c>InputPoller</c> / <c>Controls</c> the dialogs use.</param>
    public InputDialogHost(FlyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>Whether a dialog is up.</summary>
    public bool IsOpen => _open is { IsOpen: true };

    /// <summary>The dialog that is up, or null.</summary>
    public DialogBase? Current => IsOpen ? _open : null;

    /// <summary>Whether the run has the input layer at all (a window with an input map).</summary>
    public bool Available => _options.InputPoller is not null;

    /// <summary>Opens one dialog.</summary>
    /// <param name="kind">Which.</param>
    /// <returns>False when the run has no input layer (nothing is opened).</returns>
    public bool Open(InputDialogKind kind)
    {
        if (!EnsureDialogs())
        {
            return false;
        }

        DialogBase dialog = kind == InputDialogKind.Controls ? _controls! : _devices!;
        if (_open is { IsOpen: true } other && other != dialog)
        {
            other.Close();
        }

        _open = dialog;
        _pointerX = Math.Max(1, _width > 0 ? _width : _options.Width) / 2;
        _pointerY = Math.Max(1, _height > 0 ? _height : _options.Height) / 2;
        _pointerMoved = false;
        dialog.Open();
        return true;
    }

    /// <summary>Closes the dialog that is up (which saves the controls file).</summary>
    public void Close() => _open?.Close();

    /// <summary>One presented frame of the open dialog: its UI actions, the pointer, text entry.</summary>
    /// <param name="seconds">Wall seconds since the previous frame (the dialogs' key repeat).</param>
    /// <param name="mouseDx">The frame's horizontal mouse motion, window pixels.</param>
    /// <param name="mouseDy">The vertical motion.</param>
    public void Update(double seconds, int mouseDx, int mouseDy)
    {
        if (_open is not { IsOpen: true } dialog)
        {
            return;
        }

        if (mouseDx != 0 || mouseDy != 0)
        {
            _pointerMoved = true;
        }

        int width = _width > 0 ? _width : _options.Width;
        int height = _height > 0 ? _height : _options.Height;
        _pointerX = Math.Clamp(_pointerX + mouseDx, 0, Math.Max(0, width - 1));
        _pointerY = Math.Clamp(_pointerY + mouseDy, 0, Math.Max(0, height - 1));
        dialog.Update(Math.Max(0.0, seconds), new UiPointer(_pointerX, _pointerY, _pointerMoved));
    }

    /// <summary>Draws the open dialog centred over the frame.</summary>
    /// <param name="canvas">The frame's canvas.</param>
    /// <param name="width">The frame's width in pixels.</param>
    /// <param name="height">Its height.</param>
    /// <param name="scale">The menu's integer scale (host pixels per dialog pixel); ≥ 1.</param>
    public void Draw(Canvas canvas, int width, int height, int scale = 1)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        _width = width;
        _height = height;
        ApplyScale(scale);
        if (_open is { IsOpen: true } dialog)
        {
            dialog.DrawCentered(canvas, width, height, FrameFraction);
        }
    }

    /// <summary>The scale the dialogs are drawn at (the last <see cref="Draw"/>'s).</summary>
    public int Scale => _scale;

    /// <summary>Rebuilds the style when the scale changed and hands it to both dialogs.</summary>
    /// <param name="scale">The menu's integer scale.</param>
    public void ApplyScale(int scale)
    {
        _scale = Math.Max(1, scale);
        if (_controls is null && _devices is null)
        {
            return;
        }

        if (_style is null || _style.Scale != _scale)
        {
            _style = new DefaultDialogStyle(_scale);
        }

        if (_controls is not null && _controls.Style != _style)
        {
            _controls.Style = _style;
        }

        if (_devices is not null && _devices.Style != _style)
        {
            _devices.Style = _style;
        }
    }

    private bool EnsureDialogs()
    {
        InputPoller? poller = _options.InputPoller;
        if (poller is null)
        {
            return false;
        }

        if (_poller == poller && _controls is not null && _devices is not null)
        {
            return true;
        }

        _poller = poller;
        if (_style is null || _style.Scale != _scale)
        {
            _style = new DefaultDialogStyle(_scale);
        }

        _controls = new ControlsDialog(poller, _style);
        _devices = new InputMonitorDialog(poller, _style);
        foreach (DialogBase dialog in new DialogBase[] { _controls, _devices })
        {
            dialog.Closed += Save;
            dialog.Changed += MarkChanged;
        }

        return true;
    }

    private void Save() => _options.Controls?.Save();

    private void MarkChanged() => _options.Controls?.MarkChanged();
}
