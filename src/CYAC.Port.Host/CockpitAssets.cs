using CYAC.Port.Core.Data;
using CYAC.Port.Core.Model.Cockpit;
using CYAC.Port.Render;
using CYAC.Port.Render.Cockpit;

namespace CYAC.Port.Host;

/// <summary>
/// Loads one aircraft's cockpit out of the data tree: the panel picture, the compositor pack's alpha
/// channel, the region overlay masks, the dial slots and the game's own font.
/// </summary>
/// <remarks>
/// <para>
/// Everything comes from documents (the data-tree rule): <c>images/&lt;suffix&gt;v.json</c> +
/// <c>.png</c> for the picture, <c>cockpits/&lt;suffix&gt;_vga.json</c> for the spans,
/// <c>images/masks/&lt;suffix&gt;_&lt;region&gt;.json</c> for the overlays,
/// <c>exe/tables/cockpit_layout.json</c> for the geometry, <c>dialinit.json</c> for the dials.
/// Nothing here opens <c>exe/image.l1.bin</c>.
/// </para>
/// <para>
/// VGA only.  <c>g_cfg_sub_mode [0x015E]</c> ships as 6 and the port is 320×200-only; the
/// CGA/EGA/Tandy packs are carried in the tree but never read.
/// </para>
/// </remarks>
public static class CockpitAssets
{
    /// <summary>The video-mode tag the port reads packs for.</summary>
    public const string VideoMode = "vga";

    /// <summary>The font the cockpit's text instruments are drawn with.</summary>
    /// <remarks>
    /// The smallest of the three the game ships, and the one whose 6-scanline cell fits the region
    /// rectangles the tables give (region 6's is 36×6).
    /// </remarks>
    public const string FontName = "4x6";

    /// <summary>The font the in-flight ESC menu bar is drawn with.</summary>
    /// <remarks>
    /// <b>Measured, not guessed.</b>  <c>1b.lib/propbold.fnt</c> is the only one of the three
    /// shipped fonts whose metrics reproduce the six title boxes and the six popup widths of
    /// a captured frame of the original exactly (8 + width + 8 per title; 24 + widest row
    /// per popup), and its codepoints 0x14/0x15/0x16 are the right-arrow, the 8-pixel blank gutter
    /// and the check mark the item records' marker byte selects.  The cockpit's own instruments use
    /// <see cref="FontName"/>, which is a different, smaller font.
    /// </remarks>
    public const string MenuFontName = "propbold";

    /// <summary>Loads one aircraft's cockpit art.</summary>
    /// <param name="tree">The data tree.</param>
    /// <param name="basename">The aircraft's port basename, e.g. <c>"p51"</c>.</param>
    /// <param name="palette">The game's 256-colour VGA palette, already widened to 8 bits.</param>
    /// <returns>The art, or null when the tree does not carry this aircraft's cockpit.</returns>
    public static CockpitArt? Load(DataTree tree, string basename, IReadOnlyList<Rgb24> palette)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(basename);
        ArgumentNullException.ThrowIfNull(palette);

        try
        {
            CockpitLayout layout = CockpitLayout.Load(tree);
            DialLayout dials = DialLayout.Load(tree);
            int index = layout.IndexOf(basename);
            string suffix = layout.Viewports[index].AssetSuffix;

            IndexedImage picture = tree.ImagePixels($"images/{suffix}v.json");
            if (picture.Width != CockpitArt.Width || picture.Height != CockpitArt.Height)
            {
                throw new InvalidDataException(
                    $"images/{suffix}v.png is {picture.Width}x{picture.Height}, expected "
                        + $"{CockpitArt.Width}x{CockpitArt.Height}");
            }

            CockpitPackDocumentDto pack = tree.CockpitPack(suffix, VideoMode);
            List<IReadOnlyList<int>> spans = new List<IReadOnlyList<int>>(pack.Runs?.Count ?? 0);
            foreach (List<int> run in pack.Runs ?? [])
            {
                spans.Add(run);
            }

            Dictionary<string, CockpitMask> masks = new Dictionary<string, CockpitMask>(StringComparer.Ordinal);
            foreach (CockpitRegionLayout region in layout.Regions)
            {
                if (region.MaskSuffix is not { } maskSuffix)
                {
                    continue;
                }

                string path = $"images/masks/{suffix}_{maskSuffix}.json";
                if (!tree.Info.Has(path))
                {
                    continue;
                }

                IndexedImage pixels = tree.ImagePixels(path);
                bool[] opaque = new bool[pixels.Width * pixels.Height];
                for (int i = 0; i < opaque.Length; i++)
                {
                    opaque[i] = pixels.Indices[i] != 0;
                }

                masks[maskSuffix] = new CockpitMask(pixels.Width, pixels.Height, opaque);
            }

            // miscv.pic is the shared instrument-sprite sheet the binary-state
            // regions blit their lamps out of (CockpitArt.MiscAt).
            IndexedImage misc = tree.ImagePixels("images/miscv.json");

            // The ONE run-time patch cockpit_layout_load_per_aircraft makes to the shipped
            // records: slot 6's param1 is the aircraft's fuel capacity, scaled
            // (image@0x01EE8..0x01F12).  Without it the gauge's range is 0..0 and the needle is
            // pinned at its offset — see FuelGauge.
            DialSlot[] slots = dials.For(index).ToArray();
            slots[FuelGauge.Slot] = FuelGauge.Patch(
                in slots[FuelGauge.Slot], index, tree.Aircraft[basename].InitialFuelUnits);

            return CockpitArt.Create(
                basename, layout, [.. picture.Indices], spans, masks, slots, palette,
                [.. misc.Indices], misc.Width, misc.Height, tree.InFlightStrings);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine(
                $"cockpit art for '{basename}' not available ({error.Message}); flying without it.");
            return null;
        }
    }

    /// <summary>The 1993 Macintosh port's 13" cockpit redraw, 640×460 (the setting's word).</summary>
    public const string Mac13Edition = "mac-13";

    /// <summary>The Macintosh port's 12" cockpit redraw, 512×360 (on the Mac CD only).</summary>
    public const string Mac12Edition = "mac-12";

    /// <summary>The cockpit-art editions the setting cycles through, in its own order.</summary>
    public static IReadOnlyList<string> Editions { get; } = [CockpitArt.DosEdition, Mac13Edition, Mac12Edition];

    /// <summary>The tree's Mac display class an edition word reads, or null for the DOS art.</summary>
    /// <param name="edition">An edition word.</param>
    public static string? MacClassOf(string edition) => edition switch
    {
        Mac13Edition => "13in",
        Mac12Edition => "12in",
        _ => null,
    };

    /// <summary>
    /// Which editions of one aircraft's cockpit the tree carries: always
    /// <see cref="CockpitArt.DosEdition"/>, then each Mac class whose cockpit document is present
    /// (the Mac edition is optional input).
    /// </summary>
    /// <param name="tree">The data tree.</param>
    /// <param name="basename">The aircraft's port basename.</param>
    public static IReadOnlyList<string> AvailableEditions(DataTree tree, string basename)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(basename);
        List<string> editions = [CockpitArt.DosEdition];
        foreach (string edition in Editions)
        {
            if (MacClassOf(edition) is { } @class && tree.HasMacCockpit(@class, basename))
            {
                editions.Add(edition);
            }
        }

        return editions;
    }

    /// <summary>
    /// Loads one aircraft's cockpit art in one edition: the DOS art for <c>"dos"</c>, the DOS art plus
    /// the Mac cockpit's composed fine layer for <c>"mac-13"</c> / <c>"mac-12"</c>.
    /// </summary>
    /// <param name="tree">The data tree.</param>
    /// <param name="basename">The aircraft's port basename.</param>
    /// <param name="palette">The game's 256-colour VGA palette, already widened to 8 bits.</param>
    /// <param name="edition">The edition word.</param>
    /// <param name="log">Where the one fallback line goes (default: the console).</param>
    /// <returns>
    /// The art, whose <see cref="CockpitArt.Edition"/> says what it is: a Mac edition the tree does
    /// not carry, or carries inconsistently, comes back as the DOS art after one console line.  Null
    /// when the aircraft has no DOS cockpit at all.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The fine raster is the Mac window less its top <c>cropTop</c> rows (the 30 DOS rows of extra
    /// sky), so it lies over the 320×200 design space at the document's scale.  Fine row <c>r</c> is
    /// window row <c>w = r + cropTop</c>: above <c>panelTop</c> it is the canopy layer's row <c>w</c>,
    /// opaque where the canopy document's spans cover the column, its colour the index through
    /// <c>clut 256</c> (the game palette, <c>mac/palettes/clut256.json</c>); from <c>panelTop</c> down
    /// it is the panel layer's row <c>w − panelTop</c>, fully opaque, its colour the index through the
    /// panel's own ColorTable (the PNG's palette, written from the PICT's embedded table).
    /// </para>
    /// <para>
    /// Everything that is not the panel's pixels stays DOS: the palette the HUD and the scopes use,
    /// the masks, the sprite sheet the lamps come from, the region rectangles and the viewport.  The
    /// 13" panel's white instrument holes sit on the DOS region rectangles scaled by exactly 2, so the
    /// live faces drawn at design coordinates cover them.
    /// </para>
    /// <para>
    /// The dial slots are DOS except where the redrawn faces moved: every used record of the class's
    /// <c>mac/&lt;class&gt;/dials.json</c> table for this aircraft gives its slot a sub-pixel
    /// <see cref="DialSlot.PivotFine"/> and the clip rectangle of its Mac box (see <c>MacDials</c>).
    /// Without the table the needles keep the DOS pivots, with one line on <paramref name="log"/>.
    /// </para>
    /// </remarks>
    public static CockpitArt? LoadEdition(
        DataTree tree, string basename, IReadOnlyList<Rgb24> palette, string edition, TextWriter? log = null)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(basename);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(edition);

        CockpitArt? dos = Load(tree, basename, palette);
        if (dos is null || string.Equals(edition, CockpitArt.DosEdition, StringComparison.Ordinal))
        {
            return dos;
        }

        if (MacClassOf(edition) is not { } @class)
        {
            (log ?? Console.Out).WriteLine(
                $"cockpit art '{edition}' is not an edition (dos|{Mac13Edition}|{Mac12Edition}); "
                    + "the DOS art stays.");
            return dos;
        }

        if (!tree.HasMacCockpit(@class, basename))
        {
            (log ?? Console.Out).WriteLine(
                $"cockpit art {edition}: not installed (the tree has no mac/cockpits/{@class}/{basename}.json "
                    + "- locate the Mac edition's graphics files and rebuild); the DOS art stays.");
            return dos;
        }

        try
        {
            (int width, int height, Rgb24[] colors, bool[] opaque) = ComposeMac(tree, @class, basename, dos);
            IReadOnlyList<DialSlot>? dials = MacDials(tree, @class, basename, edition, dos, log ?? Console.Out);
            return dos.WithFineLayer(edition, width, height, colors, opaque, dials);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException
            or DataTreeNotFoundException or System.Text.Json.JsonException)
        {
            (log ?? Console.Out).WriteLine($"cockpit art {edition} for '{basename}' not usable ({error.Message}); the DOS art stays.");
            return dos;
        }
    }

    /// <summary>Where a class's <c>dial</c> tables sit in the tree.</summary>
    /// <param name="class">The display class folder, <c>13in</c> or <c>12in</c>.</param>
    public static string MacDialsPath(string @class) => $"mac/{@class}/dials.json";

    /// <summary>
    /// The aircraft's dial slots for a Mac edition: the DOS slots, with every used record of the
    /// class's <c>dial</c> table re-centring its slot.
    /// </summary>
    /// <param name="tree">The data tree.</param>
    /// <param name="class">The display class folder.</param>
    /// <param name="basename">The aircraft's port basename.</param>
    /// <param name="edition">The edition word, for the log line.</param>
    /// <param name="dos">The DOS art, whose slots (fuel patch included) are the starting point.</param>
    /// <param name="log">Where the one fallback line goes.</param>
    /// <returns>The slots, or null (with one line) when the tree has no usable table for the aircraft.</returns>
    /// <remarks>
    /// <para>
    /// The Mac window is the DOS frame scaled by <c>s</c> under <c>cropTop</c> rows of extra sky, so a
    /// window point maps back as <c>x = x'/s</c>, <c>y = 200 − (H − y')/s</c> ((s, H) = (2, 460) / (1.6,
    /// 360)).  The centre becomes <see cref="DialSlot.PivotFine"/> with its fraction kept (the 12" class
    /// lands on eighths of a design pixel, one window pixel being 0.625, e.g. 147.125); the box becomes
    /// the needle's clip rectangle, rounded outward to whole design pixels so the needle of a face that
    /// moved down is not cut at the DOS rectangle's bottom edge, and united with the DOS rectangle
    /// shifted by the pivot's own move, so the DOS-length needle keeps every pixel DOS drew.
    /// </para>
    /// <para>
    /// On the 13" class 37 of the 56 used centres are exactly 2 × DOS and the rest move by ½ or 1
    /// design pixel (MiG-21, FW-190, MiG-15, F-4); the P-51's and the F-86's are all exact.  On the
    /// 12" class only 2 of 56 are exact, and the FW-190's, the F-4's and the MiG-21's faces sit up to
    /// 2⅞, 1⅞ and 3¼ design rows below the DOS pivots.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<DialSlot>? MacDials(
        DataTree tree, string @class, string basename, string edition, CockpitArt dos, TextWriter log)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(@class);
        ArgumentNullException.ThrowIfNull(basename);
        ArgumentNullException.ThrowIfNull(edition);
        ArgumentNullException.ThrowIfNull(dos);
        ArgumentNullException.ThrowIfNull(log);

        string path = MacDialsPath(@class);
        try
        {
            if (!tree.Info.Has(path))
            {
                throw new InvalidDataException($"the tree has no {path}");
            }

            MacCockpitDocumentDto cockpit = tree.MacCockpit(@class, basename);
            double scale = cockpit.Scale;
            if (cockpit.Window is not [_, int windowHeight] || scale <= 0.0)
            {
                throw new InvalidDataException($"mac/cockpits/{@class}/{basename}.json has no window or scale");
            }

            using FileStream stream = File.OpenRead(tree.Resolve(path));
            using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(stream);
            System.Text.Json.JsonElement? table = null;
            foreach (System.Text.Json.JsonElement candidate in document.RootElement.GetProperty("tables").EnumerateArray())
            {
                if (candidate.TryGetProperty("aircraft", out System.Text.Json.JsonElement aircraft)
                    && string.Equals(aircraft.GetString(), basename, StringComparison.Ordinal))
                {
                    table = candidate;
                    break;
                }
            }

            if (table is not { } found)
            {
                throw new InvalidDataException($"{path} has no table for '{basename}'");
            }

            double ToDesignX(double windowX) => windowX / scale;
            double ToDesignY(double windowY) => CockpitArt.Height - ((windowHeight - windowY) / scale);

            DialSlot[] slots = [.. dos.Dials];
            foreach (System.Text.Json.JsonElement record in found.GetProperty("records").EnumerateArray())
            {
                int slot = record.GetProperty("slot").GetInt32();
                if (record.GetProperty("used").GetInt32() != 1 || slot < 0 || slot >= slots.Length)
                {
                    continue;
                }

                double[] center = [.. record.GetProperty("center").EnumerateArray().Select(v => v.GetDouble())];
                double[] box = [.. record.GetProperty("box").EnumerateArray().Select(v => v.GetDouble())];
                if (center.Length != 2 || box.Length != 4)
                {
                    throw new InvalidDataException($"{path}: {basename} slot {slot} has a malformed centre or box");
                }

                (double pivotX, double pivotY) = (ToDesignX(center[0]), ToDesignY(center[1]));
                int left = FloorDesign(ToDesignX(box[0]));
                int top = FloorDesign(ToDesignY(box[1]));
                int right = CeilingDesign(ToDesignX(box[0] + box[2]));
                int bottom = CeilingDesign(ToDesignY(box[1] + box[3]));

                // The clip also holds the DOS rectangle carried along with the pivot, so the DOS-length
                // needle (the Mac `radius` is not used) is never cut where DOS drew it: the 12" FW-190's
                // fuel face ends at row 195 with its pivot 2⅜ rows lower than DOS, and the Mac box alone
                // would cut the needle's tip by ⅞ of a design pixel.
                PanelRect dosRect = slots[slot].Rect;
                double shiftX = pivotX - slots[slot].Pivot.X;
                double shiftY = pivotY - slots[slot].Pivot.Y;
                if (dosRect.IsPresent)
                {
                    left = Math.Min(left, FloorDesign(dosRect.X + shiftX));
                    top = Math.Min(top, FloorDesign(dosRect.Y + shiftY));
                    right = Math.Max(right, CeilingDesign(dosRect.Right + shiftX));
                    bottom = Math.Max(bottom, CeilingDesign(dosRect.Bottom + shiftY));
                }

                slots[slot] = slots[slot] with
                {
                    PivotFine = (pivotX, pivotY),
                    Rect = new PanelRect(left, top, right - left, bottom - top),
                };
            }

            return slots;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or KeyNotFoundException
            or InvalidOperationException or FormatException or DataTreeNotFoundException
            or System.Text.Json.JsonException)
        {
            log.WriteLine(
                $"cockpit art {edition} for '{basename}': no usable dial table ({error.Message}); "
                    + "the needles keep the DOS pivots.");
            return null;
        }
    }

    // Whole design pixels around a mapped Mac coordinate, forgiving the binary noise of a /1.6.
    private static int FloorDesign(double value) => (int)Math.Floor(value + 1e-9);

    private static int CeilingDesign(double value) => (int)Math.Ceiling(value - 1e-9);

    // Composes the fine true-colour raster out of the tree's two indexed layers.  Every consistency
    // the composition relies on is checked, and any failure throws InvalidDataException for
    // LoadEdition to turn into the DOS fallback.
    private static (int Width, int Height, Rgb24[] Colors, bool[] Opaque) ComposeMac(
        DataTree tree, string @class, string basename, CockpitArt dos)
    {
        MacCockpitDocumentDto document = tree.MacCockpit(@class, basename);
        string where = $"{DataTree.MacCockpitFolder}/{@class}/{basename}.json";
        if (document.Window is not [int windowWidth, int windowHeight])
        {
            throw new InvalidDataException($"{where} has no [width, height] window");
        }

        int cropTop = document.CropTop;
        int panelTop = document.PanelTop;
        int width = windowWidth;
        int height = windowHeight - cropTop;
        if (document.Fine is [int fineWidth, int fineHeight] && (fineWidth != width || fineHeight != height))
        {
            throw new InvalidDataException(
                $"{where}: fine {fineWidth}x{fineHeight} is not the window {windowWidth}x{windowHeight} "
                    + $"less {cropTop} rows");
        }

        double scale = document.Scale;
        if (Math.Abs((scale * CockpitArt.Width) - width) > 1e-6 || Math.Abs((scale * CockpitArt.Height) - height) > 1e-6)
        {
            throw new InvalidDataException(
                $"{where}: a {width}x{height} fine raster is not {CockpitArt.Width}x{CockpitArt.Height} x {scale}");
        }

        // The panel's first row is the scaled DOS panel strip's (13" P-51: 330 − 60 = 270 = 2 × 135),
        // exactly on all six 13" panels.  The 12" class re-snapped its art: the FW-190's and the
        // MiG-21's 12" panels start 3.2 and 2.2 fine rows below 1.6 × the DOS viewport (216 vs 212.8,
        // 215 vs 212.8), with the Mac canopy covering the rows between.  The tolerance is two DOS rows
        // at the fine scale.
        double expectedPanelRow = scale * dos.Viewport.Height;
        if (cropTop < 0 || panelTop < cropTop
            || Math.Abs((panelTop - cropTop) - expectedPanelRow) > (PanelRowToleranceDesignRows * scale) + 1e-6)
        {
            throw new InvalidDataException(
                $"{where}: the panel starts on fine row {panelTop - cropTop}, the DOS viewport "
                    + $"({dos.Viewport.Height} rows) puts it on {expectedPanelRow:0.#}");
        }

        string canopyPath = document.Canopy ?? throw new InvalidDataException($"{where} names no canopy document");
        MacCanopyDocumentDto canopy = tree.MacCanopy(canopyPath);
        string canopyPixelsPath = document.CanopyPixels ?? canopy.Pixels
            ?? throw new InvalidDataException($"{where} names no canopy pixels");
        IndexedImage canopyPixels = IndexedPng.Load(tree.Resolve(canopyPixelsPath));
        string panelPixelsPath = document.PanelPixels
            ?? throw new InvalidDataException($"{where} names no panel pixels");
        IndexedImage panel = IndexedPng.Load(tree.Resolve(panelPixelsPath));
        string palettePath = document.Palette ?? canopy.Palette
            ?? throw new InvalidDataException($"{where} names no canopy palette");
        Rgb24[] gamePalette = MacPalette(tree.MacColorTable(palettePath), palettePath);
        Rgb24[] panelPalette = PngPalette(panel, panelPixelsPath);

        if (canopyPixels.Width != width || canopyPixels.Height < panelTop || canopy.Width != width)
        {
            throw new InvalidDataException(
                $"{canopyPixelsPath} is {canopyPixels.Width}x{canopyPixels.Height}; the canopy must be "
                    + $"{width} wide and reach window row {panelTop}");
        }

        List<List<List<int>>> spans = canopy.Spans
            ?? throw new InvalidDataException($"{canopyPath} has no spans");
        if (spans.Count < panelTop)
        {
            throw new InvalidDataException($"{canopyPath} has {spans.Count} span rows, the panel starts on {panelTop}");
        }

        if (panel.Width != width || panelTop + panel.Height != windowHeight)
        {
            throw new InvalidDataException(
                $"{panelPixelsPath} is {panel.Width}x{panel.Height}; the panel must be {width} wide and "
                    + $"fill window rows [{panelTop}, {windowHeight})");
        }

        Rgb24[] colors = new Rgb24[width * height];
        bool[] opaque = new bool[width * height];
        for (int r = 0; r < height; r++)
        {
            int w = r + cropTop;
            int row = r * width;
            if (w < panelTop)
            {
                foreach (List<int> run in spans[w])
                {
                    if (run is not [int start, int length] || start < 0 || length < 0 || start + length > width)
                    {
                        throw new InvalidDataException($"{canopyPath}: row {w} has a span outside [0, {width})");
                    }

                    for (int x = start; x < start + length; x++)
                    {
                        colors[row + x] = gamePalette[canopyPixels[x, w]];
                        opaque[row + x] = true;
                    }
                }

                continue;
            }

            int panelRow = w - panelTop;
            for (int x = 0; x < width; x++)
            {
                byte index = panel[x, panelRow];
                if (index >= panelPalette.Length)
                {
                    throw new InvalidDataException($"{panelPixelsPath}: index {index} is past its {panelPalette.Length}-entry palette");
                }

                colors[row + x] = panelPalette[index];
                opaque[row + x] = true;
            }
        }

        FillInstrumentHoles(dos, scale, width, height, colors, opaque);
        return (width, height, colors, opaque);
    }

    // How far (in DOS rows) the Mac panel's first row may sit from the scaled DOS viewport's bottom:
    // 0 on every 13" panel, up to 2 on the 12" ones (the FW-190: 3.2 fine rows = 2 DOS rows).
    private const double PanelRowToleranceDesignRows = 2.0;

    /// <summary>
    /// The live-instrument regions whose white holes the Mac port filled with its own live drawing:
    /// the artificial horizon (0), the radar monitor (1), the RWR (2) and the compass (7).
    /// </summary>
    private static readonly int[] LiveInstrumentRegions = [0, 1, 2, 7];

    private static readonly Rgb24 HoleWhite = new(255, 255, 255);

    // How far past a scaled region rectangle a hole may reach, in fine pixels: the 12" class
    // re-snapped its masks to 8-pixel alignment instead of scaling them by 1.6, and its holes
    // overhang the scaled DOS rectangles (the MiG-21's 12" horizon and radar holes reach 3 fine rows
    // past the rounded-out rectangle).  A flat margin around the rectangle would also whitewash the
    // bezels' one-pixel highlights and the F-4's RWR tick marks, so the fill is the hole's own
    // connected component, bounded by this reach.
    private const int HoleReach = 4;

    // The smallest white component that is a HOLE rather than a highlight or a tick: every live
    // instrument's hole is ≥ 440 fine pixels (12" FW-190 compass); the white art the rectangles
    // also hold is ≤ 16.
    private const int MinHolePixels = 32;

    // The Mac panels leave every live instrument as a white hole the Macintosh port drew into.  The
    // port draws its instruments at the DOS region rectangles, which the holes sit on, but it does not
    // always paint the whole hole: the P-51's and the FW-190's compass window is a hole on the Mac
    // while the port (like the DOS art, image@0x0DFF1) draws only the course marks and a baseline
    // there, and a few hole pixels at the rim of the horizon, radar and RWR lie under the DOS masks'
    // set bits, where the bezel returns from the art.  So each hole (a 4-connected component of
    // pure-white opaque fine pixels, seeded inside one of those rectangles, grown no further than
    // HoleReach fine pixels past it, and at least MinHolePixels large) takes the DOS picture's colour
    // at each pixel's design pixel and never reads as a hole.  White art that is not part of a hole
    // (a bezel highlight, a tick) stays.
    internal static void FillInstrumentHoles(
        CockpitArt dos, double scale, int width, int height, Rgb24[] colors, bool[] opaque)
    {
        bool[] visited = new bool[width * height];
        List<int> component = new List<int>(4096);
        Stack<int> pending = new Stack<int>();
        foreach (int regionIndex in LiveInstrumentRegions)
        {
            if (regionIndex >= dos.Layout.Regions.Count)
            {
                continue;
            }

            PanelRect rect = dos.Layout.Regions[regionIndex].RectFor(dos.AircraftIndex);
            if (!rect.IsPresent)
            {
                continue;
            }

            int x0 = Math.Max(0, (int)Math.Floor(rect.X * scale));
            int x1 = Math.Min(width, (int)Math.Ceiling((rect.X + rect.Width) * scale));
            int y0 = Math.Max(0, (int)Math.Floor(rect.Y * scale));
            int y1 = Math.Min(height, (int)Math.Ceiling((rect.Y + rect.Height) * scale));
            int reachX0 = Math.Max(0, x0 - HoleReach);
            int reachX1 = Math.Min(width, x1 + HoleReach);
            int reachY0 = Math.Max(0, y0 - HoleReach);
            int reachY1 = Math.Min(height, y1 + HoleReach);
            for (int fy = y0; fy < y1; fy++)
            {
                for (int fx = x0; fx < x1; fx++)
                {
                    int seed = (fy * width) + fx;
                    if (visited[seed] || !opaque[seed] || colors[seed] != HoleWhite)
                    {
                        continue;
                    }

                    component.Clear();
                    visited[seed] = true;
                    pending.Push(seed);
                    while (pending.Count > 0)
                    {
                        int at = pending.Pop();
                        component.Add(at);
                        int ax = at % width;
                        int ay = at / width;
                        Visit(ax - 1, ay);
                        Visit(ax + 1, ay);
                        Visit(ax, ay - 1);
                        Visit(ax, ay + 1);
                    }

                    if (component.Count < MinHolePixels)
                    {
                        continue;
                    }

                    foreach (int at in component)
                    {
                        int dx = (int)Math.Floor(((at % width) + 0.5) / scale);
                        int dy = (int)Math.Floor(((at / width) + 0.5) / scale);
                        colors[at] = dos.ColorAt(dos.IndexAt(dx, dy));
                    }
                }
            }

            void Visit(int vx, int vy)
            {
                if (vx < reachX0 || vx >= reachX1 || vy < reachY0 || vy >= reachY1)
                {
                    return;
                }

                int at = (vy * width) + vx;
                if (!visited[at] && opaque[at] && colors[at] == HoleWhite)
                {
                    visited[at] = true;
                    pending.Push(at);
                }
            }
        }
    }

    // A Mac ColorTable document as 8-bit colours.  clut 256's entries are in index order (flags 0,
    // values = index), so colours[i] is index i.
    private static Rgb24[] MacPalette(MacColorTableDocumentDto table, string path)
    {
        List<List<int>> entries = table.Colors ?? throw new InvalidDataException($"{path} has no colours");
        if (entries.Count != 256)
        {
            throw new InvalidDataException($"{path} has {entries.Count} colours, the canopy indices need 256");
        }

        Rgb24[] colors = new Rgb24[entries.Count];
        for (int i = 0; i < colors.Length; i++)
        {
            if (entries[i] is not [int r, int g, int b])
            {
                throw new InvalidDataException($"{path}: colour {i} is not [r, g, b]");
            }

            colors[i] = new Rgb24(
                MacColorTableDocumentDto.ToEightBit(r),
                MacColorTableDocumentDto.ToEightBit(g),
                MacColorTableDocumentDto.ToEightBit(b));
        }

        return colors;
    }

    // The panel's own ColorTable, as the transform wrote it into the indexed PNG's palette.
    private static Rgb24[] PngPalette(IndexedImage image, string path)
    {
        if (image.PaletteEntries == 0)
        {
            throw new InvalidDataException($"{path} carries no palette");
        }

        Rgb24[] colors = new Rgb24[image.PaletteEntries];
        for (int i = 0; i < colors.Length; i++)
        {
            colors[i] = new Rgb24(image.Palette[3 * i], image.Palette[(3 * i) + 1], image.Palette[(3 * i) + 2]);
        }

        return colors;
    }

    /// <summary>
    /// Loads the canopy hit decal: <c>bullet.pic</c> masked through <c>bulletm.msk</c>.
    /// </summary>
    /// <param name="tree">The data tree.</param>
    /// <returns>The decal, or null when the tree does not carry it.</returns>
    /// <remarks>
    /// <c>image@0x0CD03..0x0CD22</c> loads exactly these two assets, named at DGROUP
    /// <c>[0x31AE] = "bullet.pic"</c> and <c>[0x31B9] = "bulletm.msk"</c>, into the descriptor
    /// <c>[0x31C6]</c> that <c>hud_damage_indicator_ring_draw</c> blits from at 0x30 × 0x26.
    /// </remarks>
    public static HudDecal? LoadHitDecal(DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        try
        {
            IndexedImage pixels = tree.ImagePixels("images/bullet.json");
            IndexedImage mask = tree.ImagePixels("images/masks/bulletm.json");
            if (mask.Width != pixels.Width || mask.Height != pixels.Height)
            {
                throw new InvalidDataException(
                    $"bulletm.msk is {mask.Width}x{mask.Height} but bullet.pic is "
                        + $"{pixels.Width}x{pixels.Height}");
            }

            bool[] opaque = new bool[mask.Indices.Length];
            for (int i = 0; i < opaque.Length; i++)
            {
                opaque[i] = mask.Indices[i] != 0;
            }

            return new HudDecal(pixels.Width, pixels.Height, [.. pixels.Indices], opaque);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine(
                $"the canopy hit decal is not available ({error.Message}); flying without it.");
            return null;
        }
    }

    /// <summary>Loads the game's own bitmap font.</summary>
    /// <param name="tree">The data tree.</param>
    /// <param name="name">Its file stem.</param>
    /// <returns>The font, or null when the tree does not carry it.</returns>
    public static CockpitFont? LoadFont(DataTree tree, string name = FontName)
    {
        ArgumentNullException.ThrowIfNull(tree);
        try
        {
            FontDocumentDto document = tree.Font(name);
            string strip = document.Strip
                ?? throw new InvalidDataException($"images/fonts/{name}.json names no strip");

            // The font document names its image "strip", not "pixels", so it is loaded directly
            // rather than through DataTree.ImagePixels.
            IndexedImage pixels = IndexedPng.Load(tree.Resolve(strip));

            return CockpitFont.Create(
                pixels.Width,
                pixels.Height,
                [.. pixels.Indices],
                document.ColumnOffsets
                    ?? throw new InvalidDataException(
                        $"images/fonts/{name}.json has no column table"));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine(
                $"font '{name}' not available ({error.Message}); the cockpit's text instruments "
                    + "will be blank.");
            return null;
        }
    }
}
