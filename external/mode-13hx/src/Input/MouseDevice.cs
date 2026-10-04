using mode13hx.Model;
using Silk.NET.Input;

namespace mode13hx.Input;

// The Silk mouse: five buttons (0/1) and the wheel (sign of this frame's scroll, from Silk's Scroll events).
// Also carries the legacy MOUSE_DELTA_X/Y/WHEEL Control.Delta accumulation, byte-for-byte what EngineWindow does.
public sealed class MouseDevice : InputDeviceBase, IDisposable
{
    private const int ButtonCount = 5;

    private readonly IMouse mouse;
    private float lastMouseX, lastMouseY, lastScrollY;
    private float scrollThisFrame;

    public override InputDeviceKind Kind => InputDeviceKind.Mouse;
    public IMouse Mouse => mouse;

    public MouseDevice(IMouse mouse, int index = 0)
    {
        this.mouse = mouse;
        Index = index;
        Id = InputMap.MouseDeviceId;
        Name = "Mouse";
        Detail = mouse.Name;
        List<InputElement> list = [];
        for (int b = 0; b < ButtonCount; b++) list.Add(new InputElement(b, InputSource.DefaultElementName(InputDeviceKind.Mouse, b), false, 0f));
        list.Add(new InputElement(InputSource.MouseWheel, "Wheel", true, 0f));
        SetElements(list);
        mouse.Scroll += OnScroll;
    }

    private void OnScroll(IMouse m, ScrollWheel wheel) => scrollThisFrame += wheel.Y;

    public override void Poll()
    {
        IsConnected = mouse.IsConnected;
        foreach (InputElement e in Elements)
        {
            if (e.Element == InputSource.MouseWheel) e.Value = Math.Sign(scrollThisFrame);
            else e.Value = mouse.IsButtonPressed((MouseButton)e.Element) ? 1f : 0f;
        }
        scrollThisFrame = 0f;
    }

    // Same arithmetic as the legacy EngineWindow loop (position / scroll deltas since the previous frame).
    public void AccumulateDeltas(IReadOnlyDictionary<ControlEnum, Control> mouseControls)
    {
        float mx = mouse.Position.X, my = mouse.Position.Y;
        if (mouseControls.TryGetValue(ControlEnum.MOUSE_DELTA_X, out Control dx)) Interlocked.Add(ref dx.Delta, (int)(mx - lastMouseX));
        if (mouseControls.TryGetValue(ControlEnum.MOUSE_DELTA_Y, out Control dy)) Interlocked.Add(ref dy.Delta, (int)(my - lastMouseY));
        lastMouseX = mx; lastMouseY = my;

        float scrollY = mouse.ScrollWheels.Count > 0 ? mouse.ScrollWheels[0].Y : 0;
        if (mouseControls.TryGetValue(ControlEnum.MOUSE_DELTA_WHEEL, out Control dw)) Interlocked.Add(ref dw.Delta, (int)(scrollY - lastScrollY));
        lastScrollY = scrollY;
    }

    public void Dispose() => mouse.Scroll -= OnScroll;
}
