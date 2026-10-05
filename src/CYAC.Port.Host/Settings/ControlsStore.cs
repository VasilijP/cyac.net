using CYAC.Port.Host.Configuration;
using mode13hx.Input;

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
        return new ControlsStore(path, InputMap.Load(path, Defaults(options)));
    }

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
