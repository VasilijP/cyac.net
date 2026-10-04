namespace CYAC.Formats.Mac.Cockpit;

/// <summary>
/// One of the Mac edition's cockpit display classes: the window a graphics file's cockpit resources are laid out in,
/// and how it relates to the DOS 320×200 frame (`external:mac`).
/// </summary>
/// <remarks>
/// <para>
/// The Mac cockpit window is the DOS frame scaled by <see cref="Scale"/> plus <see cref="ExtraSkyRows"/> window rows
/// of extra sky on top: <c>x' = s·x</c>, <c>y' = H − s·(200 − y)</c> (<c>fwd</c>).  The panel PICT is bottom-aligned;
/// the canopy spans cover the rows above it.
/// </para>
/// <para>
/// The 13" file carries one class; the 12" file two — the 1000-series (512×360) and the Tiny
/// 1010-series (320×230, the DOS art at DOS scale).  A class is recognised from its panel's width
/// (<c>PICT 12000</c>: 640 or 512; <c>12010</c>: 320).
/// </para>
/// </remarks>
/// <param name="Name">The data tree's folder name: <c>13in</c>, <c>12in</c> or <c>tiny</c>.</param>
/// <param name="Label">How a person names it.</param>
/// <param name="Scale">DOS pixels to window pixels (2, 1.6, 1).</param>
/// <param name="WindowWidth">The cockpit window's width.</param>
/// <param name="WindowHeight">The cockpit window's height (H).</param>
/// <param name="IdOffset">What is added to the 1000/12000/20000 resource ids for this class (0, or 10 for Tiny).</param>
public sealed record MacDisplayClass(
    string Name, string Label, double Scale, int WindowWidth, int WindowHeight, int IdOffset)
{
    /// <summary>The DOS frame's width.</summary>
    public const int DosWidth = 320;

    /// <summary>The DOS frame's height.</summary>
    public const int DosHeight = 200;

    /// <summary>13" Color Graphics: 640×460, 2× the DOS frame.</summary>
    public static MacDisplayClass Thirteen { get; } = new("13in", "13\"", 2.0, 640, 460, 0);

    /// <summary>12" Color Graphics, 1000-series: 512×360, 1.6× the DOS frame.</summary>
    public static MacDisplayClass Twelve { get; } = new("12in", "12\"", 1.6, 512, 360, 0);

    /// <summary>12" Color Graphics, Tiny 1010-series: 320×230, the DOS frame itself.</summary>
    public static MacDisplayClass Tiny { get; } = new("tiny", "Tiny", 1.0, 320, 230, 10);

    /// <summary>Every class, largest first.</summary>
    public static IReadOnlyList<MacDisplayClass> All { get; } = [Thirteen, Twelve, Tiny];

    /// <summary>The window rows above the scaled DOS frame: <c>H − 200·s</c> (60 / 40 / 30).</summary>
    public int ExtraSkyRows => WindowHeight - (int)Math.Round(DosHeight * Scale);

    /// <summary>The scaled DOS frame's height (<c>200·s</c>: 400 / 320 / 200).</summary>
    public int FrameHeight => WindowHeight - ExtraSkyRows;

    /// <summary>The class a panel PICT of this width belongs to, or null.</summary>
    /// <param name="panelWidth">The width of <c>PICT 12000</c> (or <c>12010</c>).</param>
    public static MacDisplayClass? FromPanelWidth(int panelWidth) =>
        All.FirstOrDefault(c => c.WindowWidth == panelWidth);

    /// <summary>A class by its folder name, or null.</summary>
    /// <param name="name">The folder name.</param>
    public static MacDisplayClass? FromName(string name) =>
        All.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>A DOS column in window pixels (<c>s·x</c>, not truncated).</summary>
    /// <param name="x">The DOS column.</param>
    public double ToWindowX(double x) => Scale * x;

    /// <summary>A DOS row in window pixels (<c>H − s·(200 − y)</c>, not truncated).</summary>
    /// <param name="y">The DOS row.</param>
    public double ToWindowY(double y) => WindowHeight - (Scale * (DosHeight - y));

    /// <summary>A window column in DOS pixels (<c>x' / s</c>).</summary>
    /// <param name="x">The window column.</param>
    public double ToDosX(double x) => x / Scale;

    /// <summary>A window row in DOS pixels (<c>200 − (H − y') / s</c>).</summary>
    /// <param name="y">The window row.</param>
    public double ToDosY(double y) => DosHeight - ((WindowHeight - y) / Scale);
}
