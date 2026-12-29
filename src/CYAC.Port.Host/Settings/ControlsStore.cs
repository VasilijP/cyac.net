using CYAC.Port.Host.Configuration;
using mode13hx.Input;
using mode13hx.Model;

namespace CYAC.Port.Host.Settings;

/// <summary>
/// <c>controls.json</c>: the player's bindings on keyboard, mouse and gamepad, the per-axis dead zones and inverts,
/// and his renames of the pad's inputs (mode-13hx's <see cref="InputMap"/> file format, <c>external/mode-13hx/</c>).
/// </summary>
/// <remarks>
/// <para>
/// It lives beside <c>settings.json</c> (the same directory rule, <see cref="PortSettingsStore.Resolve"/>), or where
/// <c>--controls</c> says.  The map is built in three layers: the code defaults (<see cref="FlyActions.All"/> +
/// <see cref="FlyOptions.PadDefaults"/> + the keyboard table the options' <c>KbControls</c> hold + the engine's
/// interface actions), then the axis defaults (<see cref="FlyOptions.ApplyPadAxisDefaults"/> — none inverted),
/// then the file over them.  A missing or unreadable file is the defaults and never an error.
/// </para>
/// <para>
/// Only the WINDOWED path opens one.  A headless run, <c>--render-scene</c> and the
/// replays never do, so they need neither the file nor SDL: with no map on the options the engine
/// keeps its legacy key loops and every <c>Control.Value</c> stays 0.
/// </para>
/// </remarks>
public sealed class ControlsStore
{
    /// <summary>The file's name beside <c>settings.json</c>.</summary>
    public const string FileName = "controls.json";

    private int _changed;

    private ControlsStore(string path, InputMap map)
    {
        Path = path;
        Map = map;
    }

    /// <summary>The resolved file path.</summary>
    public string Path { get; }

    /// <summary>The live map (the one <c>CommonOptions.InputMap</c> points at).</summary>
    public InputMap Map { get; }

    /// <summary>Whether a dialog changed the map since the last save.</summary>
    public bool HasUnsavedChanges => Volatile.Read(ref _changed) != 0;

    /// <summary>How many times the file has been written by this run.</summary>
    public int Writes { get; private set; }

    /// <summary>Where <c>controls.json</c> goes: beside the settings file, or the <c>--controls</c> override.</summary>
    /// <param name="settingsPath">The resolved <c>settings.json</c> path.</param>
    /// <param name="over">The <c>--controls</c> value, or null.  A directory takes <see cref="FileName"/> inside it.</param>
    public static string Resolve(string settingsPath, string? over)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        if (!string.IsNullOrWhiteSpace(over))
        {
            string full = System.IO.Path.GetFullPath(over);
            return Directory.Exists(full) ? System.IO.Path.Combine(full, FileName) : full;
        }

        string? directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(settingsPath));
        return System.IO.Path.Combine(directory ?? Directory.GetCurrentDirectory(), FileName);
    }

    /// <summary>The code defaults for these options, with no file applied.</summary>
    /// <param name="options">The options whose <c>KbControls</c> / <c>MouseControls</c> seed the keyboard and mouse layers.</param>
    public static InputMap Defaults(FlyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        InputMap map = InputMap.Defaults(options, FlyActions.All, FlyOptions.PadDefaults);

        // The axis inverts go in AFTER InputMap.Defaults took its bindings snapshot: they are map
        // state rather than bindings, and Load's Clone carries them into the live map.
        FlyOptions.ApplyPadAxisDefaults(map);
        map.MarkAsDefaults();   // so the dialogs' "Reset all to defaults" restores the inverts, not AxisSettings.Default
        return map;
    }

    /// <summary>Builds the defaults and loads the file over them.</summary>
    /// <param name="path">The resolved file path (<see cref="Resolve"/>).</param>
    /// <param name="options">The options (see <see cref="Defaults"/>).</param>
    public static ControlsStore Open(string path, FlyOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ControlsStore store = new ControlsStore(path, InputMap.Load(path, Defaults(options)));
        if (PredatesZoomControls(path) && MoveZoomKeysOffTheThrottle(store.Map))
        {
            store.MarkChanged();   // written at the next save, after which the file names the zoom actions
            Console.WriteLine(
                $"controls: {path} was saved before the view zoom had keys; + and - zoom now, and the throttle "
                    + "moved to 7 and 8 (rebind either in the Controls dialog)");
        }

        return store;
    }

    /// <summary>
    /// Whether a <c>controls.json</c> exists that was written before <see cref="FlyControls.ZoomIn"/> /
    /// <see cref="FlyControls.ZoomOut"/> were actions: a saved file lists every action the map had (an
    /// unbound one as an empty list), so a file that names neither is older.
    /// </summary>
    /// <param name="path">The file.</param>
    internal static bool PredatesZoomControls(string path)
    {
        try
        {
            if (!File.Exists(path)
                || System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) is not System.Text.Json.Nodes.JsonObject root
                || root["bindings"] is not System.Text.Json.Nodes.JsonObject bindings)
            {
                return false;
            }

            return !bindings.ContainsKey(ActionKey(FlyControls.ZoomIn)) && !bindings.ContainsKey(ActionKey(FlyControls.ZoomOut));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return false;   // unreadable: InputMap.Load already fell back to the defaults
        }
    }

    /// <summary>
    /// Takes a map loaded from an older file to the original's layout: the keys that are the zoom's defaults
    /// now (<c>+</c> / <c>=</c> / keypad <c>+</c>, <c>−</c> / keypad <c>−</c>) come off the throttle, where
    /// such a file still has them, and the throttle gets its own defaults (<c>8</c> / <c>7</c>) where nothing
    /// else in the file uses them.
    /// </summary>
    /// <param name="map">The loaded map.</param>
    /// <returns>Whether a binding changed.</returns>
    /// <remarks>
    /// Without it the file's throttle bindings and the new zoom defaults would both hold <c>+</c> and
    /// <c>−</c>, and one press would do both.  A player who had already moved the throttle elsewhere loses
    /// nothing: only the zoom's own default keys are taken off it.
    /// </remarks>
    internal static bool MoveZoomKeysOffTheThrottle(InputMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        bool changed = false;
        foreach ((ControlEnum zoom, ControlEnum throttle) in new[]
                 {
                     (FlyControls.ZoomIn, FlyControls.ThrottleUp),
                     (FlyControls.ZoomOut, FlyControls.ThrottleDown),
                 })
        {
            foreach (InputSource source in map.DefaultsFor(zoom))
            {
                changed |= map.Unbind(throttle, source);
            }

            IReadOnlyList<InputSource> bound = map.SourcesFor(throttle);
            foreach (InputSource source in map.DefaultsFor(throttle))
            {
                if (!bound.Contains(source) && !map.Conflicts(source).Any())
                {
                    changed |= map.Bind(throttle, source);
                }
            }
        }

        return changed;
    }

    private static string ActionKey(ControlEnum action) =>
        ((int)action).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Notes that a dialog changed the map (the dialogs' <c>Changed</c> event).</summary>
    public void MarkChanged() => Volatile.Write(ref _changed, 1);

    /// <summary>Writes the file now (atomically), and clears the unsaved flag on success.</summary>
    /// <returns>Whether the write succeeded.</returns>
    public bool Save()
    {
        if (!Map.Save(Path))
        {
            return false;
        }

        Volatile.Write(ref _changed, 0);
        Writes++;
        Console.WriteLine($"controls: saved {Path}");
        return true;
    }

    /// <summary>Writes the file only if a dialog changed the map since the last save (the exit path).</summary>
    public void SaveIfChanged()
    {
        if (HasUnsavedChanges)
        {
            Save();
        }
    }
}
