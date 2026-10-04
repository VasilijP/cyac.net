using System.Numerics;
using mode13hx.Configuration;
using mode13hx.Controls;
using mode13hx.Dialogs;
using mode13hx.Input;
using mode13hx.Model;
using mode13hx.Presentation;
using mode13hx.Util;

namespace mode13hx.Paddle;

// `paddle`: a paddle on the analog actions (stick / keys / wheel, mouse deltas add), balls to spawn and clear, and the
// two engine dialogs over the running world (F1 / pad Back = input devices, F10 / pad Start = controls). The map is
// loaded from --controls at start and saved there whenever a dialog closes.
public sealed class PaddleRasterizer : IRasterizer
{
    private static readonly uint[] SpawnColors =
    [
        Func.EncodePixelColor(0x3C, 0xC8, 0x3C),   // green  (A)
        Func.EncodePixelColor(0xE6, 0x3C, 0x3C),   // red    (B)
        Func.EncodePixelColor(0x3C, 0x78, 0xF0),   // blue   (X)
        Func.EncodePixelColor(0xF0, 0xD2, 0x28),   // yellow (Y)
    ];

    private readonly PaddleOptions opts;
    private readonly PaddleWorld world;
    private readonly FrameChart frameChart = new(8, 30, 120, Func.EncodePixelColor(0, 0xFF, 0), FrameBuffer.Fps);
    private readonly Control mouseDx;
    private readonly Control mouseDy;
    private readonly Dictionary<ControlEnum, bool> previous = new();
    private readonly uint background = Func.EncodePixelColor(0x10, 0x12, 0x18);

    private InputMonitorDialog monitor;
    private ControlsDialog controls;
    private DialogBase open;
    private int pointerX, pointerY;
    private float targetX, targetY, targetAngle;
    private bool paused;
    private double elapsed;
    private bool exitRequested;

    public PaddleRasterizer(PaddleOptions opts)
    {
        this.opts = opts;
        opts.InputMap = PaddleActions.BuildMap(opts);
        world = new PaddleWorld(opts.Width, opts.Height, Environment.TickCount);
        targetX = world.Paddle.Center.X;
        targetY = world.Paddle.Center.Y;
        for (int i = 0; i < Math.Max(0, opts.Balls); i++) world.Spawn(SpawnColors[i % SpawnColors.Length]);
        mouseDx = opts.MouseControls[ControlEnum.MOUSE_DELTA_X];
        mouseDy = opts.MouseControls[ControlEnum.MOUSE_DELTA_Y];
        pointerX = opts.Width / 2;
        pointerY = opts.Height / 2;
    }

    public void Render(FrameBuffer buffer, double secondsSinceLastFrame)
    {
        double dt = Math.Clamp(secondsSinceLastFrame, 0, 0.1);
        elapsed += dt;
        EnsureDialogs();

        int dx = Interlocked.Exchange(ref mouseDx.Delta, 0);
        int dy = Interlocked.Exchange(ref mouseDy.Delta, 0);
        // The engine's first mouse deltas are the absolute cursor position (its last position starts at 0): drop them.
        if (elapsed < 0.25) dx = dy = 0;

        // Edges are tracked every frame, dialog or not, so a key held across a dialog closing does not fire.
        bool menu = Edge(ControlEnum.UI_MENU), devices = Edge(ControlEnum.UI_MONITOR), quit = Edge(PaddleActions.QUIT);
        bool clear = Edge(PaddleActions.CLEAR), pause = Edge(PaddleActions.PAUSE);
        bool[] spawn = PaddleActions.Spawns.Select(Edge).ToArray();

        if (open == null || !open.IsPromptActive)
        {
            if (menu && controls != null) Toggle(controls);
            else if (devices && monitor != null) Toggle(monitor);
        }

        if (open is { IsOpen: true })
        {
            pointerX = Math.Clamp(pointerX + dx, 0, opts.Width - 1);
            pointerY = Math.Clamp(pointerY + dy, 0, opts.Height - 1);
            open.Update(dt, new UiPointer(pointerX, pointerY, true));
            world.MovePaddle(world.Paddle.Center, world.Paddle.Angle, dt); // hold still (velocity 0)
        }
        else
        {
            float speed = opts.Width / 1.2f;
            targetX = Math.Clamp(targetX + Control.Create(PaddleActions.PADDLE_X).Value * speed * (float)dt + dx, 0, opts.Width);
            targetY = Math.Clamp(targetY + Control.Create(PaddleActions.PADDLE_Y).Value * speed * (float)dt + dy, 0, opts.Height);
            targetAngle += Control.Create(PaddleActions.PADDLE_ANGLE).Value * 3f * (float)dt;
            world.MovePaddle(new Vector2(targetX, targetY), targetAngle, dt);

            for (int i = 0; i < spawn.Length; i++) if (spawn[i]) world.Spawn(SpawnColors[i]);
            if (clear) world.Clear();
            if (pause) paused = !paused;
            if (quit) RequestExit();
        }

        if (!paused) world.Step(dt);
        if (opts.ExitAfter > 0 && elapsed >= opts.ExitAfter) RequestExit();

        FrameDescriptor frame = buffer.StartNextFrame();
        frame.FrameSpan.Fill(background);
        Canvas canvas = frame.Canvas;
        DrawWorld(canvas);
        DrawHud(canvas);
        if (opts.Dofps) frameChart.Draw(canvas);
        open?.DrawCentered(canvas, opts.Width, opts.Height);
        buffer.FinishFrame(frame);
    }

    private void EnsureDialogs()
    {
        if (monitor != null) return;
        InputPoller poller = opts.InputPoller;
        if (poller == null) return;
        DefaultDialogStyle style = new(Math.Max(1, opts.Height / 540)); // 1080p → 2, 4K → 4: legible at any frame size
        monitor = new InputMonitorDialog(poller, style);
        controls = new ControlsDialog(poller, style);
        monitor.Closed += SaveControls;
        controls.Closed += SaveControls;

        switch (opts.OpenDialog?.Trim().ToLowerInvariant())
        {
            case "controls": Toggle(controls); break;
            case "devices" or "monitor": Toggle(monitor); break;
            case null or "": break;
            default: Console.WriteLine($"[paddle] --open-dialog: unknown dialog '{opts.OpenDialog}' (controls | devices)"); break;
        }
    }

    private void Toggle(DialogBase dialog)
    {
        if (open == dialog && dialog.IsOpen) { dialog.Close(); open = null; return; }
        if (open is { IsOpen: true }) open.Close();
        open = dialog;
        pointerX = opts.Width / 2;
        pointerY = opts.Height / 2;
        dialog.Open();
    }

    private void SaveControls()
    {
        if (open is { IsOpen: false }) open = null;
        InputMap map = opts.InputMap;
        if (map != null && map.Save(opts.ControlsPath)) Console.WriteLine($"[paddle] controls saved to {Path.GetFullPath(opts.ControlsPath)}");
    }

    private void RequestExit()
    {
        if (exitRequested) return;
        exitRequested = true;
        if (open is { IsOpen: true }) open.Close(); // Closed → the controls file is saved
        opts.ExitAction?.Invoke();
    }

    private bool Edge(ControlEnum id)
    {
        bool now = Control.Create(id).Active;
        bool before = previous.GetValueOrDefault(id);
        previous[id] = now;
        return now && !before;
    }

    private void DrawWorld(Canvas canvas)
    {
        foreach (Ball ball in world.Balls)
            canvas.FillCircle((int)MathF.Round(ball.Position.X), (int)MathF.Round(ball.Position.Y), (int)ball.Radius, ball.Color);

        PaddleBody p = world.Paddle;
        uint white = Canvas.White, red = Func.EncodePixelColor(0xFF, 0x30, 0x30);
        float half = p.Thickness / 2f;
        canvas.FillRotatedRect(p.Center.X, p.Center.Y, p.Length, p.Thickness, p.Angle, white);
        canvas.FillCircle((int)MathF.Round(p.EndA.X), (int)MathF.Round(p.EndA.Y), (int)half, white);
        float tip = p.Length * 0.12f;
        Vector2 tipCenter = p.Center + p.Direction * (p.Length / 2f - tip / 2f);
        canvas.FillRotatedRect(tipCenter.X, tipCenter.Y, tip, p.Thickness, p.Angle, red);
        canvas.FillCircle((int)MathF.Round(p.EndB.X), (int)MathF.Round(p.EndB.Y), (int)half, red);
    }

    private void DrawHud(Canvas canvas)
    {
        InputPoller poller = opts.InputPoller;
        IEnumerable<string> names = poller == null ? [] : poller.State.Devices.Where(d => d.IsConnected).Select(d => d.Kind switch
        {
            InputDeviceKind.Keyboard => "keyboard",
            InputDeviceKind.Mouse => "mouse",
            _ => d.Name,
        });
        string line = $"balls: {world.Balls.Count}   devices: {string.Join(", ", names)}   F1 devices   F10 controls   Esc quit{(paused ? "   PAUSED" : "")}";
        canvas.SetPenColor(Canvas.White).DrawString(line, 8, 6, Canvas.Font9X16);
    }
}
