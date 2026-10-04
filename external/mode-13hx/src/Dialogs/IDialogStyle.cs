using mode13hx.Model;
using mode13hx.Util;

namespace mode13hx.Dialogs;

// The LOOK of the engine dialogs; DialogBase and its subclasses own the behaviour and call these to draw. A game restyles
// the dialogs by passing its own implementation to the dialog constructor. Implementations draw only through the Canvas
// they are handed and must clip to the rectangle they are given.
//
// Row geometry (shared with DialogList's hit testing, so a style must keep it): the label occupies the row's left part,
// w - sum(cellWidths) pixels wide; cell i follows at x + labelWidth + cellWidths[0..i-1]. Insets inside those boxes are
// the style's business.
public interface IDialogStyle
{
    // Integer magnification (≥ 1) of every metric and of the text; the metrics below are already scaled. DialogBase uses
    // it for the line spacing it derives from the font; row painters use it for their insets.
    int Scale { get; }

    int RowHeight { get; }
    int Padding { get; }
    Font Font { get; }
    int ColumnGap { get; }

    // The dialog's frame; a title bar of RowHeight + Padding pixels at the top.
    void DrawPanel(Canvas c, int x, int y, int w, int h, string title);

    // One list row. focusedCell < 0 = no cell focus. heading rows are section captions (never focused).
    void DrawRow(Canvas c, int x, int y, int w, int h, string label, string[] cells, int[] cellWidths, bool focused, int focusedCell, bool heading, bool disabled);

    // Free text (footers, hints). May contain '\n'.
    void DrawText(Canvas c, int x, int y, string text, bool emphasised);

    // A live axis: value -1..1 (bipolar) or 0..1, the dead zone on |value|, whether the axis is inverted.
    void DrawAxisBar(Canvas c, int x, int y, int w, int h, float value, float deadZone, bool inverted, bool bipolar);

    // A live button: a box that fills while pressed, label (may be null) beside it.
    void DrawButtonBox(Canvas c, int x, int y, int size, bool pressed, string label);

    // The modal box ("press an input", text entry). message may contain '\n'.
    void DrawPrompt(Canvas c, int x, int y, int w, int h, string message);

    // The pointer the host drives (tip at x, y).
    void DrawPointer(Canvas c, int x, int y);
}
