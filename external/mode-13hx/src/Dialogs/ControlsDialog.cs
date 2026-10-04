using mode13hx.Input;
using mode13hx.Model;
using Silk.NET.Input;

namespace mode13hx.Dialogs;

// "Controls": one row per action of the map (grouped, with captions), three cells = the keyboard / mouse / gamepad
// sources bound to it. Accept on a cell captures the next press on that device kind and binds it (sharing a source with
// another action is allowed and reported). On an Axis action Right / Left walk the capture mode whole -> "-" half ->
// "+" half before moving to the next cell (the half matters for digital inputs: a key bound to the "-" half drives -1).
// Delete clears the cell, Reset restores the row's defaults, the last row resets everything. Back closes; the host
// saves on Closed.
public class ControlsDialog : DialogBase
{
    public static readonly InputDeviceKind[] Kinds = [InputDeviceKind.Keyboard, InputDeviceKind.Mouse, InputDeviceKind.Gamepad];

    public const string ResetAllLabel = "Reset all to defaults";

    // Per action row: which half the next capture binds (Axis actions only), and on which cell that was chosen.
    public sealed class ActionRow(ActionInfo info)
    {
        public ActionInfo Info { get; } = info;
        public AxisHalf NextHalf { get; set; }
        public int HalfCell { get; set; } = -1;
    }

    public ControlsDialog(InputPoller poller, IDialogStyle style) : base(poller, style)
    {
        Title = "Controls";
        List.CellFractions = [0.22f, 0.20f, 0.24f];
        Footer = "Enter bind   Del clear   R reset row   Esc close";
    }

    protected override void OnOpened()
    {
        BuildRows();
        List.FocusFirst();
    }

    private void BuildRows()
    {
        List.Clear();
        Rows.Add(new DialogRow { Label = "Action", Cells = ["Keyboard", "Mouse", "Gamepad"], Heading = true });

        List<string> groups = [];
        foreach (ActionInfo info in Map.Actions) if (!groups.Contains(info.Group ?? "")) groups.Add(info.Group ?? "");
        foreach (string group in groups)
        {
            if (group.Length > 0) Rows.Add(new DialogRow { Label = group, Heading = true });
            foreach (ActionInfo info in Map.Actions.Where(a => (a.Group ?? "") == group)) Rows.Add(ActionRowFor(info));
        }

        DialogRow reset = new() { Label = ResetAllLabel, Cells = [] };
        reset.OnAccept = _ => ResetAll();
        reset.OnReset = _ => ResetAll();
        Rows.Add(reset);
        RefreshCells();
    }

    private DialogRow ActionRowFor(ActionInfo info)
    {
        ActionRow state = new(info);
        DialogRow row = new() { Label = info.Name, Tag = state, Cells = ["", "", ""] };
        row.OnAccept = cell => BeginCapture(state, cell);
        row.OnDelete = cell => ClearCell(state, cell);
        row.OnReset = _ =>
        {
            Map.ResetAction(info.Action);
            Status = $"{info.Name}: defaults restored";
            RaiseChanged();
        };
        if (info.Kind == ActionKind.Axis)
        {
            row.OnRight = cell =>
            {
                switch (state.NextHalf)
                {
                    case AxisHalf.None: state.NextHalf = AxisHalf.Negative; state.HalfCell = cell; return true;
                    case AxisHalf.Negative: state.NextHalf = AxisHalf.Positive; state.HalfCell = cell; return true;
                    default: state.NextHalf = AxisHalf.None; return false;
                }
            };
            row.OnLeft = cell =>
            {
                switch (state.NextHalf)
                {
                    case AxisHalf.Positive: state.NextHalf = AxisHalf.Negative; state.HalfCell = cell; return true;
                    case AxisHalf.Negative: state.NextHalf = AxisHalf.None; return true;
                    default: return false;
                }
            };
        }
        return row;
    }

    protected override void OnUpdate(double dt)
    {
        // A half choice belongs to the cell it was made on; moving away forgets it.
        foreach (DialogRow row in Rows)
            if (row.Tag is ActionRow state && state.NextHalf != AxisHalf.None && (row != List.FocusedItem || List.CellFor(row) != state.HalfCell))
                state.NextHalf = AxisHalf.None;
    }

    protected override void OnUpdated() => RefreshCells();

    public void RefreshCells()
    {
        DialogRow focused = List.FocusedItem;
        foreach (DialogRow row in Rows)
        {
            if (row.Tag is not ActionRow state) continue;
            string[] cells = new string[Kinds.Length];
            for (int i = 0; i < Kinds.Length; i++)
            {
                cells[i] = CellText(Map, state.Info.Action, Kinds[i]);
                if (row == focused && i == state.HalfCell && state.NextHalf != AxisHalf.None)
                    cells[i] = $"[bind {(state.NextHalf == AxisHalf.Negative ? "-" : "+")}] " + cells[i];
            }
            row.Cells = cells;
        }
    }

    public static string CellText(InputMap map, ControlEnum action, InputDeviceKind kind) =>
        string.Join(", ", map.SourcesFor(action, kind).Select(s => ShortName(s, map)));

    // ---- editing -----------------------------------------------------------------------------------------------

    private void BeginCapture(ActionRow state, int cell)
    {
        if (cell < 0 || cell >= Kinds.Length) return;
        InputDeviceKind kind = Kinds[cell];
        ActionInfo info = state.Info;
        AxisHalf half = info.Kind == ActionKind.Axis ? state.NextHalf : AxisHalf.None;
        string halfText = half switch { AxisHalf.Negative => " (- half)", AxisHalf.Positive => " (+ half)", _ => "" };

        Poller.State.ArmCapture(kind);
        BeginPrompt($"Press the {KindName(kind)} input for {info.Name}{halfText}\n(Esc cancels)", () =>
        {
            if (CaptureCancelled())
            {
                Poller.State.CancelCapture();
                Status = "Cancelled.";
                return true;
            }
            if (!Poller.State.TryTakeActivation(out InputSource captured)) return false;
            Bind(info, ToBinding(info.Kind, captured, half));
            state.NextHalf = AxisHalf.None;
            return true;
        }, false, () => Poller.State.CancelCapture());
    }

    // Axis action: an axis binds whole unless a half was chosen (then the half actually pushed); a digital input binds
    // to the chosen half (None = +1). Button action: what was captured (an axis crossing = that half).
    public static InputSource ToBinding(ActionKind actionKind, InputSource captured, AxisHalf chosenHalf)
    {
        if (actionKind != ActionKind.Axis) return captured;
        if (captured.IsAxisLike) return chosenHalf == AxisHalf.None ? captured with { Half = AxisHalf.None } : captured;
        return captured with { Half = chosenHalf };
    }

    public void Bind(ActionInfo info, InputSource source)
    {
        List<string> others = Map.Conflicts(source).Where(a => a != info.Action).Select(a => Map.GetAction(a)?.Name ?? a.ToString()).ToList();
        Map.Bind(info.Action, source);
        string name = ShortName(source, Map);
        Status = others.Count > 0 ? $"{name} bound to {info.Name}; also used by {string.Join(", ", others)}" : $"{name} bound to {info.Name}";
        RaiseChanged();
    }

    private void ClearCell(ActionRow state, int cell)
    {
        if (cell < 0 || cell >= Kinds.Length) return;
        IReadOnlyList<InputSource> sources = Map.SourcesFor(state.Info.Action, Kinds[cell]);
        if (sources.Count == 0) return;
        foreach (InputSource source in sources) Map.Unbind(state.Info.Action, source);
        Status = $"{state.Info.Name}: {KindName(Kinds[cell])} bindings cleared";
        RaiseChanged();
    }

    private void ResetAll()
    {
        Map.ResetAll();
        Status = "All controls reset to defaults";
        RaiseChanged();
    }

    private static string KindName(InputDeviceKind kind) => kind switch
    {
        InputDeviceKind.Keyboard => "keyboard",
        InputDeviceKind.Mouse => "mouse",
        _ => "gamepad",
    };

    // ---- short names -------------------------------------------------------------------------------------------

    private static readonly string[] PadButtonShort =
        ["A", "B", "X", "Y", "Back", "Guide", "Start", "LS", "RS", "LB", "RB", "D-up", "D-down", "D-left", "D-right", "Misc", "P1", "P2", "P3", "P4", "Touch"];

    // Compact cell text: the user's rename if any, else a short hardware name ("Space", "left", "wheel up", "A", "RT+",
    // "LS left"); a half is shown as "-" / "+" or as a direction.
    public static string ShortName(InputSource source, InputMap map)
    {
        string renamed = map?.FindElementName(source.ElementKey, null);
        string sign = source.Half switch { AxisHalf.Negative => "-", AxisHalf.Positive => "+", _ => "" };
        if (renamed != null) return renamed + sign;

        switch (source.Device)
        {
            case InputDeviceKind.Keyboard:
                string key = ((Key)source.Element).ToString();
                if (key.StartsWith("Number", StringComparison.Ordinal) && key.Length == 7) key = key[6..];
                return key + sign;

            case InputDeviceKind.Mouse:
                if (source.Element == InputSource.MouseWheel)
                    return source.Half switch { AxisHalf.Positive => "wheel up", AxisHalf.Negative => "wheel down", _ => "wheel" };
                string button = source.Element >= 0 && source.Element < InputSource.MouseButtonNames.Length ? InputSource.MouseButtonNames[source.Element] : $"button{source.Element + 1}";
                return button + sign;

            default:
                int index = source.PadIndex;
                switch (source.PadKind)
                {
                    case InputSource.PadButtonKind:
                        return (index < PadButtonShort.Length ? PadButtonShort[index] : $"Btn{index}") + sign;
                    case InputSource.PadAxisKind:
                        if (index >= 4) return (index == 4 ? "LT" : "RT") + sign;
                        string stick = index < 2 ? "LS" : "RS";
                        bool vertical = (index & 1) == 1;
                        return source.Half switch
                        {
                            AxisHalf.None => $"{stick} {(vertical ? "Y" : "X")}",
                            AxisHalf.Negative => $"{stick} {(vertical ? "up" : "left")}",
                            _ => $"{stick} {(vertical ? "down" : "right")}",
                        };
                    case InputSource.RawButtonKind: return $"Btn{index}" + sign;
                    case InputSource.RawAxisKind: return $"Axis{index}" + sign;
                    case InputSource.RawHatKind:
                        return $"Hat{index}" + source.Half switch { AxisHalf.Positive => " up", AxisHalf.Negative => " down", _ => " Y" };
                    case InputSource.RawHatXKind:
                        return $"Hat{index}" + source.Half switch { AxisHalf.Positive => " right", AxisHalf.Negative => " left", _ => " X" };
                    default:
                        return source.ToString();
                }
        }
    }
}
