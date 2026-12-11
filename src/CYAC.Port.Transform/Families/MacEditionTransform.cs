using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CYAC.Formats.Mac;
using CYAC.Formats.Mac.Cockpit;
using CYAC.Formats.Mac.Pict;
using CYAC.Port.Core.Data;
using CYAC.Port.Core.Model.Flight;
using IndexedPng = CYAC.Port.Transform.Image.IndexedPng;
using CYAC.Port.Transform.Input;
using CYAC.Port.Transform.Json;
using CYAC.Port.Transform.Manifest;
using CYAC.Port.Transform.Transform;

namespace CYAC.Port.Transform.Families;

/// <summary>What the <c>mac-edition</c> stage wrote for one located Mac edition.</summary>
/// <param name="Outputs">Every output with the fork resource(s) it came from.</param>
/// <param name="Inputs">The manifest records of the forks it read.</param>
/// <param name="Notes">Resources carried raw because their codec declined them, and similar.</param>
public sealed record MacEditionResult(
    IReadOnlyList<(TransformOutput Output, ManifestSource Source)> Outputs,
    IReadOnlyList<MacInputRecord> Inputs,
    IReadOnlyList<string> Notes);

/// <summary>
/// The Macintosh edition's graphics forks → <c>mac/</c>: the cockpit panels and canopies of the 13" and 12"
/// classes as indexed PNG + JSON layers, the instrument tables, every other picture, the palettes, and a
/// small cockpit document per class and aircraft that names the two layers.
/// </summary>
/// <remarks>
/// <para>
/// A STANDALONE family driven by its own pipeline stage: it runs only when the locate pass
/// (<see cref="MacEditionInputs"/>) found Mac forks, and the tree has no <c>mac/</c> folder otherwise.
/// Every resource of a claimed fork is reproducible from the tree: a decoded document with an
/// exact inverse (<c>PICT</c>, <c>ckof</c>/<c>ckdt</c>, <c>dial</c>, <c>box </c>, <c>clut</c>) or a
/// <see cref="OutputRole.Raw"/> copy (<c>nrct</c>, the 12" file's Tiny 320-px series).  The forward pass
/// proves each decoded resource's inverse on the spot and carries it raw instead when the proof fails,
/// so a tree this family writes always verifies.  <c>mac/&lt;fork&gt;/_fork.json</c> lists the fork's
/// resources in map order with the codec and tree files of each; the manifest keeps each body's digest.
/// </para>
/// <para>
/// PNGs hold INDICES: a panel's PNG palette is its own embedded ColorTable, a canopy's
/// the game palette <c>clut 256</c>, a 1-bit picture's white/black.  A PICT is kept as its opcode skeleton;
/// its rows are re-packed with the canonical PackBits and the rows that packer does not reproduce are
/// carried verbatim as a counted residue.
/// </para>
/// </remarks>
public sealed class MacEditionTransform : IFamilyTransform
{
    /// <summary>The family's name.</summary>
    public const string FamilyName = "mac-edition";

    /// <summary>The tree folder everything Mac goes into.</summary>
    public const string Root = "mac";

    /// <summary>Where the cockpit documents go, one folder per class.</summary>
    public const string CockpitFolder = DataTree.MacCockpitFolder;

    /// <summary>Where the ColorTables go.</summary>
    public const string PaletteFolder = "mac/palettes";

    /// <summary>The game palette the canopy indices mean.</summary>
    public const string GamePalettePath = "mac/palettes/clut256.json";

    /// <summary>A fork index's file name.</summary>
    public const string ForkIndexName = "_fork.json";

    /// <summary>The first id of the live-instrument mask series and the region it draws.</summary>
    public static IReadOnlyList<(int FirstId, string Region)> MaskSeries { get; } =
        [(1200, "horizon"), (1300, "radar"), (1400, "rwr"), (1500, "compass")];

    private const string CodecPict = "pict";
    private const string CodecCkof = "ckof";
    private const string CodecCkdt = "ckdt";
    private const string CodecDial = "dial";
    private const string CodecBox = "box";
    private const string CodecClut = "clut";
    private const string CodecRaw = "raw";

    /// <inheritdoc/>
    public string Family => FamilyName;

    /// <inheritdoc/>
    public string TreeDescription =>
        "`mac/` — only when the Macintosh edition was found (optional input): per display class " +
        "(`13in`, `12in`) the cockpit panels (`panels/<aircraft>.png` + `.json`, the PICT's own palette), " +
        "canopies (`canopy/<aircraft>.png` + spans, palette `mac/palettes/clut256.json`), instrument masks, " +
        "`dials.json`, `boxes.json` and every other picture; `mac/extra/` for the Extra Color Graphics " +
        "pictures; `mac/palettes/` for the `clut` tables; `mac/cockpits/<class>/<aircraft>.json` names the " +
        "two layers of each cockpit. `mac/<fork>/_fork.json` lists each fork's resources; every one rebuilds " +
        "byte for byte (resources the family does not decode are carried under `raw/`).";

    /// <inheritdoc/>
    public FidelityRule FidelityRule => FidelityRule.Exact;

    /// <summary>The port basenames in resource-id order (index <c>i</c> = id offset).</summary>
    public static IReadOnlyList<string> AircraftNames => AircraftDefinition.FlyableBasenames;

    /// <inheritdoc/>
    /// <remarks>
    /// Only a standalone source that IS a Mac graphics or palette fork; the pipeline drives this family
    /// through <see cref="Run"/> and never offers it archive members.
    /// </remarks>
    public bool Claims(TransformSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.EntryIndex is null
               && ResourceFork.TryParse(source.Content, out ResourceFork? fork)
               && fork is not null
               && MacEditionInputs.Identify(fork) is not null;
    }

    /// <inheritdoc/>
    public IReadOnlyList<TransformOutput> Forward(TransformSource source, TransformContext context)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);
        ResourceFork fork = ResourceFork.Parse(source.Content);
        MacForkRole role = MacEditionInputs.Identify(fork)
                           ?? throw new InvalidDataException($"{source.Name} is not a Mac graphics or palette fork");
        MacInput input = new MacInput(
            role, source.Name, source.Name, fork,
            Convert.ToHexStringLower(SHA256.HashData(fork.Fork.Span)), MacEditionInputs.ResourceDigest(fork));
        MacEditionSet set = new MacEditionSet([input], [], []);
        return [.. Run(set, context).Outputs.Select(o => o.Output)];
    }

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always: a fork is rebuilt resource by resource.</exception>
    public byte[] Inverse(IReadOnlyList<LoadedOutput> outputs, TransformContext context) =>
        throw new NotSupportedException(
            "the mac-edition family rebuilds RESOURCES, not forks; name one: \"PICT 12000\"");

    /// <inheritdoc/>
    /// <remarks>
    /// <paramref name="memberName"/> names a resource as <c>"&lt;type&gt; &lt;id&gt;"</c> (the type with its
    /// trailing spaces: <c>"box  1000"</c>); <paramref name="outputs"/> must include the fork's
    /// <c>_fork.json</c> and the files that resource's record names.
    /// </remarks>
    public byte[] Inverse(string memberName, IReadOnlyList<LoadedOutput> outputs, TransformContext context)
    {
        ArgumentNullException.ThrowIfNull(memberName);
        ArgumentNullException.ThrowIfNull(outputs);
        int split = memberName.LastIndexOf(' ');
        if (split <= 0 || !short.TryParse(memberName.AsSpan(split + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out short id))
        {
            throw new InvalidDataException($"\"{memberName}\" is not \"<type> <id>\"");
        }

        string type = memberName[..split];
        LoadedOutput index = outputs.FirstOrDefault(o => o.Path.EndsWith("/" + ForkIndexName, StringComparison.Ordinal))
                             ?? throw new InvalidDataException($"the outputs carry no {ForkIndexName}");
        MacForkIndexDto dto = ReadForkIndex(index.Bytes);
        MacResourceRecordDto record = dto.Resources?.FirstOrDefault(r => r.Type == type && r.Id == id)
                                      ?? throw new InvalidDataException($"{index.Path} lists no '{type}' {id}");
        Dictionary<string, byte[]> files = outputs.ToDictionary(o => o.Path, o => o.Bytes, StringComparer.Ordinal);
        return RebuildResource(record, path => files.TryGetValue(path, out byte[]? bytes)
            ? bytes
            : throw new InvalidDataException($"'{type}' {id} needs {path}, which is not among the outputs"));
    }

    /// <summary>Parses a <c>_fork.json</c>.</summary>
    /// <param name="json">Its bytes.</param>
    internal static MacForkIndexDto ReadForkIndex(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize(json, TransformJsonContext.Readable.MacForkIndexDto)
        ?? throw new InvalidDataException($"{ForkIndexName} is empty");

    /// <summary>The tree path of a role's fork index.</summary>
    /// <param name="role">The fork's role.</param>
    public static string ForkIndexPath(MacForkRole role) => $"{Root}/{MacEditionInputs.FolderOf(role)}/{ForkIndexName}";

    /// <summary>
    /// The resource digests the manifest records for a fork, one per resource in map order.
    /// </summary>
    /// <param name="fork">The fork.</param>
    public static IReadOnlyList<MacResourceDigest> Digests(ResourceFork fork)
    {
        ArgumentNullException.ThrowIfNull(fork);
        return
        [
            .. fork.Entries.Select(e => new MacResourceDigest(
                e.Type, e.Id, e.Body.Length, Convert.ToHexStringLower(SHA256.HashData(e.Body.Span)))),
        ];
    }

    /// <summary>
    /// Transforms every fork of a located Mac edition; outputs are returned, not written.
    /// </summary>
    /// <param name="set">The located forks.</param>
    /// <param name="context">The run's context (paths are allocated through it).</param>
    public MacEditionResult Run(MacEditionSet set, TransformContext context)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(context);
        List<(TransformOutput Output, ManifestSource Source)> outputs = [];
        List<MacInputRecord> records = [];
        List<string> notes = [];

        byte[]? gamePalette = null;
        if (set.Palette is { } paletteFork && paletteFork.Fork.Find("clut", 256) is { } clut)
        {
            try
            {
                gamePalette = PictColorTable.Parse(clut.Body.Span).ToRgbPalette(256);
            }
            catch (InvalidDataException ex)
            {
                notes.Add($"{paletteFork.Name} clut 256 is not a ColorTable ({ex.Message}); canopies are shown in grey");
            }
        }

        // The palette fork is written FIRST so its `clut 256` is the one that gets GamePalettePath, which the
        // canopy and cockpit documents name — even if a graphics fork also carried a clut 256.
        foreach (MacInput input in set.Inputs.OrderBy(i => i.Role == MacForkRole.Palette ? 0 : 1))
        {
            ForkWriter writer = new ForkWriter(input, context, gamePalette, notes);
            outputs.AddRange(writer.Write());
        }

        foreach (MacInput input in set.Inputs)
        {
            records.Add(new MacInputRecord(
                input.Name, input.Role, input.Provenance, input.Size, input.Sha256, input.ResourceDigest, Digests(input.Fork)));
        }

        return new MacEditionResult(outputs, records, notes);
    }

    // ----------------------------------------------------------------------------------- inverse

    /// <summary>Rebuilds one resource body from the tree files its fork-index record names.</summary>
    /// <param name="record">The resource's record in <c>_fork.json</c>.</param>
    /// <param name="read">Reads a tree-relative file.</param>
    /// <exception cref="InvalidDataException">A document is malformed or does not cover the resource.</exception>
    internal static byte[] RebuildResource(MacResourceRecordDto record, Func<string, byte[]> read)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(read);
        List<string> files = record.Outputs ?? [];
        if (files.Count == 0)
        {
            throw new InvalidDataException($"'{record.Type}' {record.Id} names no tree file");
        }

        return record.Codec switch
        {
            CodecRaw => read(files[0]),
            CodecPict => PictFromDocument(read(files[0]), read),
            CodecCkof => CanopyFromDocument(read(files[0]), read).EmitOffsets(),
            CodecCkdt => CanopyFromDocument(read(files[0]), read).EmitPixels(),
            CodecDial => DialFromDocument(read(files[0]), record.Id),
            CodecBox => BoxFromDocument(read(files[0]), record.Id),
            CodecClut => ClutFromDocument(read(files[0])),
            _ => throw new InvalidDataException($"'{record.Type}' {record.Id}: unknown codec \"{record.Codec}\""),
        };
    }

    private static byte[] PictFromDocument(byte[] json, Func<string, byte[]> read)
    {
        MacPictDto dto = JsonSerializer.Deserialize(json, TransformJsonContext.Readable.MacPictDto)
                         ?? throw new InvalidDataException("a PICT document is empty");
        List<(int Width, int Height, byte[] Indices)> images = [];
        foreach (string path in dto.Images ?? [])
        {
            (int width, int height, byte[] indices, _) = IndexedPng.Decode(read(path));
            images.Add((width, height, indices));
        }

        List<PictOp> ops = [];
        Dictionary<int, int> opcodes = [];
        foreach (MacPictOpDto op in dto.Ops ?? [])
        {
            int opcode = int.Parse(
                (op.Op ?? throw new InvalidDataException("an opcode has no \"op\"")).AsSpan(2),
                NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte? pad = string.IsNullOrEmpty(op.Pad) ? null : Convert.FromHexString(op.Pad)[0];
            ops.Add(new PictOp(0, opcode, string.IsNullOrEmpty(op.Data) ? [] : Convert.FromHexString(op.Data), op.Bitmap, pad));
            if (op.Bitmap is { } drawn)
            {
                opcodes[drawn] = opcode;
            }
        }

        List<PictBitmap> bitmaps = [];
        List<MacPictBitmapDto> records = dto.Bitmaps ?? [];
        for (int k = 0; k < records.Count; k++)
        {
            int opcode = opcodes.TryGetValue(k, out int drawn)
                ? drawn
                : throw new InvalidDataException($"bitmap {k} is drawn by no bits opcode");
            bitmaps.Add(BitmapFromDocument(opcode, records[k], images));
        }

        return PictEncoder.Encode(new PictImage
        {
            Version = dto.Version,
            PicSize = (ushort)dto.PicSize,
            Frame = Rect(dto.Frame, "frame"),
            Ops = ops,
            Bitmaps = bitmaps,
            Trailing = string.IsNullOrEmpty(dto.Trailing) ? [] : Convert.FromHexString(dto.Trailing),
        });
    }

    private static PictBitmap BitmapFromDocument(
        int opcode, MacPictBitmapDto b, IReadOnlyList<(int Width, int Height, byte[] Indices)> images)
    {
        PictBitmap header = new PictBitmap
        {
            Opcode = opcode,
            BaseAddress = b.BaseAddress,
            RowBytesWord = (ushort)b.RowBytesWord,
            Bounds = Rect(b.Bounds, "bounds"),
            PixMap = b.PixMap is { } p
                ? new PictPixMapHeader(
                    (ushort)p.Version, (ushort)p.PackType, p.PackSize, p.HorizontalResolution, p.VerticalResolution,
                    (ushort)p.PixelType, (ushort)p.PixelSize, (ushort)p.ComponentCount, (ushort)p.ComponentSize,
                    p.PlaneBytes, p.Table, p.Reserved)
                : null,
            ColorTable = b.ColorTable is null ? null : ColorTableFromDocument(b.ColorTable),
            SourceRect = Rect(b.SourceRect, "srcRect"),
            DestinationRect = Rect(b.DestinationRect, "dstRect"),
            Mode = (ushort)b.Mode,
            Region = string.IsNullOrEmpty(b.Region) ? null : PictRegion.Parse(Convert.FromHexString(b.Region)),
            StoredRows = [],
            Rows = [],
        };

        List<byte[]> stored = [];
        if (b.StoredRows is { } rows)
        {
            stored.AddRange(rows.Select(Convert.FromHexString));
        }
        else
        {
            if (b.Image is not { } imageIndex || imageIndex < 0 || imageIndex >= images.Count)
            {
                throw new InvalidDataException($"a bitmap names image {b.Image}, which the document does not list");
            }

            (int width, int height, byte[] indices) = images[imageIndex];
            int first = b.FirstRow ?? 0;
            if (width != header.Bounds.Width || first < 0 || first + header.RowCount > height)
            {
                throw new InvalidDataException(
                    $"image {imageIndex} is {width}x{height}; the bitmap needs {header.Bounds.Width} columns and rows {first}..{first + header.RowCount - 1}");
            }

            for (int y = 0; y < header.RowCount; y++)
            {
                string key = y.ToString(CultureInfo.InvariantCulture);
                byte[]? pad = b.PadBits is not null && b.PadBits.TryGetValue(key, out string? padHex)
                    ? Convert.FromHexString(padHex)
                    : null;
                ReadOnlySpan<byte> row = indices.AsSpan((first + y) * width, width);
                byte[] expected = PictEncoder.RowFromIndices(header, row, pad);

                // A residue row is the ORIGINAL packing of the original pixels: it is re-emitted only while
                // it still unpacks to the row the PNG now holds, so an edited row re-packs canonically
                // instead of pinning the stale pixels.
                if (b.Residue is not null && b.Residue.TryGetValue(key, out string? kept)
                    && Convert.FromHexString(kept) is { } keptBytes
                    && ResidueStillHolds(header, keptBytes, expected))
                {
                    stored.Add(keptBytes);
                    continue;
                }

                stored.Add(PictEncoder.CanonicalRow(header, expected));
            }
        }

        return new PictBitmap
        {
            Opcode = opcode,
            BaseAddress = header.BaseAddress,
            RowBytesWord = header.RowBytesWord,
            Bounds = header.Bounds,
            PixMap = header.PixMap,
            ColorTable = header.ColorTable,
            SourceRect = header.SourceRect,
            DestinationRect = header.DestinationRect,
            Mode = header.Mode,
            Region = header.Region,
            StoredRows = stored,
            Rows = stored,
        };
    }

    // Whether a residue row, unpacked the way the decoder does (cut or zero-filled to rowBytes, as
    // RowToIndices/PadBits read it), is still exactly the row the tree's pixels and pad bits describe.
    private static bool ResidueStillHolds(PictBitmap header, byte[] kept, byte[] expected)
    {
        byte[] unpacked = header.Packing == PictPacking.PackBits
            ? PackBits.Decode(kept, header.RowBytes)
            : kept;
        byte[] normalised = new byte[header.RowBytes];
        unpacked.AsSpan(0, Math.Min(unpacked.Length, normalised.Length)).CopyTo(normalised);
        return normalised.AsSpan().SequenceEqual(expected);
    }

    private static PictColorTable ColorTableFromDocument(MacColorTableDto dto)
    {
        List<int[]> colors = dto.Colors ?? [];
        ushort[] values = ValuesFromText(dto.Values, colors.Count);
        PictColorEntry[] entries = new PictColorEntry[colors.Count];
        for (int i = 0; i < colors.Count; i++)
        {
            int[] c = colors[i];
            entries[i] = new PictColorEntry(values[i], (ushort)c[0], (ushort)c[1], (ushort)c[2]);
        }

        return new PictColorTable(dto.Seed, (ushort)dto.Flags, entries);
    }

    private static CanopySpans CanopyFromDocument(byte[] json, Func<string, byte[]> read)
    {
        MacCanopyDto dto = JsonSerializer.Deserialize(json, TransformJsonContext.Readable.MacCanopyDto)
                           ?? throw new InvalidDataException("a canopy document is empty");
        List<int[][]> spans = dto.Spans ?? [];
        List<short[]> rows = new List<short[]>(spans.Count);
        for (int y = 0; y < spans.Count; y++)
        {
            string key = y.ToString(CultureInfo.InvariantCulture);
            (int X, int Length)[] wanted = [.. spans[y].Select(s => s.Length == 2
                ? (s[0], s[1])
                : throw new InvalidDataException($"canopy row {y}: a span is [x, length], not {s.Length} numbers"))];

            // Stored runs are the original's non-canonical spelling of a row: kept only while they still
            // spell the row's spans, so an edited row is re-spelled canonically.
            if (dto.StoredRuns is not null && dto.StoredRuns.TryGetValue(key, out int[]? runs)
                && runs.All(r => r is >= short.MinValue and <= short.MaxValue)
                && SpansOf(runs).SequenceEqual(wanted))
            {
                rows.Add([.. runs.Select(r => (short)r)]);
                continue;
            }

            rows.Add(CanopySpans.CanonicalRuns(dto.Width, wanted));
        }

        (int width, int height, byte[] indices, _) = IndexedPng.Decode(
            read(dto.Pixels ?? throw new InvalidDataException("a canopy document names no \"pixels\"")));
        if (width != dto.Width || height != rows.Count)
        {
            throw new InvalidDataException($"the canopy PNG is {width}x{height}; the document says {dto.Width}x{rows.Count}");
        }

        return CanopySpans.Create(dto.Width, rows, CanopySpans.PixelsFromIndexImage(dto.Width, rows, indices));
    }

    // The opaque [x, length] spans a row of ckof runs spells (CanopySpans.Spans for one row).
    private static List<(int X, int Length)> SpansOf(int[] runs)
    {
        List<(int X, int Length)> spans = [];
        int x = 0;
        foreach (int run in runs)
        {
            if (run > 0)
            {
                spans.Add((x, run));
            }

            x += Math.Abs(run);
        }

        return spans;
    }

    private static byte[] DialFromDocument(byte[] json, int id)
    {
        MacDialsDto dto = JsonSerializer.Deserialize(json, TransformJsonContext.Readable.MacDialsDto)
                          ?? throw new InvalidDataException("a dials document is empty");
        MacDialTableDto table = dto.Tables?.FirstOrDefault(t => t.Id == id)
                                ?? throw new InvalidDataException($"the dials document has no table {id}");
        return MacDialTable.Emit([.. (table.Records ?? []).Select(r => new MacDialRecord
        {
            Box = Shorts(r.Box, 4, "box"),
            Center = Shorts(r.Center, 2, "center"),
            Color1 = (byte)r.Color1,
            Color2 = (byte)r.Color2,
            MinValue = (short)r.MinValue,
            MaxValue = (short)r.MaxValue,
            PositionZero = (short)r.PositionZero,
            Needles = (short)r.Needles,
            CurrentPos1 = r.CurrentPos1,
            CurrentPos2 = r.CurrentPos2,
            Radius = (short)r.Radius,
            SaveBox = Shorts(r.SaveBox, 4, "saveBox"),
            OtherSaveBox = Shorts(r.OtherSaveBox, 4, "otherSaveBox"),
            BackgroundProc = r.BackgroundProc,
            UpdateRate = (short)r.UpdateRate,
            NextUpdate = r.NextUpdate,
            UpdateFromOtherPage = (byte)r.UpdateFromOtherPage,
            Used = (byte)r.Used,
            Reverse = (byte)r.Reverse,
            Ozone = (byte)r.Ozone,
        })]);
    }

    private static byte[] BoxFromDocument(byte[] json, int id)
    {
        MacBoxesDto dto = JsonSerializer.Deserialize(json, TransformJsonContext.Readable.MacBoxesDto)
                          ?? throw new InvalidDataException("a boxes document is empty");
        MacBoxRegionDto region = dto.Regions?.FirstOrDefault(r => r.Id == id)
                                 ?? throw new InvalidDataException($"the boxes document has no region {id}");
        return MacBoxTable.Emit([.. (region.Rects ?? []).Select(r => Shorts(r, 4, "rect"))]);
    }

    private static byte[] ClutFromDocument(byte[] json)
    {
        MacColorTableDto dto = JsonSerializer.Deserialize(json, TransformJsonContext.Readable.MacColorTableDto)
                               ?? throw new InvalidDataException("a clut document is empty");
        List<byte> output = [];
        ColorTableFromDocument(dto).WriteTo(output);
        if (!string.IsNullOrEmpty(dto.UnknownTrailing))
        {
            output.AddRange(Convert.FromHexString(dto.UnknownTrailing));
        }

        return [.. output];
    }

    private static short[] Shorts(int[]? values, int count, string name)
    {
        if (values is null || values.Length != count)
        {
            throw new InvalidDataException($"\"{name}\" needs {count} numbers");
        }

        return [.. values.Select(v => (short)v)];
    }

    private static PictRect Rect(int[]? values, string name)
    {
        short[] v = Shorts(values, 4, name);
        return new PictRect(v[0], v[1], v[2], v[3]);
    }

    private static ushort[] ValuesFromText(string? text, int count)
    {
        if (text is null or "index")
        {
            return [.. Enumerable.Range(0, count).Select(i => (ushort)i)];
        }

        if (text == "zero")
        {
            return new ushort[count];
        }

        byte[] bytes = Convert.FromHexString(text);
        if (bytes.Length != 2 * count)
        {
            throw new InvalidDataException($"\"values\" carries {bytes.Length / 2} values for {count} colours");
        }

        return [.. Enumerable.Range(0, count).Select(i => (ushort)((bytes[2 * i] << 8) | bytes[(2 * i) + 1]))];
    }

    private static string ValuesToText(PictColorTable table)
    {
        if (table.Entries.Select((e, i) => e.Value == i).All(ok => ok))
        {
            return "index";
        }

        if (table.Entries.All(e => e.Value == 0))
        {
            return "zero";
        }

        return Convert.ToHexString([.. table.Entries.SelectMany(e => new[] { (byte)(e.Value >> 8), (byte)e.Value })]);
    }

    private static MacColorTableDto ColorTableDocument(PictColorTable table, string? format, string? about, string? source, string? trailing) => new()
    {
        Format = format,
        About = about,
        Source = source,
        ComponentBits = 16,
        ColorCount = table.Entries.Count,
        Seed = table.Seed,
        Flags = table.Flags,
        Values = ValuesToText(table),
        Colors = [.. table.Entries.Select(e => new[] { (int)e.Red, e.Green, e.Blue })],
        UnknownTrailing = trailing,
    };

    // ------------------------------------------------------------------------------------ forward

    /// <summary>Writes one fork's resources: plans each, builds the documents, proves each inverse.</summary>
    private sealed class ForkWriter(MacInput input, TransformContext context, byte[]? gamePalette, List<string> notes)
    {
        private readonly List<(TransformOutput Output, ManifestSource Source)> _outputs = [];
        private readonly Dictionary<(string Type, short Id), (string Codec, List<string> Files)> _plan = [];
        private readonly Dictionary<string, byte[]> _written = new(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _panels = [];
        private readonly Dictionary<int, string> _canopies = [];
        private readonly Dictionary<int, Dictionary<string, string>> _masks = [];

        private string Folder => $"{Root}/{input.Folder}";

        private bool IsGraphics => input.DisplayClass is not null;

        public IReadOnlyList<(TransformOutput Output, ManifestSource Source)> Write()
        {
            List<ResourceEntry> dials = [];
            List<ResourceEntry> boxes = [];
            foreach (ResourceEntry entry in input.Fork.Entries)
            {
                if (IsGraphics && IsTinySeries(entry))
                {
                    continue;   // raw, below
                }

                switch (entry.Type)
                {
                    case "PICT":
                        TryPict(entry);
                        break;
                    case "ckof" when IsGraphics && entry.Id is >= 20000 and <= 20005:
                        TryCanopy(entry.Id - 20000);
                        break;
                    case "dial" when IsGraphics && entry.Id is >= 1000 and <= 1005:
                        dials.Add(entry);
                        break;
                    case "box " when IsGraphics && entry.Id is >= 1000 and <= 1008:
                        boxes.Add(entry);
                        break;
                    case "clut":
                        TryClut(entry);
                        break;
                }
            }

            TryDials(dials);
            TryBoxes(boxes);

            // Everything not decoded is carried verbatim, so the fork's resource round trip is complete.
            foreach (ResourceEntry entry in input.Fork.Entries)
            {
                if (!_plan.ContainsKey((entry.Type, entry.Id)))
                {
                    Raw(entry);
                }
            }

            TryIntro();
            WriteCockpits();
            WriteIndex();
            return _outputs;
        }

        // The 12" file's 320-px Tiny set (ids +10 and the 312xx..315xx masks) is carried raw.
        private static bool IsTinySeries(ResourceEntry entry) => entry.Type switch
        {
            "PICT" => entry.Id is >= 12010 and <= 12015 or >= 30000,
            "dial" or "box " => entry.Id >= 1010,
            "ckof" => entry.Id >= 20010,
            "ckdt" => entry.Id >= 20110,
            _ => false,
        };

        private string Cite(ResourceEntry entry) => $"external:mac {input.Name}:{entry.Type.TrimEnd()}:{entry.Id}";

        private ManifestSource SourceOf(ResourceEntry entry) =>
            new(input.Name, $"{entry.Type.TrimEnd()} {entry.Id}", entry.BodyOffset, entry.Body.Length);

        private void TryPict(ResourceEntry entry)
        {
            (string Stem, int Aircraft, string? Region) where = PictPlace(entry.Id);
            try
            {
                PictImage picture = PictDecoder.Parse(entry.Body);
                string jsonPath = context.Allocate($"{Folder}/{where.Stem}.json");
                string imageStem = jsonPath[..^".json".Length];
                PictDocument document = BuildPict(picture, entry, imageStem);
                List<string> files = [jsonPath, .. document.Images.Select(i => i.Path)];
                Dictionary<string, byte[]> produced = new(StringComparer.Ordinal) { [jsonPath] = document.Json };
                foreach ((string path, byte[] png) in document.Images)
                {
                    produced[path] = png;
                }

                if (!Proves(entry, CodecPict, files, produced))
                {
                    return;
                }

                Emit(TransformOutput.Data(jsonPath, document.Json, document.UnknownBytes) with
                {
                    UnexplainedBytes = document.UnexplainedBytes,
                    FidelityNote = document.UnexplainedBytes > 0
                        ? $"{document.ResidueRows} PackBits row(s) the canonical packer does not reproduce are carried verbatim"
                        : null,
                }, SourceOf(entry));
                foreach ((string path, byte[] png) in document.Images)
                {
                    Emit(TransformOutput.Data(path, png), SourceOf(entry));
                }

                _plan[(entry.Type, entry.Id)] = (CodecPict, files);
                if (where.Region is null && where.Aircraft >= 0)
                {
                    _panels[where.Aircraft] = jsonPath;
                }
                else if (where.Region is { } region)
                {
                    (_masks.TryGetValue(where.Aircraft, out Dictionary<string, string>? byRegion)
                        ? byRegion
                        : _masks[where.Aircraft] = []).Add(region, jsonPath);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
            {
                notes.Add($"{input.Name} PICT {entry.Id}: {ex.Message}; carried raw");
            }
        }

        // Where a picture goes: the panel and mask series of a graphics class by aircraft, else pict/<id>.
        private (string Stem, int Aircraft, string? Region) PictPlace(short id)
        {
            if (!IsGraphics)
            {
                return ($"pict/{id}", -1, null);
            }

            if (id is >= 12000 and <= 12005)
            {
                return ($"panels/{AircraftNames[id - 12000]}", id - 12000, null);
            }

            foreach ((int first, string region) in MaskSeries)
            {
                if (id >= first && id < first + AircraftNames.Count)
                {
                    return ($"masks/{AircraftNames[id - first]}_{region}", id - first, region);
                }
            }

            return ($"pict/{id}", -1, null);
        }

        private PictDocument BuildPict(PictImage picture, ResourceEntry entry, string imageStem)
        {
            List<(string Path, byte[] Png)> images = [];
            List<MacPictBitmapDto> bitmaps = [];
            int unknown = picture.Trailing.Length;
            int unexplained = 0;
            int residueRows = 0;

            List<PictBitmap> regenerated = [.. picture.Bitmaps.Where(PictEncoder.RegeneratesRows)];
            bool stack = regenerated.Count > 1 && Stackable(regenerated);
            Dictionary<PictBitmap, (int Image, int FirstRow)> placement = [];
            if (stack)
            {
                int rows = 0;
                foreach (PictBitmap bitmap in regenerated)
                {
                    placement[bitmap] = (0, rows);
                    rows += bitmap.RowCount;
                }

                images.Add((context.Allocate($"{imageStem}.png"), Png(regenerated, rows)));
            }
            else
            {
                foreach (PictBitmap bitmap in regenerated)
                {
                    string path = context.Allocate(images.Count == 0 ? $"{imageStem}.png" : $"{imageStem}_{images.Count}.png");
                    placement[bitmap] = (images.Count, 0);
                    images.Add((path, Png([bitmap], bitmap.RowCount)));
                }
            }

            foreach (PictBitmap bitmap in picture.Bitmaps)
            {
                Dictionary<string, string>? pads = null;
                Dictionary<string, string>? residue = null;
                List<string>? storedRows = null;
                if (placement.ContainsKey(bitmap))
                {
                    for (int y = 0; y < bitmap.RowCount; y++)
                    {
                        if (PictEncoder.PadBits(bitmap, bitmap.Rows[y]) is { } pad)
                        {
                            (pads ??= [])[y.ToString(CultureInfo.InvariantCulture)] = Convert.ToHexString(pad);
                            unknown += pad.Length;
                        }
                    }

                    foreach ((int row, byte[] stored) in PictEncoder.Residue(bitmap))
                    {
                        (residue ??= [])[row.ToString(CultureInfo.InvariantCulture)] = Convert.ToHexString(stored);
                        unexplained += stored.Length;
                        residueRows++;
                    }
                }
                else
                {
                    storedRows = [.. bitmap.StoredRows.Select(Convert.ToHexString)];
                    unexplained += bitmap.StoredRows.Sum(r => r.Length);
                }

                bitmaps.Add(new MacPictBitmapDto
                {
                    BaseAddress = bitmap.BaseAddress,
                    RowBytesWord = bitmap.RowBytesWord,
                    Bounds = Ints(bitmap.Bounds),
                    PixMap = bitmap.PixMap is { } p
                        ? new MacPixMapDto
                        {
                            Version = p.Version,
                            PackType = p.PackType,
                            PackSize = p.PackSize,
                            HorizontalResolution = p.HorizontalResolution,
                            VerticalResolution = p.VerticalResolution,
                            PixelType = p.PixelType,
                            PixelSize = p.PixelSize,
                            ComponentCount = p.ComponentCount,
                            ComponentSize = p.ComponentSize,
                            PlaneBytes = p.PlaneBytes,
                            Table = p.Table,
                            Reserved = p.Reserved,
                        }
                        : null,
                    ColorTable = bitmap.ColorTable is { } table ? ColorTableDocument(table, null, null, null, null) : null,
                    SourceRect = Ints(bitmap.SourceRect),
                    DestinationRect = Ints(bitmap.DestinationRect),
                    Mode = bitmap.Mode,
                    Region = bitmap.Region is { } region ? Convert.ToHexString(region.Bytes) : null,
                    Image = placement.TryGetValue(bitmap, out (int Image, int FirstRow) at) ? at.Image : null,
                    FirstRow = placement.ContainsKey(bitmap) ? at.FirstRow : null,
                    PadBits = pads,
                    Residue = residue,
                    StoredRows = storedRows,
                });
            }

            MacPictDto dto = new MacPictDto
            {
                Format = "cyac.mac.pict/1",
                About =
                    "A QuickDraw picture kept as its opcode skeleton. The PNG(s) hold the bitmaps' PIXEL INDICES " +
                    "(palette = the bitmap's own ColorTable; 1-bit = white/black); rows are re-packed with " +
                    "canonical PackBits and `residue` carries, verbatim, the rows that packer does not reproduce.",
                Source = Cite(entry),
                Version = picture.Version,
                PicSize = picture.PicSize,
                Frame = Ints(picture.Frame),
                Images = [.. images.Select(i => i.Path)],
                Ops = [.. picture.Ops.Select(op => new MacPictOpDto
                {
                    Op = picture.Version == 2 ? $"0x{op.Opcode:X4}" : $"0x{op.Opcode:X2}",
                    Name = OpName(op.Opcode),
                    Data = op.Data.Length == 0 ? null : Convert.ToHexString(op.Data),
                    Bitmap = op.BitmapIndex,
                    Pad = op.PadByte is { } pad and not 0 ? pad.ToString("X2", CultureInfo.InvariantCulture) : null,
                })],
                Bitmaps = bitmaps,
                Trailing = picture.Trailing.Length == 0 ? null : Convert.ToHexString(picture.Trailing),
            };
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(dto, TransformJsonContext.Readable.MacPictDto);
            return new PictDocument(json, images, unknown, unexplained, residueRows);
        }

        // Bands of one image: same columns, depth and palette, each starting where the last ended.
        private static bool Stackable(IReadOnlyList<PictBitmap> bitmaps)
        {
            PictBitmap first = bitmaps[0];
            byte[] palette = PaletteOf(first);
            for (int k = 1; k < bitmaps.Count; k++)
            {
                PictBitmap b = bitmaps[k];
                if (b.Bounds.Left != first.Bounds.Left || b.Bounds.Right != first.Bounds.Right
                    || b.PixelSize != first.PixelSize || b.Bounds.Top != bitmaps[k - 1].Bounds.Bottom
                    || !PaletteOf(b).AsSpan().SequenceEqual(palette))
                {
                    return false;
                }
            }

            return true;
        }

        private static byte[] Png(IReadOnlyList<PictBitmap> bands, int rows)
        {
            int width = Math.Max(0, bands[0].Bounds.Width);
            byte[] indices = new byte[width * rows];
            int y0 = 0;
            foreach (PictBitmap bitmap in bands)
            {
                for (int y = 0; y < bitmap.RowCount; y++)
                {
                    bitmap.RowToIndices(bitmap.Rows[y]).CopyTo(indices.AsSpan((y0 + y) * width, width));
                }

                y0 += bitmap.RowCount;
            }

            return IndexedPng.Encode(width, rows, indices, PaletteOf(bands[0]));
        }

        // A 1-bit BitMap draws 0 white and 1 black (QuickDraw's fore/back defaults); an indexed PixMap
        // shows through its ColorTable; a table-less indexed PixMap as a grey ramp.
        private static byte[] PaletteOf(PictBitmap bitmap)
        {
            int size = 1 << bitmap.PixelSize;
            if (bitmap.ColorTable is { } table)
            {
                return table.ToRgbPalette(size);
            }

            if (bitmap.PixelSize == 1)
            {
                return [255, 255, 255, 0, 0, 0];
            }

            byte[] ramp = new byte[size * 3];
            for (int i = 0; i < size; i++)
            {
                byte grey = (byte)(i * 255 / (size - 1));
                ramp[i * 3] = grey;
                ramp[(i * 3) + 1] = grey;
                ramp[(i * 3) + 2] = grey;
            }

            return ramp;
        }

        private void TryCanopy(int aircraft)
        {
            ResourceEntry ckof = input.Fork.Find("ckof", (short)(20000 + aircraft))!;
            if (input.Fork.Find("ckdt", (short)(20100 + aircraft)) is not { } ckdt)
            {
                notes.Add($"{input.Name} ckof {ckof.Id} has no ckdt {20100 + aircraft}; carried raw");
                return;
            }

            try
            {
                CanopySpans canopy = CanopySpans.Parse(ckof.Body.Span, ckdt.Body.Span);
                if (canopy.Height == 0 || canopy.Width == 0)
                {
                    throw new InvalidDataException("the canopy covers no pixels");
                }

                string name = AircraftNames[aircraft];
                string jsonPath = context.Allocate($"{Folder}/canopy/{name}.json");
                string pngPath = context.Allocate($"{Folder}/canopy/{name}.png");
                IReadOnlyList<IReadOnlyList<(int X, int Length)>> spans = canopy.Spans();
                Dictionary<string, int[]>? storedRuns = null;
                for (int y = 0; y < canopy.Height; y++)
                {
                    short[] canonical;
                    try
                    {
                        canonical = CanopySpans.CanonicalRuns(canopy.Width, spans[y]);
                    }
                    catch (InvalidDataException)
                    {
                        canonical = [];
                    }

                    if (!canonical.AsSpan().SequenceEqual(canopy.Rows[y]))
                    {
                        (storedRuns ??= [])[y.ToString(CultureInfo.InvariantCulture)] = [.. canopy.Rows[y].Select(r => (int)r)];
                    }
                }

                MacCanopyDto dto = new MacCanopyDto
                {
                    Format = "cyac.mac.canopy/1",
                    About =
                        "The canopy overlay above the instrument panel (ckof spans + ckdt indices). The PNG " +
                        "holds the indices at their window positions (index 0 where the view shows through); `spans` " +
                        "is the alpha: per row the opaque [x, length] runs. The indices mean the game palette.",
                    Sources = [Cite(ckof), Cite(ckdt)],
                    Class = input.DisplayClass!.Name,
                    Aircraft = name,
                    AircraftIndex = aircraft,
                    Width = canopy.Width,
                    Height = canopy.Height,
                    FirstOpaqueRow = canopy.FirstOpaqueRow,
                    OpaquePixels = canopy.Pixels.Length,
                    Pixels = pngPath,
                    Palette = gamePalette is null ? null : GamePalettePath,
                    Spans = [.. spans.Select(row => row.Select(s => new[] { s.X, s.Length }).ToArray())],
                    StoredRuns = storedRuns,
                };
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(dto, TransformJsonContext.Readable.MacCanopyDto);
                byte[] png = IndexedPng.Encode(canopy.Width, canopy.Height, canopy.ToIndexImage(), gamePalette ?? GreyRamp());
                List<string> files = [jsonPath, pngPath];
                Dictionary<string, byte[]> produced = new(StringComparer.Ordinal) { [jsonPath] = json, [pngPath] = png };
                if (!Proves(ckof, CodecCkof, files, produced) || !Proves(ckdt, CodecCkdt, files, produced))
                {
                    return;
                }

                int storedRunBytes = storedRuns?.Values.Sum(r => 2 * r.Length) ?? 0;
                ManifestSource source = new ManifestSource(input.Name, $"ckof {ckof.Id} + ckdt {ckdt.Id}", ckof.BodyOffset, ckof.Body.Length);
                Emit(TransformOutput.Data(jsonPath, json) with { UnexplainedBytes = storedRunBytes }, source);
                Emit(TransformOutput.Data(pngPath, png), source);
                _plan[(ckof.Type, ckof.Id)] = (CodecCkof, files);
                _plan[(ckdt.Type, ckdt.Id)] = (CodecCkdt, files);
                _canopies[aircraft] = jsonPath;
            }
            catch (InvalidDataException ex)
            {
                notes.Add($"{input.Name} ckof {ckof.Id}/ckdt {ckdt.Id}: {ex.Message}; carried raw");
            }
        }

        private static byte[] GreyRamp()
        {
            byte[] ramp = new byte[256 * 3];
            for (int i = 0; i < 256; i++)
            {
                ramp[i * 3] = (byte)i;
                ramp[(i * 3) + 1] = (byte)i;
                ramp[(i * 3) + 2] = (byte)i;
            }

            return ramp;
        }

        private void TryDials(List<ResourceEntry> entries)
        {
            List<(ResourceEntry Entry, IReadOnlyList<MacDialRecord> Records)> tables = [];
            foreach (ResourceEntry entry in entries)
            {
                try
                {
                    tables.Add((entry, MacDialTable.Parse(entry.Body.Span)));
                }
                catch (InvalidDataException ex)
                {
                    notes.Add($"{input.Name} dial {entry.Id}: {ex.Message}; carried raw");
                }
            }

            if (tables.Count == 0)
            {
                return;
            }

            MacDialsDto dto = new MacDialsDto
            {
                Format = "cyac.mac.dials/1",
                About =
                    "The class's `dial` tables (TMPL 132 field names; one table per aircraft, ten records = the DOS " +
                    "dial slots). Coordinates are window pixels of this class. currentPos*, " +
                    "saveBox, otherSaveBox, backgroundProc and nextUpdate are runtime fields (0 as shipped).",
                Class = input.DisplayClass!.Name,
                Tables =
                [
                    .. tables.Select(t => new MacDialTableDto
                    {
                        Id = t.Entry.Id,
                        Aircraft = AircraftNames[t.Entry.Id - 1000],
                        Source = Cite(t.Entry),
                        Records = [.. t.Records.Select((r, slot) => new MacDialRecordDto
                        {
                            Slot = slot,
                            Box = [.. r.Box.Select(v => (int)v)],
                            Center = [.. r.Center.Select(v => (int)v)],
                            Color1 = r.Color1,
                            Color2 = r.Color2,
                            MinValue = r.MinValue,
                            MaxValue = r.MaxValue,
                            PositionZero = r.PositionZero,
                            Needles = r.Needles,
                            CurrentPos1 = r.CurrentPos1,
                            CurrentPos2 = r.CurrentPos2,
                            Radius = r.Radius,
                            SaveBox = [.. r.SaveBox.Select(v => (int)v)],
                            OtherSaveBox = [.. r.OtherSaveBox.Select(v => (int)v)],
                            BackgroundProc = r.BackgroundProc,
                            UpdateRate = r.UpdateRate,
                            NextUpdate = r.NextUpdate,
                            UpdateFromOtherPage = r.UpdateFromOtherPage,
                            Used = r.Used,
                            Reverse = r.Reverse,
                            Ozone = r.Ozone,
                        })],
                    }),
                ],
            };
            WriteTableDocument(
                $"{Folder}/dials.json",
                JsonSerializer.SerializeToUtf8Bytes(dto, TransformJsonContext.Readable.MacDialsDto),
                CodecDial,
                [.. tables.Select(t => t.Entry)]);
        }

        private void TryBoxes(List<ResourceEntry> entries)
        {
            List<(ResourceEntry Entry, IReadOnlyList<short[]> Rects)> tables = [];
            foreach (ResourceEntry entry in entries)
            {
                try
                {
                    tables.Add((entry, MacBoxTable.Parse(entry.Body.Span)));
                }
                catch (InvalidDataException ex)
                {
                    notes.Add($"{input.Name} box {entry.Id}: {ex.Message}; carried raw");
                }
            }

            if (tables.Count == 0)
            {
                return;
            }

            MacBoxesDto dto = new MacBoxesDto
            {
                Format = "cyac.mac.boxes/1",
                About =
                    "The class's `box ` tables (TMPL 133): one resource per cockpit region, one [x, y, w, h] rect per " +
                    "aircraft in `aircraft` order, window pixels of this class. [0, 0, 0, 0] = absent.",
                Class = input.DisplayClass!.Name,
                Aircraft = [.. AircraftNames],
                Regions =
                [
                    .. tables.Select(t => new MacBoxRegionDto
                    {
                        Id = t.Entry.Id,
                        Region = MacBoxTable.RegionNames[t.Entry.Id - 1000],
                        Source = Cite(t.Entry),
                        Rects = [.. t.Rects.Select(r => r.Select(v => (int)v).ToArray())],
                    }),
                ],
            };
            WriteTableDocument(
                $"{Folder}/boxes.json",
                JsonSerializer.SerializeToUtf8Bytes(dto, TransformJsonContext.Readable.MacBoxesDto),
                CodecBox,
                [.. tables.Select(t => t.Entry)]);
        }

        private void WriteTableDocument(string wanted, byte[] json, string codec, IReadOnlyList<ResourceEntry> covered)
        {
            string path = context.Allocate(wanted);
            Dictionary<string, byte[]> produced = new(StringComparer.Ordinal) { [path] = json };
            List<string> proven = [];
            foreach (ResourceEntry entry in covered)
            {
                if (Proves(entry, codec, [path], produced))
                {
                    _plan[(entry.Type, entry.Id)] = (codec, [path]);
                    proven.Add($"{entry.Type.TrimEnd()} {entry.Id}");
                }
            }

            if (proven.Count > 0)
            {
                Emit(TransformOutput.Data(path, json), new ManifestSource(input.Name, string.Join(", ", proven)));
            }
        }

        private void TryClut(ResourceEntry entry)
        {
            try
            {
                PictColorTable table = PictColorTable.Parse(entry.Body.Span);
                byte[] trailing = entry.Body.Span[table.ByteLength..].ToArray();
                string path = context.Allocate($"{PaletteFolder}/clut{entry.Id}.json");
                MacColorTableDto dto = ColorTableDocument(
                    table,
                    "cyac.mac.clut/1",
                    entry.Id == 256
                        ? "The game's own 256-colour palette: the canopy indices mean this table. " +
                          "Components are 16-bit as stored; an 8-bit display shows the high byte. Index 0 is white, 255 black."
                        : "A Mac ColorTable (`clut`): a screen palette the game switches to. 16-bit components as stored.",
                    Cite(entry),
                    trailing.Length == 0 ? null : Convert.ToHexString(trailing));
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(dto, TransformJsonContext.Readable.MacColorTableDto);
                if (!Proves(entry, CodecClut, [path], new Dictionary<string, byte[]>(StringComparer.Ordinal) { [path] = json }))
                {
                    return;
                }

                Emit(TransformOutput.Data(path, json, trailing.Length), SourceOf(entry));
                _plan[(entry.Type, entry.Id)] = (CodecClut, [path]);
            }
            catch (InvalidDataException ex)
            {
                notes.Add($"{input.Name} clut {entry.Id}: {ex.Message}; carried raw");
            }
        }

        private void TryIntro()
        {
            if (input.Role != MacForkRole.Sounds || input.Fork.Find("snd ", MacSound.IntroId) is not { } entry)
            {
                return;
            }

            byte[]? wav = MacIntroDecoder.TryDecode(entry.Body, out string? skipped);
            if (wav is null)
            {
                if (skipped is not null)
                {
                    notes.Add($"{input.Name} snd {entry.Id}: {MacIntroDecoder.OutputName} not written, {skipped}; title-music mac needs ffmpeg on PATH when converting");
                }

                return;
            }

            string path = context.Allocate($"{Folder}/{MacIntroDecoder.OutputName}");
            string raw = _plan[(entry.Type, entry.Id)].Files[0];
            Emit(TransformOutput.View(path, wav, raw), SourceOf(entry));
        }

        private void Raw(ResourceEntry entry)
        {
            string path = context.Allocate(
                $"{Folder}/raw/{TransformContext.SafeFileName(entry.Type.TrimEnd())}_{entry.Id.ToString(CultureInfo.InvariantCulture)}.bin");
            byte[] body = entry.Body.ToArray();
            Emit(
                new TransformOutput(
                    path, body, OutputRole.Raw, OutputFidelity.Exact,
                    "resource body carried verbatim; the mac-edition family does not decode it", 0, body.Length),
                SourceOf(entry));
            _plan[(entry.Type, entry.Id)] = (CodecRaw, [path]);
        }

        // The forward pass's own proof: rebuild the resource from what is about to be written.
        private bool Proves(ResourceEntry entry, string codec, List<string> files, Dictionary<string, byte[]> produced)
        {
            MacResourceRecordDto record = new MacResourceRecordDto { Type = entry.Type, Id = entry.Id, Codec = codec, Outputs = files };
            try
            {
                byte[] rebuilt = RebuildResource(record, path => produced.TryGetValue(path, out byte[]? bytes)
                    ? bytes
                    : _written.TryGetValue(path, out byte[]? earlier) ? earlier : throw new InvalidDataException($"{path} was not produced"));
                if (rebuilt.AsSpan().SequenceEqual(entry.Body.Span))
                {
                    return true;
                }

                notes.Add($"{input.Name} {entry.Type.TrimEnd()} {entry.Id}: the {codec} codec does not rebuild it exactly; carried raw");
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or JsonException or FormatException)
            {
                notes.Add($"{input.Name} {entry.Type.TrimEnd()} {entry.Id}: the {codec} codec failed ({ex.Message}); carried raw");
            }

            return false;
        }

        private void Emit(TransformOutput output, ManifestSource source)
        {
            _written[output.Path] = output.Bytes;
            _outputs.Add((output, source));
        }

        private void WriteCockpits()
        {
            if (input.DisplayClass is not { } displayClass)
            {
                return;
            }

            if (gamePalette is null)
            {
                notes.Add($"{input.Name}: no Extra Color Graphics (clut 256), so no cockpit documents were written for {displayClass.Label}");
                return;
            }

            for (int a = 0; a < AircraftNames.Count; a++)
            {
                if (!_panels.TryGetValue(a, out string? panelJson) || !_canopies.TryGetValue(a, out string? canopyJson))
                {
                    continue;
                }

                ResourceEntry panelEntry = input.Fork.Find("PICT", (short)(12000 + a))!;
                PictImage panel = PictDecoder.Parse(panelEntry.Body);
                MacCanopyDto canopy = JsonSerializer.Deserialize(_written[canopyJson], TransformJsonContext.Readable.MacCanopyDto)!;
                MacPictDto panelDocument = JsonSerializer.Deserialize(_written[panelJson], TransformJsonContext.Readable.MacPictDto)!;
                string name = AircraftNames[a];
                int panelTop = displayClass.WindowHeight - panel.Height;

                // The document promises two layers that tile the window: a canopy within rows [0, panelTop)
                // (all six shipped canopies end exactly at panelTop) and ONE panel raster of rows
                // [panelTop, window height), both window-wide.  A fork that breaks that shape gets no
                // cockpit document (its resources still round-trip).
                string? layerProblem =
                    panel.Width != displayClass.WindowWidth || panel.Height <= 0 || panelTop < 0
                        ? $"PICT {panelEntry.Id} is {panel.Width}x{panel.Height}, not a {displayClass.WindowWidth}-wide panel strip"
                    : canopy.Width != displayClass.WindowWidth || canopy.Height > panelTop
                        ? $"canopy {name} is {canopy.Width}x{canopy.Height}; the window has {displayClass.WindowWidth}x{panelTop} above the panel"
                    : panelDocument.Images is not { Count: 1 } || (panelDocument.Bitmaps?.Any(b => b.Image is null) ?? true)
                      || panel.Bitmaps.Sum(b => b.RowCount) != panel.Height || panel.Bitmaps[0].Bounds.Top != panel.Frame.Top
                      || panel.Bitmaps.Any(b => b.Bounds.Width != panel.Width)
                        ? $"PICT {panelEntry.Id} is not one indexed raster (its bitmaps are kept as {panelDocument.Images?.Count ?? 0} image(s))"
                    : null;
                if (layerProblem is not null)
                {
                    notes.Add($"{input.Name}: no cockpit document for {name} ({displayClass.Label}): {layerProblem}");
                    continue;
                }
                MacCockpitDocumentDto dto = new MacCockpitDocumentDto
                {
                    Format = "cyac.mac.cockpit/1",
                    About =
                        "One Mac cockpit, as two indexed layers the loader composes: canopy rows [0, panelTop) through " +
                        "the game palette where a span is opaque, panel rows [panelTop, window height) through the " +
                        "panel's own palette. The port crops the top `cropTop` rows (extra sky) so the raster lines up " +
                        "with the 320x200 design space at `scale`. A generated view of the layer documents.",
                    Class = displayClass.Name,
                    Label = displayClass.Label,
                    Aircraft = name,
                    AircraftIndex = a,
                    Scale = displayClass.Scale,
                    Window = [displayClass.WindowWidth, displayClass.WindowHeight],
                    CropTop = displayClass.ExtraSkyRows,
                    Fine = [displayClass.WindowWidth, displayClass.WindowHeight - displayClass.ExtraSkyRows],
                    PanelTop = panelTop,
                    PanelHeight = panel.Height,
                    Canopy = canopyJson,
                    CanopyPixels = canopy.Pixels,
                    Palette = GamePalettePath,
                    Panel = panelJson,
                    PanelPixels = panelDocument.Images?.FirstOrDefault(),
                    Masks = _masks.TryGetValue(a, out Dictionary<string, string>? masks) ? masks : null,
                    Sources = [.. (canopy.Sources ?? []), Cite(panelEntry), $"external:mac Extra Color Graphics:clut:256"],
                };
                string path = context.Allocate($"{CockpitFolder}/{displayClass.Name}/{name}.json");
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(dto, PortDataJsonContext.Readable.MacCockpitDocumentDto);
                Emit(TransformOutput.View(path, json, panelJson), new ManifestSource(input.Name, $"PICT {panelEntry.Id} + ckof {20000 + a}"));
            }
        }

        private void WriteIndex()
        {
            MacForkIndexDto dto = new MacForkIndexDto
            {
                Format = "cyac.mac.fork/1",
                About =
                    "Every resource of this fork in map order, with the codec and tree files that rebuild its body " +
                    "byte for byte. The fork container itself is not rebuilt.",
                File = input.Name,
                Role = input.Role.ToString().ToLowerInvariant(),
                Class = input.DisplayClass?.Name,
                ForkSha256 = input.Sha256,
                ResourceDigest = input.ResourceDigest,
                Resources =
                [
                    .. input.Fork.Entries.Select(e => new MacResourceRecordDto
                    {
                        Type = e.Type,
                        Id = e.Id,
                        Name = e.Name,
                        Attributes = e.Attributes,
                        Length = e.Body.Length,
                        Codec = _plan[(e.Type, e.Id)].Codec,
                        Outputs = _plan[(e.Type, e.Id)].Files,
                    }),
                ],
            };
            string path = context.Allocate($"{Folder}/{ForkIndexName}");
            Emit(
                TransformOutput.Data(path, JsonSerializer.SerializeToUtf8Bytes(dto, TransformJsonContext.Readable.MacForkIndexDto)),
                new ManifestSource(input.Name));
        }

        private static int[] Ints(PictRect r) => [r.Top, r.Left, r.Bottom, r.Right];

        private static string OpName(int opcode) => opcode switch
        {
            0x00 => "NOP",
            0x01 => "Clip",
            0x07 => "PnSize",
            0x09 => "PnPat",
            0x0C => "Origin",
            0x0E => "FgColor",
            0x0F => "BkColor",
            0x1A => "RGBFgCol",
            0x1B => "RGBBkCol",
            0x1E => "DefHilite",
            0x20 => "Line",
            0x21 => "LineFrom",
            0x22 => "ShortLine",
            0x23 => "ShortLineFrom",
            >= 0x30 and <= 0x34 => "Rect",
            0x90 => "BitsRect",
            0x91 => "BitsRgn",
            0x98 => "PackBitsRect",
            0x99 => "PackBitsRgn",
            0x9A => "DirectBitsRect",
            0x9B => "DirectBitsRgn",
            0xA0 => "ShortComment",
            0xA1 => "LongComment",
            0xFF => "OpEndPic",
            0x0C00 => "HeaderOp",
            _ => "op",
        };
    }

    private sealed record PictDocument(
        byte[] Json, IReadOnlyList<(string Path, byte[] Png)> Images, int UnknownBytes, int UnexplainedBytes, int ResidueRows);
}
