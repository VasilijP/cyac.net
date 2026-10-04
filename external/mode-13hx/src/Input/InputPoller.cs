using System.Diagnostics;
using System.Globalization;
using System.Text;
using mode13hx.Model;
using Silk.NET.Input;

namespace mode13hx.Input;

// Window-thread input pump used when CommonOptions.InputMap is set: devices poll → Control.Reset() → the map is
// resolved into the Control table → edges for capture. Replaces EngineWindow's two legacy loops; Control.Delta for the
// mouse is accumulated exactly as before.
public sealed class InputPoller : IDisposable
{
    public const float DigitalThreshold = 0.5f;

    public InputState State { get; }
    public InputMap Map { get; }
    public KeyboardDevice Keyboard { get; }
    public MouseDevice Mouse { get; }
    public GamepadSdlHub Gamepads { get; }

    private readonly IReadOnlyDictionary<ControlEnum, Control> mouseControls;
    private readonly Dictionary<ControlEnum, Control> controls = new();
    private readonly List<IInputDevice> fixedDevices = [];
    private InputConsoleLog log;

    // The live constructor (window thread, after the window created its input context).
    public InputPoller(IInputContext context, InputMap map, IReadOnlyDictionary<ControlEnum, Control> mouseControls)
    {
        Map = map ?? throw new ArgumentNullException(nameof(map));
        this.mouseControls = mouseControls;
        if (context.Keyboards.Count > 0) fixedDevices.Add(Keyboard = new KeyboardDevice(context.Keyboards[0]));
        if (context.Mice.Count > 0) fixedDevices.Add(Mouse = new MouseDevice(context.Mice[0]));
        Gamepads = new GamepadSdlHub();
        State = new InputState(fixedDevices);
    }

    // Headless constructor: resolution over whatever devices the state holds (tests, replays).
    public InputPoller(InputMap map, InputState state)
    {
        Map = map ?? throw new ArgumentNullException(nameof(map));
        State = state ?? throw new ArgumentNullException(nameof(state));
    }

    public void Poll()
    {
        if (Gamepads != null && Gamepads.Poll()) State.SetDevices(fixedDevices.Concat(Gamepads.Pads));
        foreach (IInputDevice device in State.Devices) device.Poll();

        Control.Reset();
        if (Mouse != null && mouseControls != null) Mouse.AccumulateDeltas(mouseControls);
        Resolve();
        State.Update();

        if (Map.LogToConsole) (log ??= new InputConsoleLog(this)).Sample();
    }

    public void DrainTypedText(StringBuilder into) => Keyboard?.DrainTypedText(into);

    private Control ControlFor(ControlEnum action)
    {
        if (!controls.TryGetValue(action, out Control control)) controls[action] = control = Control.Create(action);
        return control;
    }

    // Button actions: Active |= any bound source is on. Axis actions: Value = the bound contribution with the largest
    // magnitude, Active = |Value| > 0.5. Does not reset the table (Poll does).
    public void Resolve()
    {
        lock (Map.SyncRoot)
        {
            foreach (KeyValuePair<ControlEnum, List<InputSource>> pair in Map.Bindings)
            {
                if (pair.Value.Count == 0) continue;
                Control control = ControlFor(pair.Key);
                if (Map.KindOf(pair.Key) == ActionKind.Axis)
                {
                    float best = 0f;
                    foreach (InputSource source in pair.Value)
                    {
                        float c = AxisContribution(source);
                        if (MathF.Abs(c) > MathF.Abs(best)) best = c;
                    }
                    control.Value = best;
                    control.Active |= MathF.Abs(best) > DigitalThreshold;
                }
                else
                {
                    bool on = false;
                    foreach (InputSource source in pair.Value) on |= IsOn(source);
                    control.Active |= on;
                }
            }
        }
    }

    // Strongest raw reading of the source's element over the devices it addresses (0 when none is connected).
    private float Raw(InputSource source)
    {
        float best = 0f;
        foreach (IInputDevice device in State.Devices)
        {
            if (!device.IsConnected || device.Kind != source.Device) continue;
            if (source.DeviceIndex >= 0 && device.Index != source.DeviceIndex) continue;
            float v = device.GetValue(source.Element);
            if (MathF.Abs(v) > MathF.Abs(best)) best = v;
        }
        return best;
    }

    // Dead zone on |v|, rescaled so the output still spans to 1.
    public static float ApplyDeadZone(float v, float deadZone)
    {
        float a = MathF.Abs(v);
        if (a <= deadZone || deadZone >= 1f) return 0f;
        return MathF.Sign(v) * MathF.Min(1f, (a - deadZone) / (1f - deadZone));
    }

    // Axis-like source: dead-zoned value; a whole axis honours Invert, a half keeps only its sign's side.
    // Digital source: ±1 while pressed (Half.Negative → −1, otherwise +1).
    public float AxisContribution(InputSource source)
    {
        float raw = Raw(source);
        if (!source.IsAxisLike) return raw >= DigitalThreshold ? (source.Half == AxisHalf.Negative ? -1f : 1f) : 0f;

        AxisSettings settings = Map.GetAxisSettings(source);
        float v = ApplyDeadZone(raw, settings.DeadZone);
        return source.Half switch
        {
            AxisHalf.Positive => MathF.Max(0f, v),
            AxisHalf.Negative => MathF.Min(0f, v),
            _ => settings.Invert ? -v : v,
        };
    }

    // Digital reading: a button ≥ 0.5; an axis half (or whole axis) whose dead-zoned value reaches 0.5.
    public bool IsOn(InputSource source)
    {
        if (!source.IsAxisLike) return Raw(source) >= DigitalThreshold;
        return MathF.Abs(AxisContribution(source)) >= DigitalThreshold;
    }

    public void Dispose()
    {
        Keyboard?.Dispose();
        Mouse?.Dispose();
        Gamepads?.Dispose();
    }
}

// `test --input-log`: once per second, the connected devices and every control whose Active / Value changed.
internal sealed class InputConsoleLog(InputPoller poller)
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Dictionary<ControlEnum, (bool Active, float Value)> last = new();
    private readonly SortedDictionary<ControlEnum, (bool Active, float Value)> pending = new();

    public void Sample()
    {
        List<ControlEnum> actions;
        lock (poller.Map.SyncRoot) actions = poller.Map.Bindings.Keys.ToList();
        foreach (ControlEnum action in actions)
        {
            Control c = Control.Create(action);
            (bool, float) now = (c.Active, MathF.Round(c.Value, 2));
            if (last.TryGetValue(action, out (bool Active, float Value) before) && before == now) continue;
            if (last.ContainsKey(action) || now.Item1 || now.Item2 != 0f) pending[action] = now;
            last[action] = now;
        }
        if (clock.ElapsedMilliseconds < 1000) return;
        clock.Restart();

        StringBuilder line = new("[input] ");
        line.Append(string.Join(", ", poller.State.Devices.Where(d => d.IsConnected)
            .Select(d => d.Kind == InputDeviceKind.Gamepad ? $"pad{d.Index} {d.Name}" : d.Name)));
        if (poller.Gamepads is { Available: false }) line.Append(" (no gamepads: ").Append(poller.Gamepads.Failure).Append(')');
        if (pending.Count > 0)
        {
            line.Append(" | ");
            line.Append(string.Join(", ", pending.Select(p => p.Value.Value != 0f
                ? $"{p.Key}={p.Value.Value.ToString("0.00", CultureInfo.InvariantCulture)}{(p.Value.Active ? "*" : "")}"
                : $"{p.Key}={(p.Value.Active ? "on" : "off")}")));
            pending.Clear();
        }
        if (poller.State.LastActivated is { } source) line.Append(" | last: ").Append(source).Append(" = ").Append(source.DisplayName(poller.Map));
        Console.WriteLine(line.ToString());
    }
}
