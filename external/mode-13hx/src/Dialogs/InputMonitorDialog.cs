using System.Globalization;
using mode13hx.Input;
using mode13hx.Util;

namespace mode13hx.Dialogs;

// "Input devices": left pane = the devices the poller sees; right pane = the selected device's elements, live. Accept on
// an element renames it (InputMap.SetElementName); on an axis Left / Right step its dead zone and Delete toggles invert
// (InputMap.SetAxisSettings). The first right-pane row captures the next press on the device and jumps to that element;
// any element that fires flashes. Back in the right pane returns to the device list; Back there closes (the host saves
// on Closed).
public class InputMonitorDialog : DialogBase
{
    public const float DeadZoneStep = 0.05f;
    public const float MaxDeadZone = 0.5f;
    public const double FlashSeconds = 1.0;

    private readonly DialogList devices = new();
    private IReadOnlyList<IInputDevice> knownDevices;
    private IInputDevice selected;
    public const string DeviceFooter = "Enter/Right open   Esc close";
    public const string AxisFooter = "Enter rename   Left/Right dead zone   Del invert   Esc back";
    public const string ButtonFooter = "Enter rename   Esc back";
    public const string FindFooter = "Enter find it   Esc back";

    private InputSource? lastSeen;
    private IInputDevice lastSeenDevice;
    private int lastSerial;

    public InputMonitorDialog(InputPoller poller, IDialogStyle style) : base(poller, style)
    {
        Title = "Input devices";
        devices.CellFractions = [0.34f];
        List.CellFractions = [0.30f, 0.24f];
        Footer = DeviceFooter;
    }

    public IInputDevice SelectedDevice => selected;
    public IReadOnlyList<DialogRow> DeviceRows => devices.Rows;
    public bool DevicePaneActive => ActiveList == devices;

    protected override IEnumerable<DialogList> Lists => [devices, List];

    protected override void OnOpened()
    {
        knownDevices = null;
        lastSeen = Poller.State.LastActivated;
        lastSeenDevice = Poller.State.LastActivatedDevice;
        lastSerial = Poller.State.ActivationSerial;
        RefreshDevices();
        ActiveList = devices;
        UpdateFooter();
    }

    public void SelectDevice(IInputDevice device)
    {
        int index = devices.Rows.FindIndex(r => r.Tag == device);
        if (index >= 0) devices.Focus(index);
        if (device != selected) { selected = device; RebuildElements(); }
    }

    protected override void LayoutContent(int x, int y, int w, int h)
    {
        int left = Math.Max(0, w * 3 / 10);
        devices.SetRect(x, y, left, h, Style.RowHeight);
        List.SetRect(x + left + Style.ColumnGap, y, Math.Max(0, w - left - Style.ColumnGap), h, Style.RowHeight);
    }

    protected override void OnUpdate(double dt)
    {
        RefreshDevices();
        SyncSelection();

        // Find-it: every new press edge flashes its row (a repeated press of the same element too: the serial moves);
        // the find row's cell names it.
        InputSource? now = Poller.State.LastActivated;
        IInputDevice nowDevice = Poller.State.LastActivatedDevice;
        int serial = Poller.State.ActivationSerial;
        if (serial != lastSerial || now != lastSeen || nowDevice != lastSeenDevice)
        {
            lastSerial = serial;
            lastSeen = now;
            lastSeenDevice = nowDevice;
            if (now is { } source && nowDevice != null && nowDevice == selected)
            {
                int index = RowOf(source.Element);
                if (index >= 0) Rows[index].FlashUntil = Time + FlashSeconds;
            }
        }
        if (Rows.Count > 0 && Rows[0].Tag == null)
        {
            string last = lastSeen is { } s && lastSeenDevice != null
                ? $"last: {s.DisplayName(Map, lastSeenDevice.Id)} ({lastSeenDevice.Name})"
                : "";
            Rows[0].Cells = ["", last];
        }
    }

    protected override void OnUpdated()
    {
        RefreshElementText();
        UpdateFooter();
    }

    // The hint line follows what the focus is on: the device pane, the find row, an axis row or a button row.
    private void UpdateFooter()
    {
        if (ActiveList == devices) { Footer = DeviceFooter; return; }
        DialogRow row = List.FocusedItem;
        if (row?.Tag is InputElement element && selected != null)
        {
            InputSource source = new(selected.Kind, -1, element.Element, AxisHalf.None);
            Footer = element.IsAxis || source.IsAxisLike ? AxisFooter : ButtonFooter;
        }
        else Footer = FindFooter;
    }

    private void RefreshDevices()
    {
        IReadOnlyList<IInputDevice> list = Poller.State.Devices;
        if (!ReferenceEquals(list, knownDevices))
        {
            knownDevices = list;
            IInputDevice keep = selected;
            devices.Clear();
            foreach (IInputDevice device in list)
            {
                DialogRow row = new() { Label = device.Name, Tag = device };
                row.OnAccept = _ => EnterElements();
                row.OnRight = _ => { EnterElements(); return true; };
                devices.Rows.Add(row);
            }
            if (keep == null || !list.Contains(keep)) keep = list.Count > 0 ? list[0] : null;
            selected = null;
            SelectDevice(keep);
            if (keep == null) { devices.FocusFirst(); RebuildElements(); }
        }
        foreach (DialogRow row in devices.Rows)
        {
            IInputDevice device = (IInputDevice)row.Tag;
            string kind = device.Kind switch
            {
                InputDeviceKind.Keyboard => "keyboard",
                InputDeviceKind.Mouse => "mouse",
                _ => $"pad {device.Index}",
            };
            row.Cells = [device.IsConnected ? kind : kind + " (off)"];
            row.Disabled = !device.IsConnected;
        }
    }

    private void SyncSelection()
    {
        if (devices.FocusedItem?.Tag is IInputDevice focused && focused != selected)
        {
            selected = focused;
            RebuildElements();
        }
    }

    private void EnterElements()
    {
        if (Rows.Count == 0) return;
        ActiveList = List;
        if (List.FocusedItem == null) List.FocusFirst();
    }

    protected override void Navigate(UiNav nav)
    {
        if (nav == UiNav.Back && ActiveList == List) { ActiveList = devices; return; }
        base.Navigate(nav);
        SyncSelection();
    }

    private int RowOf(int element) => Rows.FindIndex(r => r.Tag is InputElement e && e.Element == element);

    private void RebuildElements()
    {
        List.Clear();
        IInputDevice device = selected;
        if (device == null) return;

        DialogRow find = new() { Label = "Press any input to find it", Cells = ["", ""] };
        find.OnAccept = _ => BeginFind(device);
        find.OnLeft = _ => { ActiveList = devices; return true; };
        Rows.Add(find);

        foreach (InputElement element in device.Elements)
        {
            InputSource source = new(device.Kind, -1, element.Element, AxisHalf.None);
            bool axis = element.IsAxis || source.IsAxisLike;
            bool bipolar = !(device.Kind == InputDeviceKind.Gamepad && source.PadKind == InputSource.PadAxisKind && source.PadIndex >= 4); // triggers 0..1
            DialogRow row = new() { Tag = element, Cells = ["", ""], PainterCell = 0 };
            row.OnAccept = _ => BeginRename(device, source);
            if (axis)
            {
                row.OnLeft = _ => { StepDeadZone(source, -DeadZoneStep); return true; };
                row.OnRight = _ => { StepDeadZone(source, DeadZoneStep); return true; };
                row.OnDelete = _ => ToggleInvert(source);
                row.Painter = (c, style, x, y, w, h) =>
                {
                    AxisSettings settings = Map.GetAxisSettings(source);
                    int s = Math.Max(1, style.Scale);
                    style.DrawAxisBar(c, x + 2 * s, y + 4 * s, w - 4 * s, h - 8 * s, device.GetValue(element.Element), settings.DeadZone, settings.Invert, bipolar);
                };
            }
            else
            {
                row.OnLeft = _ => { ActiveList = devices; return true; };
                row.Painter = (c, style, x, y, w, h) =>
                {
                    int s = Math.Max(1, style.Scale);
                    style.DrawButtonBox(c, x + 2 * s, y + 3 * s, h - 6 * s, device.GetValue(element.Element) >= InputState.ActivationThreshold, null);
                };
            }
            Rows.Add(row);
        }
        RefreshElementText();
        List.FocusFirst();
    }

    // Labels and info cells (renames, dead zone, invert, the numeric value).
    private void RefreshElementText()
    {
        IInputDevice device = selected;
        if (device == null) return;
        foreach (DialogRow row in Rows)
        {
            if (row.Tag is not InputElement element) continue;
            InputSource source = new(device.Kind, -1, element.Element, AxisHalf.None);
            string renamed = Map.GetElementName(device.Id, source);
            row.Label = renamed != null ? $"{renamed} ({source.DefaultName})" : source.DefaultName;
        }
    }

    protected override void DrawContent(Canvas canvas)
    {
        // Values change every frame: refresh the info cells right before drawing.
        IInputDevice device = selected;
        if (device != null)
        {
            RefreshElementText();
            foreach (DialogRow row in Rows)
            {
                if (row.Tag is not InputElement element) continue;
                InputSource source = new(device.Kind, -1, element.Element, AxisHalf.None);
                float v = device.GetValue(element.Element);
                if (element.IsAxis || source.IsAxisLike)
                {
                    AxisSettings s = Map.GetAxisSettings(source);
                    row.Cells = ["", string.Create(CultureInfo.InvariantCulture, $"{v:+0.00;-0.00; 0.00} dz {s.DeadZone:0.00}{(s.Invert ? " inv" : "")}")];
                }
                else row.Cells = ["", v >= InputState.ActivationThreshold ? "on" : ""];
            }
        }
        base.DrawContent(canvas);
    }

    public void StepDeadZone(InputSource source, float delta)
    {
        AxisSettings settings = Map.GetAxisSettings(source);
        float dz = MathF.Round(Math.Clamp(settings.DeadZone + delta, 0f, MaxDeadZone) * 100f) / 100f;
        if (dz == settings.DeadZone) return;
        Map.SetAxisSettings(source, settings with { DeadZone = dz });
        Status = string.Create(CultureInfo.InvariantCulture, $"{source.DisplayName(Map, selected?.Id)}: dead zone {dz:0.00}");
        RaiseChanged();
    }

    public void ToggleInvert(InputSource source)
    {
        AxisSettings settings = Map.GetAxisSettings(source);
        Map.SetAxisSettings(source, settings with { Invert = !settings.Invert });
        Status = $"{source.DisplayName(Map, selected?.Id)}: {(settings.Invert ? "not inverted" : "inverted")} (whole-axis bindings)";
        RaiseChanged();
    }

    private void BeginRename(IInputDevice device, InputSource source)
    {
        string current = Map.GetElementName(device.Id, source) ?? "";
        EditText(current, name =>
        {
            Map.SetElementName(device.Id, source, name);
            Status = string.IsNullOrWhiteSpace(name) ? $"{source.DefaultName}: default name" : $"{source.DefaultName} is now \"{name.Trim()}\"";
            RaiseChanged();
        }, $"Rename {source.DefaultName} on {device.Name} (empty = default)");
    }

    private void BeginFind(IInputDevice device)
    {
        Poller.State.ArmCapture(device.Kind);
        BeginPrompt($"Press any input on {device.Name}\n(Esc cancels)", () =>
        {
            if (CaptureCancelled()) { Poller.State.CancelCapture(); return true; }
            if (!Poller.State.TryTakeActivation(out InputSource source)) return false;
            IInputDevice on = Poller.State.LastActivatedDevice;
            if (on != null && on != selected && on.Kind == device.Kind) SelectDevice(on);
            int index = RowOf(source.Element);
            if (index >= 0)
            {
                ActiveList = List;
                List.Focus(index);
                Rows[index].FlashUntil = Time + FlashSeconds;
            }
            return true;
        }, false, () => Poller.State.CancelCapture());
    }
}
