using CYAC.Port.Host.Input;
using mode13hx.Input;
using mode13hx.Model;

namespace CYAC.Port.Host.Configuration;

/// <summary>
/// The ACTION TABLE: every <see cref="FlyControls"/> control as the engine's Controls dialog lists
/// it — its name, its group and whether it is a button or an axis.
/// </summary>
/// <remarks>
/// <para>
/// The names are the manual's where it has one (p.44 weapons, p.48 targeting, p.51 radar, p.52
/// advisories, p.53 eject / waypoints, p.14 the overlay windows).  This table only DESCRIBES the
/// controls: what each one does is <see cref="ControlInputSource"/>'s, unchanged, and the keyboard
/// defaults stay <see cref="FlyOptions"/>' own <c>Bind</c> table, which <c>InputMap.Defaults</c>
/// reads through <c>KbControls</c>.
/// </para>
/// <para>
/// One control is left out on purpose: <see cref="FlyControls.Restart"/>, which nothing reads now that
/// the restart keys are unmapped; a row the player could bind to no effect would mislead.  Every other
/// control is listed.
/// </para>
/// </remarks>
public static class FlyActions
{
    /// <summary>The Flight group: the stick, analog and digital, and the handle.</summary>
    public const string Flight = "Flight";

    /// <summary>The Throttle group.</summary>
    public const string Throttle = "Throttle";

    /// <summary>The Cockpit group: gear, flaps, brakes, radar, the cockpit and HUD switches, the nav key.</summary>
    public const string Cockpit = "Cockpit";

    /// <summary>The Views group: the look axes and the eighteen view keys.</summary>
    public const string Views = "Views";

    /// <summary>The Combat group: trigger, weapons, countermeasures, targeting, advisories.</summary>
    public const string Combat = "Combat";

    /// <summary>The Windows group: the overlay map window's zoom.</summary>
    public const string Windows = "Windows";

    /// <summary>The Map group: the port's F9 full-screen map keys.</summary>
    public const string Map = "Map";

    /// <summary>The Menu group: the in-flight ESC menu's keys and type-ahead.</summary>
    public const string Menu = "Menu";

    /// <summary>The Front end group: the shell's own keys and the pointer's buttons.</summary>
    public const string FrontEnd = "Front end";

    /// <summary>The Debug group: the render scrutiny keys.</summary>
    public const string Debug = "Debug";

    /// <summary>The F1..F10 view keys' plain and shifted meanings.</summary>
    private static readonly string[] FunctionKeyViews =
    [
        "forward / ext. forward", "back / ext. back", "left / ext. right", "right / ext. left",
        "up / ext. below", "down / ext. above", "plane-to-target / target cockpit",
        "target-to-plane / ext. target", "map / circling", "fly-by / missile",
    ];

    /// <summary>The overlay window Shift-1..Shift-4 opens (manual p.14), for the preset names.</summary>
    private static readonly string[] PresetShiftWindows = ["map", "envelope", "target", "Yeager"];

    /// <summary>
    /// Every action the Controls dialog lists: the flight table, then the engine's own interface
    /// actions (<see cref="UiAction.Infos"/>) so they are listed and rebindable too.
    /// </summary>
    public static IReadOnlyList<ActionInfo> All { get; } = Build();

    private static IReadOnlyList<ActionInfo> Build()
    {
        List<ActionInfo> list =
        [
            // ---- Flight ----
            Axis(FlyControls.StickX, "Stick X (analog)", Flight, "-1 left .. +1 right"),
            Axis(FlyControls.StickY, "Stick Y (analog)", Flight, "-1 push (dive) .. +1 pull (climb)"),
            Button(FlyControls.StickLeft, "Stick left", Flight),
            Button(FlyControls.StickRight, "Stick right", Flight),
            Button(FlyControls.StickForward, "Stick forward (push)", Flight),
            Button(FlyControls.StickBack, "Stick back (pull)", Flight),
            Button(FlyControls.StickForwardLeft, "Stick forward-left", Flight),
            Button(FlyControls.StickForwardRight, "Stick forward-right", Flight),
            Button(FlyControls.StickBackLeft, "Stick back-left", Flight),
            Button(FlyControls.StickBackRight, "Stick back-right", Flight),
            Button(FlyControls.StickCentre, "Centre stick", Flight),
            Button(FlyControls.Eject, "Eject (with Shift)", Flight),

            // ---- Throttle ----
            Axis(FlyControls.ThrottleAxis, "Throttle (absolute)", Throttle, "0 .. 1 = 0 .. 100 %"),
            Button(FlyControls.ThrottleUp, "Throttle +5 %", Throttle),
            Button(FlyControls.ThrottleDown, "Throttle -5 %", Throttle),
        ];

        for (int i = 0; i < 5; i++)
        {
            string shifted = i < PresetShiftWindows.Length ? $" (Shift: {PresetShiftWindows[i]} window)" : string.Empty;
            list.Add(Button(FlyControls.ThrottlePreset1 + i, $"Throttle preset {i + 1}{shifted}", Throttle));
        }

        list.AddRange(
        [
            Button(FlyControls.Afterburner, "Afterburner", Throttle),

            // ---- Cockpit ----
            Button(FlyControls.Brakes, "Brakes", Cockpit),
            Button(FlyControls.Flaps, "Flaps", Cockpit),
            Button(FlyControls.Gear, "Landing gear", Cockpit),
            Button(FlyControls.RadarToggle, "Radar on/off", Cockpit),
            Button(FlyControls.CockpitToggle, "Cockpit on/off", Cockpit),
            Button(FlyControls.FlightInfoToggle, "Flight info (HUD text)", Cockpit),
            Button(FlyControls.DamageReport, "Damage report", Cockpit),
            Button(FlyControls.NavCycle, "Next waypoint (Shift: previous)", Cockpit),
            Button(FlyControls.PhysicsToggle, "Physics engine: classic / classic.float / free-float", Cockpit),

            // ---- Views ----
            Axis(FlyControls.LookX, "Look X (snap left/right)", Views, "-1 left .. +1 right"),
            Axis(FlyControls.LookY, "Look Y (snap up/behind)", Views, "-1 behind .. +1 up"),
            Button(FlyControls.ViewForward, "Forward view", Views),
            Button(FlyControls.ViewExternal, "External chase view", Views),
            Button(FlyControls.ViewToggle, "Cockpit / chase toggle", Views),
            Button(FlyControls.ViewShift, "Shift (views, eject, waypoints)", Views),
        ]);

        for (int i = 0; i < FunctionKeyViews.Length; i++)
        {
            list.Add(Button(FlyControls.ViewFunctionKey1 + i, $"F{i + 1} view: {FunctionKeyViews[i]}", Views));
        }

        list.AddRange(
        [
            Button(FlyControls.ZoomIn, "Zoom in (view and map)", Views),
            Button(FlyControls.ZoomOut, "Zoom out (view and map)", Views),

            // ---- Combat ----
            Button(FlyControls.Fire, "Fire (trigger)", Combat),
            Button(FlyControls.WeaponNext, "Next weapon", Combat),
            Button(FlyControls.WeaponPrevious, "Previous weapon", Combat),
            Button(FlyControls.Chaff, "Chaff", Combat),
            Button(FlyControls.Flare, "Flare", Combat),
            Button(FlyControls.TargetCycle, "Target next object", Combat),
            Button(FlyControls.TargetNearest, "Target nearest crosshair", Combat),
            Button(FlyControls.ModifierCtrl, "Ctrl (advisories)", Combat),
            Button(FlyControls.NearestBogey, "Nearest bogey (with Ctrl)", Combat),
            Button(FlyControls.NearestFriendly, "Nearest friendly (with Ctrl)", Combat),

            // ---- Windows ----
            Button(FlyControls.MapWindowZoomIn, "Map window zoom in", Windows),
            Button(FlyControls.MapWindowZoomOut, "Map window zoom out", Windows),

            // ---- Map ----
            Button(FlyControls.MapCentre, "Map: centre on player", Map),
            Button(FlyControls.MapFit, "Map: fit mission", Map),

            // ---- Menu ----
            Button(FlyControls.MenuToggle, "ESC menu", Menu),
            Button(FlyControls.MenuUp, "Menu up", Menu),
            Button(FlyControls.MenuDown, "Menu down", Menu),
            Button(FlyControls.MenuLeft, "Menu left", Menu),
            Button(FlyControls.MenuRight, "Menu right", Menu),
            Button(FlyControls.MenuHome, "Menu first row (Home)", Menu),
            Button(FlyControls.MenuEnd, "Menu last row (End)", Menu),
            Button(FlyControls.MenuPageUp, "Menu previous section", Menu),
            Button(FlyControls.MenuPageDown, "Menu next section", Menu),
        ]);

        // Only the type-ahead characters that own a control; the others are read through the flight
        // control their key already carries (ControlInputSource.TypeAheadControl).
        for (int i = 0; i < FlyControls.MenuTypeAheadCount; i++)
        {
            if (ControlInputSource.HasOwnControl(i))
            {
                list.Add(Button(
                    FlyControls.MenuTypeAheadFirst + i,
                    $"Menu type-ahead {ControlInputSource.TypeAheadCharacters[i]}",
                    Menu));
            }
        }

        list.AddRange(
        [
            // ---- Front end ----
            Button(FlyControls.FrontEndTab, "Next field (Tab; Shift: previous)", FrontEnd),

            // The pointer's two buttons, which FlyOptions leaves on mode-13hx's own MouseControls:
            // VK_USE is the LEFT button and nothing else in this application
            // (external/mode-13hx/VENDOR.md).
            Button(ControlEnum.VK_USE, "Pointer click (left button)", FrontEnd),
            Button(ControlEnum.MOUSE_BUTTON_RIGHT, "Pointer right button", FrontEnd),

            // ---- Debug ----
            Button(FlyControls.DebugScreenshot, "Screenshot + scene dump", Debug),
            Button(FlyControls.DebugCull, "Back-face cull on/off", Debug),
            Button(FlyControls.DebugWireframe, "Wireframe cycle", Debug),
            Button(FlyControls.DebugFaceColors, "Contrast colours (Shift: reshuffle)", Debug),
            Button(FlyControls.DebugMaskView, "Mask view cycle", Debug),
        ]);

        list.AddRange(UiAction.Infos);
        return list;
    }

    private static ActionInfo Button(ControlEnum id, string name, string group) =>
        new ActionInfo(id, name, group, ActionKind.Button);

    private static ActionInfo Axis(ControlEnum id, string name, string group, string description) =>
        new ActionInfo(id, name, group, ActionKind.Axis, description);
}
