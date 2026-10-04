using System.Text.Json.Serialization;

namespace CYAC.Port.Core.Data;

// The runtime's views of the tree's Mac-edition documents.
//
// The Mac cockpit is kept as TWO INDEXED LAYERS — the canopy (ckof spans + ckdt indices through the
// game palette `clut 256`) and the instrument panel (PICT 12000+i with its own embedded ColorTable) — and
// the loader composes them.  MacCockpitDocumentDto is the small document that names both; the tool
// writes it through this same type, so the two halves cannot disagree about its shape.  The canopy and
// colour-table views declare only what a loader reads; the tool's own DTOs carry the rest.

/// <summary>
/// <c>mac/cockpits/&lt;class&gt;/&lt;aircraft&gt;.json</c> — one Mac cockpit: its window, where the panel
/// sits, and the tree files of its two layers.
/// </summary>
/// <remarks>
/// Coordinates are window pixels of the Mac cockpit window: 640×460 for the 13" class, 512×360 for the
/// 12".  The port's fine raster is that window with its top <see cref="CropTop"/> rows (the 30 DOS rows
/// of extra sky) removed, so it lines up with the 320×200 design space at <see cref="Scale"/>.
/// A view document (role <c>view</c>): it is regenerated from the layer documents and never read back by
/// the transform's inverse.
/// </remarks>
public sealed class MacCockpitDocumentDto
{
    /// <summary>The document's format tag, <c>cyac.mac.cockpit/1</c>.</summary>
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    /// <summary>A sentence for a person reading the file.</summary>
    [JsonPropertyName("about")]
    public string? About { get; init; }

    /// <summary>The display class folder: <c>13in</c> or <c>12in</c>.</summary>
    [JsonPropertyName("class")]
    public string? Class { get; init; }

    /// <summary>How a person names the class (<c>13"</c>).</summary>
    [JsonPropertyName("label")]
    public string? Label { get; init; }

    /// <summary>The aircraft's port basename (<c>p51</c>).</summary>
    [JsonPropertyName("aircraft")]
    public string? Aircraft { get; init; }

    /// <summary>The aircraft's index 0..5 — the resource id offset (<c>PICT 12000 + i</c>).</summary>
    [JsonPropertyName("aircraftIndex")]
    public int AircraftIndex { get; init; }

    /// <summary>DOS pixels to window pixels: 2 (13") or 1.6 (12").</summary>
    [JsonPropertyName("scale")]
    public double Scale { get; init; }

    /// <summary>The Mac window, <c>[width, height]</c>.</summary>
    [JsonPropertyName("window")]
    public List<int>? Window { get; init; }

    /// <summary>The window rows above the scaled DOS frame the port crops (60 / 40).</summary>
    [JsonPropertyName("cropTop")]
    public int CropTop { get; init; }

    /// <summary>The fine raster the port composes, <c>[width, height]</c> = the window less <see cref="CropTop"/> rows.</summary>
    [JsonPropertyName("fine")]
    public List<int>? Fine { get; init; }

    /// <summary>The window row the panel's first row sits on (window height − panel height).</summary>
    [JsonPropertyName("panelTop")]
    public int PanelTop { get; init; }

    /// <summary>The panel's height in window rows.</summary>
    [JsonPropertyName("panelHeight")]
    public int PanelHeight { get; init; }

    /// <summary>The canopy layer's document (spans + palette binding).</summary>
    [JsonPropertyName("canopy")]
    public string? Canopy { get; init; }

    /// <summary>The canopy layer's indices: an 8-bit indexed PNG, window width × canopy rows.</summary>
    [JsonPropertyName("canopyPixels")]
    public string? CanopyPixels { get; init; }

    /// <summary>The palette the canopy indices mean: <c>mac/palettes/clut256.json</c>.</summary>
    [JsonPropertyName("palette")]
    public string? Palette { get; init; }

    /// <summary>The panel layer's document (the PICT's skeleton).</summary>
    [JsonPropertyName("panel")]
    public string? Panel { get; init; }

    /// <summary>The panel layer's indices: an 8-bit indexed PNG whose palette IS the panel's ColorTable.</summary>
    [JsonPropertyName("panelPixels")]
    public string? PanelPixels { get; init; }

    /// <summary>The live-instrument mask documents by region (<c>horizon</c>, <c>radar</c>, <c>rwr</c>, <c>compass</c>).</summary>
    [JsonPropertyName("masks")]
    public Dictionary<string, string>? Masks { get; init; }

    /// <summary>Where each layer came from (<c>external:mac</c> citations).</summary>
    [JsonPropertyName("citations")]
    public List<string>? Sources { get; init; }
}

/// <summary>Read view of <c>mac/&lt;class&gt;/canopy/&lt;aircraft&gt;.json</c>: the canopy layer's alpha.</summary>
public sealed class MacCanopyDocumentDto
{
    /// <summary>The document's format tag, <c>cyac.mac.canopy/1</c>.</summary>
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    /// <summary>The window width every row covers.</summary>
    [JsonPropertyName("width")]
    public int Width { get; init; }

    /// <summary>How many window rows the canopy covers (the rows above the panel).</summary>
    [JsonPropertyName("height")]
    public int Height { get; init; }

    /// <summary>The indices' PNG.</summary>
    [JsonPropertyName("pixels")]
    public string? Pixels { get; init; }

    /// <summary>The palette the indices mean.</summary>
    [JsonPropertyName("palette")]
    public string? Palette { get; init; }

    /// <summary>Per row, the opaque spans as <c>[x, length]</c> pairs.</summary>
    [JsonPropertyName("spans")]
    public List<List<List<int>>>? Spans { get; init; }
}

/// <summary>Read view of <c>mac/palettes/clut&lt;id&gt;.json</c>: a Mac ColorTable.</summary>
public sealed class MacColorTableDocumentDto
{
    /// <summary>The document's format tag, <c>cyac.mac.clut/1</c>.</summary>
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    /// <summary>Where the table came from.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; init; }

    /// <summary>Significant bits per component as stored: 16.</summary>
    [JsonPropertyName("componentBits")]
    public int ComponentBits { get; init; }

    /// <summary>How many colours the table holds.</summary>
    [JsonPropertyName("colorCount")]
    public int ColorCount { get; init; }

    /// <summary>The colours as stored <c>[r, g, b]</c> 16-bit triples, in table order.</summary>
    [JsonPropertyName("colors")]
    public List<List<int>>? Colors { get; init; }

    /// <summary>The 8-bit RGB a 16-bit component shows as on an 8-bit device: its high byte.</summary>
    /// <param name="component">A stored component.</param>
    public static byte ToEightBit(int component) => (byte)((component >> 8) & 0xFF);
}
