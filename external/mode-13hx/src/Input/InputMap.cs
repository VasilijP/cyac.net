using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using mode13hx.Configuration;
using mode13hx.Model;
using Silk.NET.Input;

namespace mode13hx.Input;

public enum ActionKind { Button, Axis }

// An application action as the dialogs list it. Kind Button = Control.Active; Axis = Control.Value (and Active = |Value| > 0.5).
public sealed record ActionInfo(ControlEnum Action, string Name, string Group, ActionKind Kind, string Description = null);

// Per-axis settings. DeadZone is on the raw |value| (rescaled so the output still reaches 1); Invert flips a WHOLE-axis
// binding only — a half binding ("pad:lefty+") names a physical direction and is never flipped.
public record struct AxisSettings(float DeadZone = 0.15f, bool Invert = false)
{
    public AxisSettings() : this(0.15f, false) { }
    public static readonly AxisSettings Default = new(0.15f, false);
}

// The binding model: every action has a LIST of sources across devices. Mutate through the methods (they lock
// SyncRoot, which the poller also takes while resolving) rather than through the dictionaries directly.
public sealed class InputMap
{
    public const int FileVersion = 1;
    public const string KeyboardDeviceId = "keyboard";
    public const string MouseDeviceId = "mouse";

    public object SyncRoot { get; } = new();
    public IReadOnlyList<ActionInfo> Actions => actions;
    public Dictionary<ControlEnum, List<InputSource>> Bindings { get; } = new();
    public Dictionary<(InputDeviceKind Device, int Element), AxisSettings> Axes { get; } = new();
    public Dictionary<string, Dictionary<string, string>> ElementNames { get; } = new(StringComparer.Ordinal);

    // Runtime-only (not saved): the poller prints a once-per-second device / control-change line (mode13hx `test --input-log`).
    public bool LogToConsole { get; set; }

    private readonly List<ActionInfo> actions;
    private readonly Dictionary<ControlEnum, ActionInfo> actionById = new();
    private readonly Dictionary<ControlEnum, List<InputSource>> defaultBindings = new();
    private readonly Dictionary<(InputDeviceKind Device, int Element), AxisSettings> defaultAxes = new();

    public InputMap(IEnumerable<ActionInfo> actions)
    {
        this.actions = [];
        foreach (ActionInfo info in actions ?? []) AddAction(info);
    }

    private void AddAction(ActionInfo info)
    {
        if (info == null || actionById.ContainsKey(info.Action)) return;
        actions.Add(info);
        actionById[info.Action] = info;
    }

    public ActionInfo GetAction(ControlEnum action) => actionById.GetValueOrDefault(action);
    public ActionKind KindOf(ControlEnum action) => actionById.TryGetValue(action, out ActionInfo info) ? info.Kind : ActionKind.Button;

    // ---- construction ----------------------------------------------------------------------------------------

    // The app's action table + default bindings, plus the keys/buttons the options' legacy dictionaries bind (so an app
    // that only has KbControls / MouseControls keeps them), plus the engine UI actions. Actions bound but not declared
    // are added as Button actions in group "Other".
    public static InputMap Defaults(CommonOptions options, IEnumerable<ActionInfo> actions, IEnumerable<(ControlEnum, InputSource)> defaults)
    {
        IEnumerable<ActionInfo> declared = actions ?? options?.Actions ?? [];
        InputMap map = new(declared.Concat(UiAction.Infos));

        foreach ((ControlEnum action, InputSource source) in defaults ?? []) map.Bind(action, source);

        if (options != null)
        {
            foreach (KeyValuePair<Key, Control> pair in options.KbControls) map.Bind(pair.Value.Id, InputSource.Key(pair.Key));
            foreach (KeyValuePair<ControlEnum, Control> pair in options.MouseControls)
            {
                int button = pair.Key switch { ControlEnum.MOUSE_BUTTON_LEFT => 0, ControlEnum.MOUSE_BUTTON_RIGHT => 1, _ => -1 };
                if (button >= 0) map.Bind(pair.Value.Id, InputSource.MouseButton(button)); // deltas stay on Control.Delta
            }
        }

        foreach ((ControlEnum action, InputSource source) in UiAction.Defaults) map.Bind(action, source);

        foreach (ControlEnum action in map.Bindings.Keys.ToList())
            map.AddAction(new ActionInfo(action, action.ToString(), "Other", ActionKind.Button));

        map.SnapshotDefaults();
        return map;
    }

    private void SnapshotDefaults() => MarkAsDefaults();

    // Takes the CURRENT bindings and axis settings as the defaults ResetAll / ResetAction return to. Defaults() calls it;
    // an application that sets axis defaults (a per-platform invert) after Defaults() calls it again so a reset keeps them.
    public void MarkAsDefaults()
    {
        lock (SyncRoot)
        {
            defaultBindings.Clear();
            foreach (KeyValuePair<ControlEnum, List<InputSource>> pair in Bindings) defaultBindings[pair.Key] = [..pair.Value];
            defaultAxes.Clear();
            foreach (KeyValuePair<(InputDeviceKind Device, int Element), AxisSettings> pair in Axes) defaultAxes[pair.Key] = pair.Value;
        }
    }

    // The axis settings a reset returns a source to (AxisSettings.Default when none were marked).
    public AxisSettings DefaultAxisSettings(InputSource source) =>
        defaultAxes.TryGetValue((source.Device, source.Element), out AxisSettings settings) ? settings : AxisSettings.Default;

    public InputMap Clone()
    {
        InputMap copy = new(actions);
        lock (SyncRoot)
        {
            foreach (KeyValuePair<ControlEnum, List<InputSource>> pair in Bindings) copy.Bindings[pair.Key] = [..pair.Value];
            foreach (KeyValuePair<ControlEnum, List<InputSource>> pair in defaultBindings) copy.defaultBindings[pair.Key] = [..pair.Value];
            foreach (KeyValuePair<(InputDeviceKind, int), AxisSettings> pair in Axes) copy.Axes[pair.Key] = pair.Value;
            foreach (KeyValuePair<(InputDeviceKind, int), AxisSettings> pair in defaultAxes) copy.defaultAxes[pair.Key] = pair.Value;
            foreach (KeyValuePair<string, Dictionary<string, string>> pair in ElementNames) copy.ElementNames[pair.Key] = new Dictionary<string, string>(pair.Value, StringComparer.Ordinal);
        }
        copy.LogToConsole = LogToConsole;
        return copy;
    }

    // ---- editing ---------------------------------------------------------------------------------------------

    public bool Bind(ControlEnum action, InputSource source)
    {
        lock (SyncRoot)
        {
            if (!Bindings.TryGetValue(action, out List<InputSource> list)) Bindings[action] = list = [];
            if (list.Contains(source)) return false;
            list.Add(source);
            return true;
        }
    }

    public bool Unbind(ControlEnum action, InputSource source)
    {
        lock (SyncRoot) { return Bindings.TryGetValue(action, out List<InputSource> list) && list.Remove(source); }
    }

    public void ClearAction(ControlEnum action)
    {
        lock (SyncRoot) { if (Bindings.TryGetValue(action, out List<InputSource> list)) list.Clear(); }
    }

    public void ResetAction(ControlEnum action)
    {
        lock (SyncRoot)
        {
            if (defaultBindings.TryGetValue(action, out List<InputSource> list)) Bindings[action] = [..list];
            else Bindings.Remove(action);
        }
    }

    // Bindings and axis settings back to the defaults the map was built with. User element renames are kept: they
    // describe the hardware, not the controls.
    public void ResetAll()
    {
        lock (SyncRoot)
        {
            Bindings.Clear();
            foreach (KeyValuePair<ControlEnum, List<InputSource>> pair in defaultBindings) Bindings[pair.Key] = [..pair.Value];
            Axes.Clear();
            foreach (KeyValuePair<(InputDeviceKind Device, int Element), AxisSettings> pair in defaultAxes) Axes[pair.Key] = pair.Value;
        }
    }

    public IReadOnlyList<InputSource> DefaultsFor(ControlEnum action) =>
        defaultBindings.TryGetValue(action, out List<InputSource> list) ? list : [];

    public IReadOnlyList<InputSource> SourcesFor(ControlEnum action, InputDeviceKind? kind = null)
    {
        lock (SyncRoot)
        {
            if (!Bindings.TryGetValue(action, out List<InputSource> list)) return [];
            return kind == null ? [..list] : list.Where(s => s.Device == kind.Value).ToList();
        }
    }

    // Actions that already use this source, or one overlapping it: same element, compatible device index
    // (-1 matches any), compatible half (a whole axis overlaps both halves).
    public IEnumerable<ControlEnum> Conflicts(InputSource source)
    {
        List<ControlEnum> result = [];
        lock (SyncRoot)
        {
            foreach (KeyValuePair<ControlEnum, List<InputSource>> pair in Bindings)
                if (pair.Value.Any(s => Overlaps(s, source))) result.Add(pair.Key);
        }
        return result;
    }

    // A digital element's halves are the same physical press, so they always overlap.
    public static bool Overlaps(InputSource a, InputSource b) =>
        a.Device == b.Device && a.Element == b.Element
        && (a.DeviceIndex < 0 || b.DeviceIndex < 0 || a.DeviceIndex == b.DeviceIndex)
        && (a.Half == AxisHalf.None || b.Half == AxisHalf.None || a.Half == b.Half || !a.IsAxisLike);

    public AxisSettings GetAxisSettings(InputSource source) =>
        Axes.TryGetValue((source.Device, source.Element), out AxisSettings settings) ? settings : AxisSettings.Default;

    public void SetAxisSettings(InputSource source, AxisSettings settings)
    {
        lock (SyncRoot) { Axes[(source.Device, source.Element)] = settings; }
    }

    // ---- user element names -----------------------------------------------------------------------------------

    public static string DeviceIdFor(InputDeviceKind kind, string gamepadId = null) => kind switch
    {
        InputDeviceKind.Keyboard => KeyboardDeviceId,
        InputDeviceKind.Mouse => MouseDeviceId,
        _ => gamepadId,
    };

    // name null/empty removes the rename.
    public void SetElementName(string deviceId, InputSource element, string name)
    {
        string key = element.ElementKey.ToString();
        lock (SyncRoot)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                if (ElementNames.TryGetValue(deviceId, out Dictionary<string, string> names) && names.Remove(key) && names.Count == 0) ElementNames.Remove(deviceId);
                return;
            }
            if (!ElementNames.TryGetValue(deviceId, out Dictionary<string, string> dict)) ElementNames[deviceId] = dict = new(StringComparer.Ordinal);
            dict[key] = name.Trim();
        }
    }

    public string GetElementName(string deviceId, InputSource element)
    {
        lock (SyncRoot)
        {
            return deviceId != null && ElementNames.TryGetValue(deviceId, out Dictionary<string, string> names)
                   && names.TryGetValue(element.ElementKey.ToString(), out string name) ? name : null;
        }
    }

    // deviceId given → that device only; keyboard/mouse → their fixed ids; gamepad without an id → the first device
    // (ordinal id order) that renamed this element.
    internal string FindElementName(InputSource element, string deviceId)
    {
        if (deviceId != null) return GetElementName(deviceId, element);
        if (element.Device != InputDeviceKind.Gamepad) return GetElementName(DeviceIdFor(element.Device), element);
        string key = element.ElementKey.ToString();
        lock (SyncRoot)
        {
            foreach (string id in ElementNames.Keys.Order(StringComparer.Ordinal))
                if (id != KeyboardDeviceId && id != MouseDeviceId && ElementNames[id].TryGetValue(key, out string name)) return name;
        }
        return null;
    }

    // ---- JSON ------------------------------------------------------------------------------------------------

    public string ToJson()
    {
        JsonObject bindings = new();
        JsonObject axes = new();
        JsonObject names = new();
        lock (SyncRoot)
        {
            foreach (KeyValuePair<ControlEnum, List<InputSource>> pair in Bindings.OrderBy(p => (int)p.Key))
            {
                JsonArray list = new();
                foreach (InputSource source in pair.Value) list.Add(source.ToString());
                bindings[((int)pair.Key).ToString(CultureInfo.InvariantCulture)] = list;
            }
            foreach (KeyValuePair<(InputDeviceKind Device, int Element), AxisSettings> pair in Axes)
            {
                string key = new InputSource(pair.Key.Device, -1, pair.Key.Element, AxisHalf.None).ToString();
                axes[key] = new JsonObject { ["deadZone"] = Math.Round((double)pair.Value.DeadZone, 4), ["invert"] = pair.Value.Invert };
            }
            foreach (KeyValuePair<string, Dictionary<string, string>> device in ElementNames)
            {
                JsonObject dict = new();
                foreach (KeyValuePair<string, string> pair in device.Value) dict[pair.Key] = pair.Value;
                names[device.Key] = dict;
            }
        }
        JsonObject root = new() { ["version"] = FileVersion, ["bindings"] = bindings, ["axes"] = axes, ["names"] = names };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }); // "pad:lefty+", not "\u002B"
    }

    // Writes via a temp file + move so a crash never leaves half a file. Returns false (and logs) on I/O failure.
    public bool Save(string path)
    {
        try
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = path + ".tmp";
            File.WriteAllText(temp, ToJson());
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[input] could not save {path}: {e.Message}");
            return false;
        }
    }

    // A copy of `defaults` overlaid with the file. Missing file / corrupt file / wrong version → a copy of the defaults.
    // Actions the defaults do not declare and sources that do not parse are dropped with a console warning. Actions the
    // file does not mention keep their defaults. Never throws.
    public static InputMap Load(string path, InputMap defaults)
    {
        InputMap map = defaults.Clone();
        string text;
        try
        {
            if (!File.Exists(path)) return map;
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[input] could not read {path}: {e.Message}; using defaults");
            return map;
        }
        if (!map.TryApplyJson(text, path)) return defaults.Clone();
        return map;
    }

    public static InputMap FromJson(string json, InputMap defaults)
    {
        InputMap map = defaults.Clone();
        return map.TryApplyJson(json, "json") ? map : defaults.Clone();
    }

    private bool TryApplyJson(string text, string origin)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root) throw new JsonException("root is not an object");
            int version = root["version"]?.GetValue<int>() ?? 0;
            if (version != FileVersion) { Console.WriteLine($"[input] {origin}: unsupported version {version}; using defaults"); return false; }

            if (root["bindings"] is JsonObject bindings)
            {
                foreach (KeyValuePair<string, JsonNode> pair in bindings)
                {
                    if (!int.TryParse(pair.Key, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int id) || !actionById.ContainsKey((ControlEnum)id))
                    {
                        Console.WriteLine($"[input] {origin}: dropping bindings of unknown action {pair.Key}");
                        continue;
                    }
                    List<InputSource> list = [];
                    foreach (JsonNode item in pair.Value as JsonArray ?? [])
                    {
                        string s = item?.GetValue<string>();
                        if (InputSource.TryParse(s, out InputSource source)) { if (!list.Contains(source)) list.Add(source); }
                        else Console.WriteLine($"[input] {origin}: dropping unknown source '{s}' of action {pair.Key}");
                    }
                    Bindings[(ControlEnum)id] = list;
                }
            }

            if (root["axes"] is JsonObject axes)
            {
                foreach (KeyValuePair<string, JsonNode> pair in axes)
                {
                    if (!InputSource.TryParse(pair.Key, out InputSource source) || !source.IsAxisLike || pair.Value is not JsonObject settings)
                    {
                        Console.WriteLine($"[input] {origin}: dropping axis settings for '{pair.Key}'");
                        continue;
                    }
                    float deadZone = Math.Clamp((float)(settings["deadZone"]?.GetValue<double>() ?? AxisSettings.Default.DeadZone), 0f, 0.95f);
                    bool invert = settings["invert"]?.GetValue<bool>() ?? false;
                    Axes[(source.Device, source.Element)] = new AxisSettings(deadZone, invert);
                }
            }

            if (root["names"] is JsonObject names)
            {
                foreach (KeyValuePair<string, JsonNode> device in names)
                {
                    if (device.Value is not JsonObject dict) continue;
                    foreach (KeyValuePair<string, JsonNode> pair in dict)
                    {
                        string name = pair.Value?.GetValue<string>();
                        if (InputSource.TryParse(pair.Key, out InputSource element) && !string.IsNullOrWhiteSpace(name)) SetElementName(device.Key, element, name);
                        else Console.WriteLine($"[input] {origin}: dropping name for '{pair.Key}'");
                    }
                }
            }
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            Console.WriteLine($"[input] {origin} is not a valid controls file ({e.Message}); using defaults");
            return false;
        }
    }
}
