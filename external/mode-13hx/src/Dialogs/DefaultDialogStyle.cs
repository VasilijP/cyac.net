using mode13hx.Model;
using mode13hx.Util;

namespace mode13hx.Dialogs;

// The engine look: dark blue-grey panel, white 9×16 text, a highlight band on the focused row and a lighter box on the
// focused cell, green axis bars with the dead zone greyed and a red mark at 0, buttons as boxes that fill when pressed.
// Size-agnostic: everything is laid out from the rectangle it is given. Scale (≥ 1) multiplies every metric (row height,
// padding, column gap, borders, bars, boxes, the pointer) and draws the text scale× through DrawStringScaled, so a 4K
// frame gets dialogs as legible as a 1080p one; the Base* properties are the scale-1 metrics.
public sealed class DefaultDialogStyle : IDialogStyle
{
    public DefaultDialogStyle(int scale = 1) => Scale = Math.Max(1, scale);

    public int Scale { get; }

    public int BaseRowHeight { get; init; } = 22;
    public int BasePadding { get; init; } = 8;
    public int BaseColumnGap { get; init; } = 12;

    public int RowHeight => BaseRowHeight * Scale;
    public int Padding => BasePadding * Scale;
    public int ColumnGap => BaseColumnGap * Scale;
    public Font Font { get; init; } = Canvas.Font9X16;

    public uint PanelColor { get; init; } = Func.EncodePixelColor(0x1A, 0x1E, 0x28);
    public uint BorderColor { get; init; } = Func.EncodePixelColor(0x6E, 0x78, 0x8C);
    public uint TitleColor { get; init; } = Func.EncodePixelColor(0x2A, 0x3C, 0x64);
    public uint TextColor { get; init; } = Func.EncodePixelColor(0xFF, 0xFF, 0xFF);
    public uint EmphasisColor { get; init; } = Func.EncodePixelColor(0xFF, 0xD2, 0x78);
    public uint DisabledColor { get; init; } = Func.EncodePixelColor(0x78, 0x78, 0x78);
    public uint FocusColor { get; init; } = Func.EncodePixelColor(0x32, 0x46, 0x6E);
    public uint FocusCellColor { get; init; } = Func.EncodePixelColor(0x50, 0x6E, 0xAA);
    public uint BarBackColor { get; init; } = Func.EncodePixelColor(0x28, 0x28, 0x28);
    public uint DeadZoneColor { get; init; } = Func.EncodePixelColor(0x55, 0x55, 0x55);
    public uint BarColor { get; init; } = Func.EncodePixelColor(0x00, 0xC8, 0x00);
    public uint InvertedBarColor { get; init; } = Func.EncodePixelColor(0xE6, 0x96, 0x00);
    public uint ZeroMarkColor { get; init; } = Func.EncodePixelColor(0xFF, 0x00, 0x00);
    public uint PromptColor { get; init; } = Func.EncodePixelColor(0x14, 0x28, 0x46);

    private int CharWidth => (Font?.CharacterWidth ?? 9) * Scale;
    private int CharHeight => (Font?.CharacterHeight ?? 16) * Scale;

    // A border Scale pixels thick inside (x, y, w, h), drawn `rings` times as thick.
    private void Border(Canvas c, int x, int y, int w, int h, uint color, int rings = 1)
    {
        for (int i = 0; i < rings * Scale; i++) c.DrawRect(x + i, y + i, w - 2 * i, h - 2 * i, color);
    }

    public void DrawPanel(Canvas c, int x, int y, int w, int h, string title)
    {
        c.FillRect(x, y, w, h, PanelColor);
        int bar = RowHeight + Padding;
        c.FillRect(x, y, w, bar, TitleColor);
        Border(c, x, y, w, h, BorderColor, 2);
        if (!string.IsNullOrEmpty(title)) Text(c, Fit(title, w - 2 * Padding), x + Padding, y + (bar - CharHeight) / 2, EmphasisColor);
    }

    public void DrawRow(Canvas c, int x, int y, int w, int h, string label, string[] cells, int[] cellWidths, bool focused, int focusedCell, bool heading, bool disabled)
    {
        int cellsWidth = 0;
        if (cellWidths != null) foreach (int cw in cellWidths) cellsWidth += cw;
        int labelWidth = Math.Max(0, w - cellsWidth);
        int ty = y + (h - CharHeight) / 2;

        if (heading)
        {
            Text(c, Fit(label, labelWidth - Padding), x + Padding / 2, ty, EmphasisColor);
            c.FillRect(x, y + h - 2 * Scale, w, Scale, BorderColor);
            DrawCells(c, x + labelWidth, ty, y, h, cells, cellWidths, -1, EmphasisColor);
            return;
        }

        if (focused) c.FillRect(x, y, w, h, FocusColor);
        uint color = disabled ? DisabledColor : TextColor;
        Text(c, Fit(label, labelWidth - Padding), x + Padding / 2, ty, color);
        DrawCells(c, x + labelWidth, ty, y, h, cells, cellWidths, focused ? focusedCell : -1, color);
    }

    private void DrawCells(Canvas c, int cx, int ty, int y, int h, string[] cells, int[] cellWidths, int focusedCell, uint color)
    {
        if (cells == null || cellWidths == null) return;
        for (int i = 0; i < cells.Length && i < cellWidths.Length; i++)
        {
            int cw = cellWidths[i];
            if (i == focusedCell)
            {
                c.FillRect(cx + Scale, y + Scale, cw - 2 * Scale, h - 2 * Scale, FocusCellColor);
                Border(c, cx + Scale, y + Scale, cw - 2 * Scale, h - 2 * Scale, TextColor);
            }
            if (!string.IsNullOrEmpty(cells[i])) Text(c, Fit(cells[i], cw - Padding), cx + Padding / 2, ty, color);
            cx += cw;
        }
    }

    public void DrawText(Canvas c, int x, int y, string text, bool emphasised) => Text(c, text, x, y, emphasised ? EmphasisColor : TextColor);

    public void DrawAxisBar(Canvas c, int x, int y, int w, int h, float value, float deadZone, bool inverted, bool bipolar)
    {
        int s = Scale;
        if (w < 4 * s || h < 4 * s) return;
        c.FillRect(x, y, w, h, BarBackColor);
        int inner = w - 2 * s;
        int zero = bipolar ? x + s + inner / 2 : x + s;
        float span = bipolar ? inner / 2f : inner;

        // Dead zone: a greyed band with a light diagonal hatch around zero.
        int dz = (int)(Math.Clamp(deadZone, 0f, 1f) * span);
        int dzStart = bipolar ? zero - dz : zero;
        int dzWidth = bipolar ? 2 * dz : dz;
        c.FillRect(dzStart, y + s, dzWidth, h - 2 * s, DeadZoneColor);
        c.SetPenColor(BarBackColor);
        for (int hx = dzStart; hx < dzStart + dzWidth; hx += s)
        for (int k = s; k < h - s; k += s)
            if (((hx / s + k / s) & 3) == 0) c.Rectangle(hx, y + k, Math.Min(s, dzStart + dzWidth - hx), Math.Min(s, h - s - k));

        float v = Math.Clamp(value, bipolar ? -1f : 0f, 1f);
        int len = (int)(Math.Abs(v) * span);
        uint bar = inverted ? InvertedBarColor : BarColor;
        if (v >= 0) c.FillRect(zero, y + 2 * s, len, h - 4 * s, bar);
        else c.FillRect(zero - len, y + 2 * s, len, h - 4 * s, bar);

        c.FillRect(zero, y, s, h, ZeroMarkColor);
        Border(c, x, y, w, h, BorderColor);
    }

    public void DrawButtonBox(Canvas c, int x, int y, int size, bool pressed, string label)
    {
        if (size < 3 * Scale) return;
        if (pressed) c.FillRect(x, y, size, size, BarColor);
        Border(c, x, y, size, size, TextColor);
        if (!string.IsNullOrEmpty(label)) Text(c, label, x + size + Padding / 2, y + (size - CharHeight) / 2, TextColor);
    }

    public void DrawPrompt(Canvas c, int x, int y, int w, int h, string message)
    {
        c.FillRect(x, y, w, h, PromptColor);
        Border(c, x, y, w, h, EmphasisColor, 2);
        string[] lines = (message ?? "").Split('\n');
        int ty = y + (h - lines.Length * CharHeight) / 2;
        foreach (string line in lines)
        {
            string fitted = Fit(line, w - 2 * Padding);
            Text(c, fitted, x + (w - fitted.Length * CharWidth) / 2, ty, TextColor);
            ty += CharHeight;
        }
    }

    public void DrawPointer(Canvas c, int x, int y)
    {
        uint black = Func.EncodePixelColor(0, 0, 0);
        int s = Scale;
        c.SetPenColor(black).FillTriangle(x - s, y - 2 * s, x - s, y + 22 * s, x + 14 * s, y + 16 * s);
        c.SetPenColor(TextColor).FillTriangle(x, y, x, y + 18 * s, x + 11 * s, y + 14 * s);
    }

    // Clip a string to a pixel width (characters of the style's font at its scale), with a trailing '…' when cut.
    public string Fit(string text, int width)
    {
        if (string.IsNullOrEmpty(text)) return "";
        int max = Math.Max(0, width / CharWidth);
        if (text.Length <= max) return text;
        return max <= 1 ? "" : text[..(max - 1)] + CanvasShapes.Ellipsis;
    }

    private void Text(Canvas c, string text, int x, int y, uint color)
    {
        if (string.IsNullOrEmpty(text)) return;
        c.SetPenColor(color).DrawStringScaled(text, x, y, Font, Scale);
    }
}
