using System.Text;
using mode13hx.Input;
using mode13hx.Model;
using mode13hx.Util;
using Silk.NET.Input;

namespace mode13hx.Dialogs;

// Where the host's pointer is this frame, in canvas pixels. The host owns the mouse (the engine grabs it in raw mode, so
// only deltas exist) and integrates the position itself; Present = false hides the pointer and disables hover.
public readonly record struct UiPointer(int X, int Y, bool Present);

public enum UiNav { Up, Down, Left, Right, Accept, Back, Delete, Reset }

// Shared dialog behaviour: navigation from the engine UI actions (ControlEnum.UI_*) with press edges and key repeat,
// pointer hover / click, a modal prompt state (capture, text entry), scrolling lists, drawing through an IDialogStyle.
// Update and Draw are called by the host on its render thread, once per frame, while the dialog is open. No static state.
//
// Subclass: fill Rows (or several DialogLists via Lists + LayoutContent) in OnOpened / OnUpdate and give rows callbacks;
// override Navigate for behaviour the row callbacks cannot express.
public abstract class DialogBase
{
    public const double RepeatDelay = 0.35;
    public const double RepeatInterval = 0.07;
    public const double CaptureTimeout = 10.0;
    public const int MaxTextLength = 40;

    private static readonly (UiNav Nav, ControlEnum Action, bool Repeats)[] NavActions =
    [
        (UiNav.Up, ControlEnum.UI_UP, true),
        (UiNav.Down, ControlEnum.UI_DOWN, true),
        (UiNav.Left, ControlEnum.UI_LEFT, true),
        (UiNav.Right, ControlEnum.UI_RIGHT, true),
        (UiNav.Accept, ControlEnum.UI_ACCEPT, false),
        (UiNav.Delete, ControlEnum.UI_DELETE, false),
        (UiNav.Reset, ControlEnum.UI_RESET, false),
        (UiNav.Back, ControlEnum.UI_BACK, false),
    ];

    private readonly Control[] navControls;
    private readonly KeyRepeat[] navRepeat;
    private readonly bool[] navFired;
    private readonly Dictionary<InputSource, bool> keyPrevious = new();
    private readonly KeyRepeat backspaceRepeat = new();

    private Func<bool> promptTick;
    private Action promptCancel;
    private bool promptBackCancels;
    private UiPointer pointer;
    private (int X, int Y)? lastPointer;
    private double lastDt;
    private IDialogStyle style;

    protected DialogBase(InputPoller poller, IDialogStyle style)
    {
        Poller = poller ?? throw new ArgumentNullException(nameof(poller));
        Style = style ?? throw new ArgumentNullException(nameof(style));
        List = new DialogList();
        ActiveList = List;
        TextSource = poller.DrainTypedText;
        navControls = NavActions.Select(n => Control.Create(n.Action)).ToArray();
        navRepeat = NavActions.Select(_ => new KeyRepeat()).ToArray();
        navFired = new bool[NavActions.Length];
    }

    public InputPoller Poller { get; }
    public InputMap Map => Poller.Map;
    // The look; a host may swap it while the dialog is open (a new scale after the window resized, say).
    public IDialogStyle Style
    {
        get => style;
        set => style = value ?? throw new ArgumentNullException(nameof(value));
    }
    public string Title { get; set; } = "";
    public bool IsOpen { get; private set; }

    // Seconds of Update time since construction (row flashing, caret blink, prompt timeouts).
    public double Time { get; private set; }

    // Hint line(s) under the lists, and a transient status line above them (a conflict, "cancelled", ...).
    public string Footer { get; set; } = "";
    public string Status { get; set; } = "";

    // Where text entry reads typed characters; defaults to the poller's keyboard queue. Tests and hosts may replace it.
    public Action<StringBuilder> TextSource { get; set; }

    public event Action Closed;
    public event Action Changed;

    protected DialogList List { get; }
    protected List<DialogRow> Rows => List.Rows;
    protected DialogList ActiveList { get; set; }
    protected virtual IEnumerable<DialogList> Lists => [List];

    public IReadOnlyList<DialogRow> AllRows => List.Rows;
    public DialogRow FocusedRow => ActiveList.FocusedItem;
    public int FocusedCell => ActiveList.CellFor(ActiveList.FocusedItem);

    public bool IsPromptActive => promptTick != null;
    public string PromptMessage { get; protected set; }
    protected double PromptElapsed { get; private set; }

    // (x, y, w, h) of the last Draw / Arrange.
    public (int X, int Y, int W, int H) Bounds { get; private set; }

    // ---- lifecycle ----------------------------------------------------------------------------------------------

    public void Open()
    {
        if (IsOpen) return;
        IsOpen = true;
        Status = "";
        SeedEdges();
        lastPointer = null;
        ActiveList = List;
        OnOpened();
    }

    public void Close()
    {
        if (!IsOpen) return;
        if (IsPromptActive) CancelPrompt();
        IsOpen = false;
        OnClosed();
        Closed?.Invoke();
    }

    protected virtual void OnOpened() { }
    protected virtual void OnClosed() { }
    protected virtual void OnUpdate(double dt) { }      // every open frame, before input is handled
    protected virtual void OnUpdated() { }              // every open frame, after input (refresh what the input changed)
    protected virtual void OnBack() => Close();

    protected void RaiseChanged() => Changed?.Invoke();

    // Focus the first row (of the main list) that matches; for hosts that open a dialog at a given entry, and for tests.
    public bool Focus(Predicate<DialogRow> match, int cell = 0)
    {
        if (!List.Focus(match)) return false;
        ActiveList = List;
        List.FocusedCell = cell;
        return true;
    }

    // ---- per frame ----------------------------------------------------------------------------------------------

    public void Update(double dt, UiPointer pointer)
    {
        Time += dt;
        lastDt = dt;
        this.pointer = pointer;
        SampleEdges(dt);
        if (!IsOpen) return;

        OnUpdate(dt);

        if (IsPromptActive)
        {
            PromptElapsed += dt;
            if (promptBackCancels && WasPressed(UiNav.Back)) CancelPrompt();
            else if (promptTick()) EndPrompt();
        }
        else
        {
            HoverFromPointer();
            foreach ((UiNav nav, _, _) in NavActions)
            {
                if (!IsOpen || IsPromptActive) break;
                if (!WasPressed(nav)) continue;
                if (nav == UiNav.Accept && !AimAtPointerClick()) continue;
                Navigate(nav);
            }
        }

        if (IsOpen) OnUpdated();
    }

    // True when the UI action's press edge (or a repeat, for the four directions) happened this frame.
    protected bool WasPressed(UiNav nav)
    {
        for (int i = 0; i < NavActions.Length; i++) if (NavActions[i].Nav == nav) return navFired[i];
        return false;
    }

    private void SeedEdges()
    {
        for (int i = 0; i < NavActions.Length; i++) { navRepeat[i].Seed(navControls[i].Active); navFired[i] = false; }
        keyPrevious.Clear();
    }

    private void SampleEdges(double dt)
    {
        for (int i = 0; i < NavActions.Length; i++)
        {
            bool held = navControls[i].Active;
            navFired[i] = NavActions[i].Repeats ? navRepeat[i].Tick(held, dt) : navRepeat[i].Edge(held);
        }
    }

    // The default behaviour on the active list; row callbacks first, then focus movement.
    protected virtual void Navigate(UiNav nav)
    {
        DialogList list = ActiveList;
        DialogRow row = list.FocusedItem;
        int cell = list.CellFor(row);
        switch (nav)
        {
            case UiNav.Up: list.Move(-1); break;
            case UiNav.Down: list.Move(1); break;
            case UiNav.Left: if (row?.OnLeft?.Invoke(cell) != true) list.MoveCell(-1); break;
            case UiNav.Right: if (row?.OnRight?.Invoke(cell) != true) list.MoveCell(1); break;
            case UiNav.Accept: row?.OnAccept?.Invoke(cell); break;
            case UiNav.Delete: row?.OnDelete?.Invoke(cell); break;
            case UiNav.Reset: row?.OnReset?.Invoke(cell); break;
            case UiNav.Back: OnBack(); break;
        }
    }

    // Pointer movement focuses the row (and cell) under it; a still pointer leaves keyboard / pad focus alone.
    private void HoverFromPointer()
    {
        if (!pointer.Present) { lastPointer = null; return; }
        (int, int) now = (pointer.X, pointer.Y);
        if (lastPointer == now) return;
        bool moved = lastPointer != null; // the first sighting after Open only records where the pointer is
        lastPointer = now;
        if (moved) FocusAt(pointer.X, pointer.Y);
    }

    private bool FocusAt(int px, int py)
    {
        foreach (DialogList list in Lists)
        {
            if (!list.HitTest(px, py, out int row, out int cell)) continue;
            if (!list.Focus(row)) return false;
            ActiveList = list;
            if (cell >= 0) list.FocusedCell = cell;
            return true;
        }
        return false;
    }

    // A click (ACCEPT while the left mouse button is down) acts on the row under the pointer, and on nothing when the
    // pointer is not over a row. Other ACCEPT sources act on the focused row.
    private bool AimAtPointerClick()
    {
        if (!pointer.Present || !IsHeld(InputSource.MouseButton(0))) return true;
        return FocusAt(pointer.X, pointer.Y);
    }

    // ---- raw element helpers (for prompts) ------------------------------------------------------------------------

    protected bool IsHeld(InputSource source)
    {
        foreach ((mode13hx.Input.IInputDevice _, float value) in Poller.State.Read(source))
            if (value >= InputState.ActivationThreshold) return true;
        return false;
    }

    // Press edge of one element, tracked per call site's source; the first query only records the state.
    protected bool KeyPressed(Key key)
    {
        InputSource source = InputSource.Key(key);
        bool held = IsHeld(source);
        bool known = keyPrevious.TryGetValue(source, out bool before);
        keyPrevious[source] = held;
        return known && held && !before;
    }

    // Esc on the keyboard, or no input for CaptureTimeout seconds: the way out of a capture prompt that does not
    // steal the UI BACK sources (a pad's B or the right mouse button are bindable).
    protected bool CaptureCancelled() => KeyPressed(Key.Escape) || PromptElapsed >= CaptureTimeout;

    // ---- prompt ------------------------------------------------------------------------------------------------

    // Modal: navigation is swallowed and tick runs every Update until it returns true. backCancels = BACK ends it
    // (calling onCancel); a prompt that must not steal BACK's sources passes false and cancels inside tick.
    public void BeginPrompt(string message, Func<bool> tick, bool backCancels = true, Action onCancel = null)
    {
        PromptMessage = message;
        promptTick = tick ?? throw new ArgumentNullException(nameof(tick));
        promptCancel = onCancel;
        promptBackCancels = backCancels;
        PromptElapsed = 0;
        keyPrevious.Clear();
    }

    protected void EndPrompt()
    {
        promptTick = null;
        promptCancel = null;
        PromptMessage = null;
    }

    public void CancelPrompt()
    {
        Action cancel = promptCancel;
        EndPrompt();
        cancel?.Invoke();
    }

    // Text entry in a prompt: typed characters append, Backspace deletes (with repeat), ACCEPT commits (onDone gets the
    // text), BACK cancels (onCancel). Characters typed before the prompt opened are discarded.
    public void EditText(string initial, Action<string> onDone, string caption = "Type a name", Action onCancel = null)
    {
        StringBuilder text = new(initial ?? "");
        TextSource?.Invoke(null);
        backspaceRepeat.Seed(IsHeld(InputSource.Key(Key.Backspace)));
        StringBuilder typed = new();

        string Compose() => $"{caption}\n{text}{(((int)(Time * 2) & 1) == 0 ? "_" : " ")}\nEnter = save   Esc = cancel";

        BeginPrompt(Compose(), () =>
        {
            typed.Clear();
            TextSource?.Invoke(typed);
            foreach (char ch in typed.ToString())
                if (!char.IsControl(ch) && ch < 256 && text.Length < MaxTextLength) text.Append(ch);
            if (backspaceRepeat.Tick(IsHeld(InputSource.Key(Key.Backspace)), lastDt) && text.Length > 0) text.Length--;
            if (WasPressed(UiNav.Accept))
            {
                onDone?.Invoke(text.ToString());
                return true;
            }
            PromptMessage = Compose();
            return false;
        }, true, onCancel);
    }

    // ---- drawing -----------------------------------------------------------------------------------------------

    private int StyleScale => Math.Max(1, Style.Scale);
    private int LineHeight => ((Style.Font?.CharacterHeight ?? 16) + 4) * StyleScale;

    private string[] FooterLines()
    {
        List<string> lines = [];
        if (!string.IsNullOrEmpty(Status)) lines.Add(Status);
        if (!string.IsNullOrEmpty(Footer)) lines.AddRange(Footer.Split('\n'));
        return lines.ToArray();
    }

    // Lays the dialog out in (x, y, w, h) without drawing: what Draw does first. Hover / click hit-testing uses the
    // last layout, so a host that updates before its first Draw may call this.
    public void Arrange(int x, int y, int w, int h)
    {
        Bounds = (x, y, w, h);
        int pad = Style.Padding;
        int titleHeight = Style.RowHeight + pad;
        int footerHeight = FooterLines().Length * LineHeight;
        LayoutContent(x + pad, y + titleHeight + pad, Math.Max(0, w - 2 * pad), Math.Max(0, h - titleHeight - 2 * pad - footerHeight));
    }

    // Default: the main list fills the content area. Override to place several lists.
    protected virtual void LayoutContent(int x, int y, int w, int h) => List.SetRect(x, y, w, h, Style.RowHeight);

    public void Draw(Canvas canvas, int x, int y, int w, int h)
    {
        if (!IsOpen) return;
        Arrange(x, y, w, h);
        Style.DrawPanel(canvas, x, y, w, h, Title);

        DrawContent(canvas);

        string[] footer = FooterLines();
        int fy = y + h - Style.Padding - footer.Length * LineHeight + 2 * StyleScale;
        for (int i = 0; i < footer.Length; i++)
        {
            canvas.SetClip(x, y, w, h);
            Style.DrawText(canvas, x + Style.Padding, fy + i * LineHeight, footer[i], i == 0 && !string.IsNullOrEmpty(Status));
            canvas.ResetClip();
        }

        if (IsPromptActive)
        {
            string[] lines = (PromptMessage ?? "").Split('\n');
            int ph = lines.Length * (Style.Font?.CharacterHeight ?? 16) * StyleScale + 4 * Style.Padding;
            int pw = Math.Max(w * 3 / 4, 0);
            canvas.SetClip(x, y, w, h);
            Style.DrawPrompt(canvas, x + (w - pw) / 2, y + (h - ph) / 2, pw, ph, PromptMessage);
            canvas.ResetClip();
        }

        if (pointer.Present) Style.DrawPointer(canvas, pointer.X, pointer.Y);
    }

    // Draw centred at a fraction of the canvas size (Canvas does not expose its size, so the host passes it).
    public void DrawCentered(Canvas canvas, int canvasWidth, int canvasHeight, float fraction = 0.8f)
    {
        int w = (int)(canvasWidth * fraction), h = (int)(canvasHeight * fraction);
        Draw(canvas, (canvasWidth - w) / 2, (canvasHeight - h) / 2, w, h);
    }

    // The lists, each clipped to its rectangle. Leaves the canvas clip reset.
    protected virtual void DrawContent(Canvas canvas)
    {
        foreach (DialogList list in Lists)
        {
            canvas.SetClip(list.X, list.Y, Math.Max(0, list.Width), Math.Max(0, list.Height));
            list.Draw(canvas, Style, list == ActiveList && !IsPromptActive, Time);
            canvas.ResetClip();
        }
    }
}

// Press edge + hold-to-repeat for one digital input.
internal sealed class KeyRepeat
{
    private bool previous;
    private bool suppressed; // held when seeded: no edge and no repeat until released
    private double heldFor;
    private double nextFire;

    public void Seed(bool held) { previous = held; suppressed = held; heldFor = 0; nextFire = DialogBase.RepeatDelay; }

    public bool Edge(bool held)
    {
        if (!held) suppressed = false;
        bool fired = held && !previous;
        previous = held;
        return fired;
    }

    public bool Tick(bool held, double dt)
    {
        if (!held) { previous = false; suppressed = false; return false; }
        if (suppressed) return false;
        if (!previous)
        {
            previous = true;
            heldFor = 0;
            nextFire = DialogBase.RepeatDelay;
            return true;
        }
        heldFor += dt;
        if (heldFor < nextFire) return false;
        nextFire += DialogBase.RepeatInterval;
        if (nextFire <= heldFor) nextFire = heldFor + DialogBase.RepeatInterval; // one repeat per frame at most
        return true;
    }
}
