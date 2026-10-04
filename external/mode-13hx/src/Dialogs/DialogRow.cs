using mode13hx.Util;

namespace mode13hx.Dialogs;

// Draws a live indicator (axis bar, button box, ...) inside one cell of a row, over what the style drew.
public delegate void RowPainter(Canvas canvas, IDialogStyle style, int x, int y, int w, int h);

// One list row: a label, cells, a tag for the owner, and what the UI actions do on it. The callbacks get the focused cell
// (clamped to this row's cells; -1 when the row has none). OnLeft / OnRight return true when they handled the press; false
// lets the focus move to the neighbouring cell.
public sealed class DialogRow
{
    public string Label { get; set; } = "";
    public string[] Cells { get; set; } = [];
    public object Tag { get; set; }
    public bool Heading { get; set; }              // a section caption: drawn differently, never focused
    public bool Disabled { get; set; }             // drawn greyed; still focusable (the owner decides what its actions do)

    public Action<int> OnAccept { get; set; }
    public Action<int> OnDelete { get; set; }
    public Action<int> OnReset { get; set; }
    public Func<int, bool> OnLeft { get; set; }
    public Func<int, bool> OnRight { get; set; }

    public RowPainter Painter { get; set; }        // optional live indicator
    public int PainterCell { get; set; } = -1;     // the cell it draws in; -1 = the last cell

    public double FlashUntil { get; set; }         // dialog time (DialogBase.Time) until which the row blinks

    public bool Focusable => !Heading;
}
