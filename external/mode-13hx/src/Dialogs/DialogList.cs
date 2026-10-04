using mode13hx.Util;

namespace mode13hx.Dialogs;

// A scrolling list of rows inside a rectangle: focus (row + cell), scrolling that keeps the focus visible, hit testing
// for the pointer, drawing through the style. The rectangle is set by the dialog's layout each Draw (or Arrange).
public sealed class DialogList
{
    public List<DialogRow> Rows { get; } = [];

    // Width of each cell as a fraction of the list width; the label gets what is left.
    public float[] CellFractions { get; set; } = [];

    public int Focused { get; private set; } = -1;
    public int FocusedCell { get; set; }
    public int Scroll { get; private set; }

    public int X { get; private set; }
    public int Y { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int RowHeight { get; private set; } = 1;

    public DialogRow FocusedItem => Focused >= 0 && Focused < Rows.Count ? Rows[Focused] : null;
    public int VisibleCount => Math.Max(1, Height / Math.Max(1, RowHeight));

    public void SetRect(int x, int y, int w, int h, int rowHeight)
    {
        X = x; Y = y; Width = w; Height = h; RowHeight = Math.Max(1, rowHeight);
        EnsureVisible();
    }

    // The focused cell as it applies to a row (clamped; -1 for a row without cells).
    public int CellFor(DialogRow row) => row == null || row.Cells == null || row.Cells.Length == 0 ? -1 : Math.Clamp(FocusedCell, 0, row.Cells.Length - 1);

    public void Clear()
    {
        Rows.Clear();
        Focused = -1;
        Scroll = 0;
    }

    public bool Focus(int index)
    {
        if (index < 0 || index >= Rows.Count || !Rows[index].Focusable) return false;
        Focused = index;
        EnsureVisible();
        return true;
    }

    public bool Focus(Predicate<DialogRow> match)
    {
        int index = Rows.FindIndex(match);
        return index >= 0 && Focus(index);
    }

    public void FocusFirst()
    {
        Focused = -1;
        Scroll = 0;
        for (int i = 0; i < Rows.Count; i++) if (Focus(i)) return;
    }

    // Keep the focus on a focusable row after the rows changed.
    public void ClampFocus()
    {
        if (Rows.Count == 0) { Focused = -1; Scroll = 0; return; }
        if (Focused >= 0 && Focused < Rows.Count && Rows[Focused].Focusable) { EnsureVisible(); return; }
        int start = Math.Clamp(Focused, 0, Rows.Count - 1);
        for (int i = start; i < Rows.Count; i++) if (Focus(i)) return;
        for (int i = start; i >= 0; i--) if (Focus(i)) return;
        Focused = -1;
    }

    // Moves over headings; stops at the ends (no wrap). True when the focus moved.
    public bool Move(int delta)
    {
        if (Rows.Count == 0) return false;
        int i = Focused < 0 ? (delta > 0 ? -1 : Rows.Count) : Focused;
        int step = Math.Sign(delta);
        for (int n = 0; n < Math.Abs(delta); n++)
        {
            int j = i + step;
            while (j >= 0 && j < Rows.Count && !Rows[j].Focusable) j += step;
            if (j < 0 || j >= Rows.Count) break;
            i = j;
        }
        if (i == Focused || i < 0 || i >= Rows.Count) { EnsureVisible(); return false; }
        return Focus(i);
    }

    public bool MoveCell(int delta)
    {
        DialogRow row = FocusedItem;
        if (row == null || row.Cells == null || row.Cells.Length == 0) return false;
        int before = CellFor(row);
        int after = Math.Clamp(before + delta, 0, row.Cells.Length - 1);
        FocusedCell = after;
        return after != before;
    }

    public void EnsureVisible()
    {
        if (Height <= 0) return;
        int visible = VisibleCount;
        if (Focused >= 0)
        {
            // Show the caption above the first row of a section when it fits.
            int top = Focused > 0 && Rows[Focused - 1].Heading ? Focused - 1 : Focused;
            if (top < Scroll) Scroll = top;
            if (Focused >= Scroll + visible) Scroll = Focused - visible + 1;
        }
        Scroll = Math.Clamp(Scroll, 0, Math.Max(0, Rows.Count - visible));
    }

    // Scroll so a row is visible without moving the focus.
    public void Reveal(int index)
    {
        if (Height <= 0 || index < 0 || index >= Rows.Count) return;
        int visible = VisibleCount;
        if (index < Scroll) Scroll = index;
        if (index >= Scroll + visible) Scroll = index - visible + 1;
        Scroll = Math.Clamp(Scroll, 0, Math.Max(0, Rows.Count - visible));
    }

    public int[] CellWidths(DialogRow row, int width)
    {
        int count = row?.Cells?.Length ?? 0;
        int[] widths = new int[count];
        for (int i = 0; i < count; i++)
        {
            float fraction = i < CellFractions.Length ? CellFractions[i] : (CellFractions.Length > 0 ? CellFractions[^1] : 0.25f);
            widths[i] = (int)(fraction * width);
        }
        return widths;
    }

    public bool Contains(int px, int py) => px >= X && px < X + Width && py >= Y && py < Y + Height;

    // The row (and cell, -1 = the label) under a point, from the last layout.
    public bool HitTest(int px, int py, out int row, out int cell)
    {
        row = -1; cell = -1;
        if (!Contains(px, py)) return false;
        int index = Scroll + (py - Y) / RowHeight;
        if (index < 0 || index >= Rows.Count || index >= Scroll + VisibleCount) return false;
        row = index;
        int[] widths = CellWidths(Rows[index], Width);
        int cx = X + Width;
        foreach (int w in widths) cx -= w;
        for (int i = 0; i < widths.Length; i++)
        {
            if (px >= cx && px < cx + widths[i]) { cell = i; break; }
            cx += widths[i];
        }
        return true;
    }

    public void Draw(Canvas canvas, IDialogStyle style, bool active, double time)
    {
        int visible = VisibleCount;
        bool blinkOn = ((int)(time * 8) & 1) == 0;
        for (int i = Scroll; i < Rows.Count && i < Scroll + visible; i++)
        {
            DialogRow row = Rows[i];
            int y = Y + (i - Scroll) * RowHeight;
            int[] widths = CellWidths(row, Width);
            bool focused = active && i == Focused;
            if (row.FlashUntil > time) focused = blinkOn;
            style.DrawRow(canvas, X, y, Width, RowHeight, row.Label, row.Cells, widths, focused, focused && i == Focused ? CellFor(row) : -1, row.Heading, row.Disabled);

            if (row.Painter != null && widths.Length > 0)
            {
                int cell = row.PainterCell < 0 || row.PainterCell >= widths.Length ? widths.Length - 1 : row.PainterCell;
                int cx = X + Width;
                foreach (int w in widths) cx -= w;
                for (int k = 0; k < cell; k++) cx += widths[k];
                row.Painter(canvas, style, cx, y, widths[cell], RowHeight);
            }
        }

        // Scroll hints at the right edge.
        int s = Math.Max(1, style.Scale);
        int glyphHeight = (style.Font?.CharacterHeight ?? 16) * s;
        if (Scroll > 0) style.DrawText(canvas, X + Width - 10 * s, Y, "^", true);
        if (Scroll + visible < Rows.Count) style.DrawText(canvas, X + Width - 10 * s, Y + Height - glyphHeight, "v", true);
    }
}
