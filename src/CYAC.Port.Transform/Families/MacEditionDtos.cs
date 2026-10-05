using System.Text.Json;
using System.Text.Json.Serialization;

namespace CYAC.Port.Transform.Families;

// Wire formats of the mac-edition family's data documents. Each one, with the PNG it names, rebuilds the
// resource BODIES it came from byte for byte; the fork container itself is not rebuilt (the CD and .sit
// builds of one file differ in fork residue while being resource-identical).  Integers that are bit
// fields or handles stay integers; hex strings are bytes carried as stored (opcode data, regions,
// residue rows).

/// <summary>Wire format of <c>mac/&lt;fork&gt;/_fork.json</c>: every resource of one claimed fork, in map order.</summary>
internal sealed class MacForkIndexDto
{
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("about")]
    public string? About { get; init; }

    /// <summary>The Mac file the fork belongs to (<c>13" Color Graphics</c>).</summary>
    [JsonPropertyName("file")]
    public string? File { get; init; }

    /// <summary>The fork's role: <c>graphics13</c>, <c>graphics12</c> or <c>palette</c>.</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    /// <summary>The display class folder of a graphics fork.</summary>
    [JsonPropertyName("class")]
    public string? Class { get; init; }

    [JsonPropertyName("forkSha256")]
    public string? ForkSha256 { get; init; }

    [JsonPropertyName("resourceDigest")]
    public string? ResourceDigest { get; init; }

    [JsonPropertyName("entries")]
    public List<MacResourceRecordDto>? Resources { get; init; }
}

/// <summary>One resource of a fork index: its map entry and where its body lives in the tree.</summary>
internal sealed class MacResourceRecordDto
{
    /// <summary>The four-character type, trailing spaces kept (<c>"box "</c>).</summary>
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("attributes")]
    public int Attributes { get; init; }

    [JsonPropertyName("length")]
    public int Length { get; init; }

    /// <summary>Which codec rebuilds the body: <c>pict</c>, <c>ckof</c>, <c>ckdt</c>, <c>dial</c>, <c>box</c>, <c>clut</c> or <c>raw</c>.</summary>
    [JsonPropertyName("codec")]
    public string? Codec { get; init; }

    /// <summary>The tree files the codec reads (the document first).</summary>
    [JsonPropertyName("outputs")]
    public List<string>? Outputs { get; init; }
}

/// <summary>Wire format of a Mac PICT document (<c>…/panels|masks|pict/&lt;name&gt;.json</c>).</summary>
internal sealed class MacPictDto
{
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("about")]
    public string? About { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }

    [JsonPropertyName("version")]
    public int Version { get; init; }

    /// <summary>picSize as stored (the low 16 bits of the body length — unreliable past 64 KB).</summary>
    [JsonPropertyName("picSize")]
    public int PicSize { get; init; }

    /// <summary>picFrame <c>[top, left, bottom, right]</c>.</summary>
    [JsonPropertyName("frame")]
    [JsonConverter(typeof(InlineIntsConverter))]
    public int[]? Frame { get; init; }

    /// <summary>The PNGs holding the bitmaps' pixel indices.</summary>
    [JsonPropertyName("images")]
    public List<string>? Images { get; init; }

    /// <summary>Every opcode after the version opcode, OpEndPic included.</summary>
    [JsonPropertyName("ops")]
    public List<MacPictOpDto>? Ops { get; init; }

    [JsonPropertyName("bitmaps")]
    public List<MacPictBitmapDto>? Bitmaps { get; init; }

    /// <summary>Bytes after OpEndPic, when there are any.</summary>
    [JsonPropertyName("trailing")]
    public string? Trailing { get; init; }
}

/// <summary>One opcode of a Mac PICT document.</summary>
internal sealed class MacPictOpDto
{
    /// <summary>The opcode, hex (<c>0x0C00</c>, <c>0xA0</c>).</summary>
    [JsonPropertyName("op")]
    public string? Op { get; init; }

    /// <summary>Its Inside Macintosh name, for a reader; not read back.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Its data bytes as stored (hex), for a non-bits opcode that has any.</summary>
    [JsonPropertyName("data")]
    public string? Data { get; init; }

    /// <summary>The bitmap a bits opcode draws.</summary>
    [JsonPropertyName("bitmap")]
    public int? Bitmap { get; init; }

    /// <summary>The v2 alignment byte before this opcode, only when it is not zero.</summary>
    [JsonPropertyName("pad")]
    public string? Pad { get; init; }
}

/// <summary>One bits opcode's record in a Mac PICT document.</summary>
internal sealed class MacPictBitmapDto
{
    /// <summary>DirectBits' baseAddr.</summary>
    [JsonPropertyName("baseAddr")]
    public uint? BaseAddress { get; init; }

    /// <summary>The rowBytes word as stored (bit 15 = PixMap).</summary>
    [JsonPropertyName("rowBytesWord")]
    public int RowBytesWord { get; init; }

    [JsonPropertyName("bounds")]
    [JsonConverter(typeof(InlineIntsConverter))]
    public int[]? Bounds { get; init; }

    [JsonPropertyName("pixMap")]
    public MacPixMapDto? PixMap { get; init; }

    [JsonPropertyName("colorTable")]
    public MacColorTableDto? ColorTable { get; init; }

    [JsonPropertyName("srcRect")]
    [JsonConverter(typeof(InlineIntsConverter))]
    public int[]? SourceRect { get; init; }

    [JsonPropertyName("dstRect")]
    [JsonConverter(typeof(InlineIntsConverter))]
    public int[]? DestinationRect { get; init; }

    [JsonPropertyName("mode")]
    public int Mode { get; init; }

    /// <summary>The mask region of a Rgn opcode, as stored (hex).</summary>
    [JsonPropertyName("region")]
    public string? Region { get; init; }

    /// <summary>Which image holds the pixels, and from which of its rows.</summary>
    [JsonPropertyName("image")]
    public int? Image { get; init; }

    [JsonPropertyName("firstRow")]
    public int? FirstRow { get; init; }

    /// <summary>Rows whose pad bits (past the last pixel) are not zero: row → the row's bytes from the first pad bit, hex.</summary>
    [JsonPropertyName("padBits")]
    public Dictionary<string, string>? PadBits { get; init; }

    /// <summary>
    /// Rows the canonical packer does not reproduce: row → the stored packed bytes, hex (counted
    /// as unexplained).
    /// </summary>
    [JsonPropertyName("residue")]
    public Dictionary<string, string>? Residue { get; init; }

    /// <summary>For a packing this build does not regenerate: every stored row, hex.</summary>
    [JsonPropertyName("storedRows")]
    public List<string>? StoredRows { get; init; }
}

/// <summary>The 36 PixMap bytes after rowBytes/bounds.</summary>
internal sealed class MacPixMapDto
{
    [JsonPropertyName("version")]
    public int Version { get; init; }

    [JsonPropertyName("packType")]
    public int PackType { get; init; }

    [JsonPropertyName("packSize")]
    public uint PackSize { get; init; }

    [JsonPropertyName("hRes")]
    public uint HorizontalResolution { get; init; }

    [JsonPropertyName("vRes")]
    public uint VerticalResolution { get; init; }

    [JsonPropertyName("pixelType")]
    public int PixelType { get; init; }

    [JsonPropertyName("pixelSize")]
    public int PixelSize { get; init; }

    [JsonPropertyName("cmpCount")]
    public int ComponentCount { get; init; }

    [JsonPropertyName("cmpSize")]
    public int ComponentSize { get; init; }

    [JsonPropertyName("planeBytes")]
    public uint PlaneBytes { get; init; }

    [JsonPropertyName("pmTable")]
    public uint Table { get; init; }

    [JsonPropertyName("pmReserved")]
    public uint Reserved { get; init; }
}

/// <summary>
/// A Mac ColorTable — embedded in a PixMap, or a whole <c>mac/palettes/clut&lt;id&gt;.json</c> document
/// (the <see cref="PaletteDto"/> shape with 16-bit components, plus the table's own header fields).
/// </summary>
internal sealed class MacColorTableDto
{
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("about")]
    public string? About { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }

    [JsonPropertyName("componentBits")]
    public int ComponentBits { get; init; }

    [JsonPropertyName("colorCount")]
    public int ColorCount { get; init; }

    [JsonPropertyName("seed")]
    public uint Seed { get; init; }

    /// <summary>ctFlags; bit 15 = device table (entry i is pixel i).</summary>
    [JsonPropertyName("flags")]
    public int Flags { get; init; }

    /// <summary>The ColorSpecs' value fields: <c>index</c> (0..n−1), <c>zero</c>, or every value as hex u16.</summary>
    [JsonPropertyName("values")]
    public string? Values { get; init; }

    [JsonPropertyName("colors")]
    [JsonConverter(typeof(PaletteColorsConverter))]
    public List<int[]>? Colors { get; init; }

    /// <summary>Bytes after the table in a <c>clut</c> resource (named, counted, carried).</summary>
    [JsonPropertyName("unknown_trailing")]
    public string? UnknownTrailing { get; init; }
}

/// <summary>Wire format of <c>mac/&lt;class&gt;/canopy/&lt;aircraft&gt;.json</c>.</summary>
internal sealed class MacCanopyDto
{
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("about")]
    public string? About { get; init; }

    [JsonPropertyName("citations")]
    public List<string>? Sources { get; init; }

    [JsonPropertyName("class")]
    public string? Class { get; init; }

    [JsonPropertyName("aircraft")]
    public string? Aircraft { get; init; }

    [JsonPropertyName("aircraftIndex")]
    public int AircraftIndex { get; init; }

    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }

    [JsonPropertyName("firstOpaqueRow")]
    public int FirstOpaqueRow { get; init; }

    [JsonPropertyName("opaquePixels")]
    public int OpaquePixels { get; init; }

    [JsonPropertyName("pixels")]
    public string? Pixels { get; init; }

    [JsonPropertyName("palette")]
    public string? Palette { get; init; }

    /// <summary>Per row, the opaque spans <c>[[x, length], …]</c>; the stored runs are their canonical form.</summary>
    [JsonPropertyName("spans")]
    [JsonConverter(typeof(SpanRowsConverter))]
    public List<int[][]>? Spans { get; init; }

    /// <summary>Rows whose stored runs are NOT the spans' canonical form: row → the runs as stored.</summary>
    [JsonPropertyName("storedRuns")]
    public Dictionary<string, int[]>? StoredRuns { get; init; }
}

/// <summary>Wire format of <c>mac/&lt;class&gt;/dials.json</c>: the class's <c>dial</c> tables.</summary>
internal sealed class MacDialsDto
{
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("about")]
    public string? About { get; init; }

    [JsonPropertyName("class")]
    public string? Class { get; init; }

    [JsonPropertyName("tables")]
    public List<MacDialTableDto>? Tables { get; init; }
}

/// <summary>One aircraft's <c>dial</c> resource.</summary>
internal sealed class MacDialTableDto
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("aircraft")]
    public string? Aircraft { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }

    [JsonPropertyName("records")]
    public List<MacDialRecordDto>? Records { get; init; }
}

/// <summary>One 62-byte <c>dial</c> record, TMPL 132 field names.</summary>
internal sealed class MacDialRecordDto
{
    [JsonPropertyName("slot")]
    public int Slot { get; init; }

    [JsonPropertyName("box")]
    [JsonConverter(typeof(InlineIntsConverter))]
    public int[]? Box { get; init; }

    [JsonPropertyName("center")]
    [JsonConverter(typeof(InlineIntsConverter))]
    public int[]? Center { get; init; }

    [JsonPropertyName("color1")]
    public int Color1 { get; init; }

    [JsonPropertyName("color2")]
    public int Color2 { get; init; }

    [JsonPropertyName("minValue")]
    public int MinValue { get; init; }

    [JsonPropertyName("maxValue")]
    public int MaxValue { get; init; }

    [JsonPropertyName("positionZero")]
    public int PositionZero { get; init; }

    [JsonPropertyName("needles")]
    public int Needles { get; init; }

    [JsonPropertyName("currentPos1")]
    public int CurrentPos1 { get; init; }

    [JsonPropertyName("currentPos2")]
    public int CurrentPos2 { get; init; }

    [JsonPropertyName("radius")]
    public int Radius { get; init; }

    [JsonPropertyName("saveBox")]
    [JsonConverter(typeof(InlineIntsConverter))]
    public int[]? SaveBox { get; init; }

    [JsonPropertyName("otherSaveBox")]
    [JsonConverter(typeof(InlineIntsConverter))]
    public int[]? OtherSaveBox { get; init; }

    [JsonPropertyName("backgroundProc")]
    public uint BackgroundProc { get; init; }

    [JsonPropertyName("updateRate")]
    public int UpdateRate { get; init; }

    [JsonPropertyName("nextUpdate")]
    public int NextUpdate { get; init; }

    [JsonPropertyName("updateFromOtherPage")]
    public int UpdateFromOtherPage { get; init; }

    [JsonPropertyName("used")]
    public int Used { get; init; }

    [JsonPropertyName("reverse")]
    public int Reverse { get; init; }

    [JsonPropertyName("ozone")]
    public int Ozone { get; init; }
}

/// <summary>Wire format of <c>mac/&lt;class&gt;/boxes.json</c>: the class's <c>box </c> tables.</summary>
internal sealed class MacBoxesDto
{
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("about")]
    public string? About { get; init; }

    [JsonPropertyName("class")]
    public string? Class { get; init; }

    /// <summary>The aircraft order of every <c>rects</c> list.</summary>
    [JsonPropertyName("aircraft")]
    public List<string>? Aircraft { get; init; }

    [JsonPropertyName("regions")]
    public List<MacBoxRegionDto>? Regions { get; init; }
}

/// <summary>One <c>box </c> resource: one cockpit region's rect per aircraft.</summary>
internal sealed class MacBoxRegionDto
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("region")]
    public string? Region { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }

    /// <summary>Six <c>[x, y, w, h]</c> rects in aircraft order.</summary>
    [JsonPropertyName("rects")]
    [JsonConverter(typeof(IntRowsConverter))]
    public List<int[]>? Rects { get; init; }
}

/// <summary>Writes a short integer array on one line: <c>[0, 0, 130, 640]</c>.</summary>
internal sealed class InlineIntsConverter : JsonConverter<int[]>
{
    public override int[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonRows.ReadInts(ref reader, "an integer array");

    public override void Write(Utf8JsonWriter writer, int[] value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteRawValue($"[{string.Join(", ", value)}]", skipInputValidation: true);
    }
}

/// <summary>Writes a list of integer rows one row per line (see <see cref="PaletteColorsConverter"/>).</summary>
internal sealed class IntRowsConverter : JsonConverter<List<int[]>>
{
    public override List<int[]>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        JsonRows.Expect(ref reader, JsonTokenType.StartArray, "a list of rows");
        List<int[]> rows = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            rows.Add(JsonRows.ReadInts(ref reader, $"row {rows.Count}") ?? []);
        }

        return rows;
    }

    public override void Write(Utf8JsonWriter writer, List<int[]> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartArray();
        (string lead, string pad) = JsonRows.Indent(writer);
        foreach (int[] row in value)
        {
            writer.WriteRawValue($"{lead}{pad}[{string.Join(", ", row)}]", skipInputValidation: true);
        }

        writer.WriteEndArray();
    }
}

/// <summary>Writes canopy span rows one row per line: <c>[[166, 307]]</c>.</summary>
internal sealed class SpanRowsConverter : JsonConverter<List<int[][]>>
{
    public override List<int[][]>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        JsonRows.Expect(ref reader, JsonTokenType.StartArray, "a list of span rows");
        List<int[][]> rows = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            JsonRows.Expect(ref reader, JsonTokenType.StartArray, $"span row {rows.Count}");
            List<int[]> spans = [];
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                int[] pair = JsonRows.ReadInts(ref reader, $"span row {rows.Count}") ?? [];
                if (pair.Length != 2)
                {
                    throw new JsonException($"span row {rows.Count}: a span is [x, length], not {pair.Length} numbers");
                }

                spans.Add(pair);
            }

            rows.Add([.. spans]);
        }

        return rows;
    }

    public override void Write(Utf8JsonWriter writer, List<int[][]> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartArray();
        (string lead, string pad) = JsonRows.Indent(writer);
        foreach (int[][] row in value)
        {
            writer.WriteRawValue(
                $"{lead}{pad}[{string.Join(", ", row.Select(s => $"[{s[0]}, {s[1]}]"))}]", skipInputValidation: true);
        }

        writer.WriteEndArray();
    }
}

/// <summary>Shared pieces of the one-row-per-line converters.</summary>
internal static class JsonRows
{
    public static void Expect(ref Utf8JsonReader reader, JsonTokenType token, string what)
    {
        if (reader.TokenType != token)
        {
            throw new JsonException($"expected {what}");
        }
    }

    public static int[]? ReadInts(ref Utf8JsonReader reader, string what)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        Expect(ref reader, JsonTokenType.StartArray, what);
        List<int> values = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            values.Add(reader.GetInt32());
        }

        return [.. values];
    }

    // WriteRawValue bypasses the indenting writer, so a row's line break and indentation are written
    // with it (leading whitespace inside an array is legal JSON).
    public static (string Lead, string Pad) Indent(Utf8JsonWriter writer) =>
        writer.Options.Indented ? ("\n", new string(' ', writer.CurrentDepth * 2)) : (string.Empty, string.Empty);
}
