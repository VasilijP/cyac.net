using System.Buffers.Binary;

namespace CYAC.Formats.Mac.Pict;

/// <summary>A QuickDraw rectangle as stored: top, left, bottom, right, each an i16 (big-endian).</summary>
/// <param name="Top">The top edge.</param>
/// <param name="Left">The left edge.</param>
/// <param name="Bottom">The bottom edge (exclusive).</param>
/// <param name="Right">The right edge (exclusive).</param>
public readonly record struct PictRect(short Top, short Left, short Bottom, short Right)
{
    /// <summary>The rectangle's size in bytes.</summary>
    public const int Size = 8;

    /// <summary>Right − left.</summary>
    public int Width => Right - Left;

    /// <summary>Bottom − top.</summary>
    public int Height => Bottom - Top;

    /// <summary>Reads a rectangle at the start of <paramref name="bytes"/>.</summary>
    /// <param name="bytes">At least 8 bytes.</param>
    public static PictRect Read(ReadOnlySpan<byte> bytes) => new(
        BinaryPrimitives.ReadInt16BigEndian(bytes),
        BinaryPrimitives.ReadInt16BigEndian(bytes[2..]),
        BinaryPrimitives.ReadInt16BigEndian(bytes[4..]),
        BinaryPrimitives.ReadInt16BigEndian(bytes[6..]));

    /// <summary>Appends the stored form.</summary>
    /// <param name="output">Where the 8 bytes go.</param>
    public void WriteTo(List<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        PictWriter.I16(output, Top);
        PictWriter.I16(output, Left);
        PictWriter.I16(output, Bottom);
        PictWriter.I16(output, Right);
    }

    /// <inheritdoc/>
    public override string ToString() => $"({Top},{Left},{Bottom},{Right})";
}

/// <summary>One ColorSpec of a ColorTable: a value and three 16-bit components.</summary>
/// <param name="Value">The entry's pixel value (ignored when the table is a device table).</param>
/// <param name="Red">Red, 0..65535.</param>
/// <param name="Green">Green, 0..65535.</param>
/// <param name="Blue">Blue, 0..65535.</param>
public readonly record struct PictColorEntry(ushort Value, ushort Red, ushort Green, ushort Blue);

/// <summary>
/// A QuickDraw ColorTable (<c>CTabRec</c>) — the palette embedded in an indexed PixMap and the body of a
/// <c>clut</c> resource (Inside Macintosh: Imaging With QuickDraw 4-104, `platform`).
/// </summary>
/// <remarks>
/// Stored as <c>ctSeed</c> u32, <c>ctFlags</c> u16, <c>ctSize</c> u16 (= entries − 1), then <c>ctSize +
/// 1</c> ColorSpecs of <c>value, red, green, blue</c> u16.  When <c>ctFlags</c> bit 15 is set the table
/// is a DEVICE table: entry <c>i</c> is pixel value <c>i</c> and the value fields are not consulted;
/// otherwise each entry names its pixel value (<c>parse_ctab</c>).
/// </remarks>
/// <param name="Seed">ctSeed.</param>
/// <param name="Flags">ctFlags.</param>
/// <param name="Entries">The ColorSpecs in stored order.</param>
public sealed record PictColorTable(uint Seed, ushort Flags, IReadOnlyList<PictColorEntry> Entries)
{
    /// <summary>Whether entry <c>i</c> is pixel value <c>i</c> (ctFlags bit 15).</summary>
    public bool IsDeviceTable => (Flags & 0x8000) != 0;

    /// <summary>The stored size in bytes.</summary>
    public int ByteLength => 8 + (8 * Entries.Count);

    /// <summary>Parses a table at the start of <paramref name="bytes"/>.</summary>
    /// <param name="bytes">The table and whatever follows it.</param>
    /// <exception cref="InvalidDataException">The table runs past the end.</exception>
    public static PictColorTable Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8)
        {
            throw new InvalidDataException($"a ColorTable header needs 8 bytes; {bytes.Length} are left");
        }

        uint seed = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]);
        int count = BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]) + 1;
        if (8 + (8 * count) > bytes.Length)
        {
            throw new InvalidDataException(
                $"a ColorTable of {count} entries needs {8 + (8 * count)} bytes; {bytes.Length} are left");
        }

        PictColorEntry[] entries = new PictColorEntry[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> spec = bytes.Slice(8 + (8 * i), 8);
            entries[i] = new PictColorEntry(
                BinaryPrimitives.ReadUInt16BigEndian(spec),
                BinaryPrimitives.ReadUInt16BigEndian(spec[2..]),
                BinaryPrimitives.ReadUInt16BigEndian(spec[4..]),
                BinaryPrimitives.ReadUInt16BigEndian(spec[6..]));
        }

        return new PictColorTable(seed, flags, entries);
    }

    /// <summary>Appends the stored form.</summary>
    /// <param name="output">Where the bytes go.</param>
    /// <exception cref="InvalidDataException">The table is empty (ctSize cannot say "no entries").</exception>
    public void WriteTo(List<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (Entries.Count is 0 or > 65536)
        {
            throw new InvalidDataException($"a ColorTable holds 1..65536 entries, not {Entries.Count}");
        }

        PictWriter.U32(output, Seed);
        PictWriter.U16(output, Flags);
        PictWriter.U16(output, (ushort)(Entries.Count - 1));
        foreach (PictColorEntry entry in Entries)
        {
            PictWriter.U16(output, entry.Value);
            PictWriter.U16(output, entry.Red);
            PictWriter.U16(output, entry.Green);
            PictWriter.U16(output, entry.Blue);
        }
    }

    /// <summary>
    /// The 8-bit colour each pixel value maps to (a component's high byte, as QuickDraw's 8-bit devices
    /// show it), keyed as the table says: by position for a device table, else by value (a later entry
    /// with the same value wins).
    /// </summary>
    public IReadOnlyDictionary<int, (byte R, byte G, byte B)> Lookup()
    {
        Dictionary<int, (byte R, byte G, byte B)> map = new Dictionary<int, (byte R, byte G, byte B)>();
        for (int i = 0; i < Entries.Count; i++)
        {
            PictColorEntry entry = Entries[i];
            map[IsDeviceTable ? i : entry.Value] =
                ((byte)(entry.Red >> 8), (byte)(entry.Green >> 8), (byte)(entry.Blue >> 8));
        }

        return map;
    }

    /// <summary>
    /// A flat RGB palette of <paramref name="size"/> entries for an indexed image of these pixel values;
    /// a value the table does not map is magenta, as the reference renderer draws it.
    /// </summary>
    /// <param name="size">How many entries (the pixel depth's range, 2..256).</param>
    public byte[] ToRgbPalette(int size)
    {
        IReadOnlyDictionary<int, (byte R, byte G, byte B)> map = Lookup();
        byte[] palette = new byte[size * 3];
        for (int i = 0; i < size; i++)
        {
            (byte r, byte g, byte b) = map.TryGetValue(i, out (byte R, byte G, byte B) hit) ? hit : ((byte)255, (byte)0, (byte)255);
            palette[i * 3] = r;
            palette[(i * 3) + 1] = g;
            palette[(i * 3) + 2] = b;
        }

        return palette;
    }
}

/// <summary>
/// A QuickDraw Region: <c>rgnSize</c> u16 (including itself), <c>rgnBBox</c>, then — for a region that
/// is not a plain rectangle — inversion-point scanlines (Inside Macintosh: Imaging With QuickDraw 2-7,
/// `platform`;
/// </summary>
public sealed class PictRegion
{
    private readonly Dictionary<int, (int From, int To)[]>? _rows;

    private PictRegion(byte[] bytes, PictRect boundingBox, Dictionary<int, (int From, int To)[]>? rows)
    {
        Bytes = bytes;
        BoundingBox = boundingBox;
        _rows = rows;
    }

    /// <summary>The region exactly as stored (its size word first).</summary>
    public byte[] Bytes { get; }

    /// <summary>rgnBBox.</summary>
    public PictRect BoundingBox { get; }

    /// <summary>Whether the region is its bounding box (rgnSize ≤ 10).</summary>
    public bool IsRectangular => _rows is null;

    /// <summary>
    /// Parses a region.  A point <c>(v, h)</c> is inside when an odd number of inversion points lie at or
    /// above-left of it; the scanline records accumulate as a symmetric difference of toggle columns.
    /// </summary>
    /// <param name="bytes">The region, exactly <c>rgnSize</c> bytes.</param>
    /// <exception cref="InvalidDataException">The region is shorter than its header.</exception>
    public static PictRegion Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 10)
        {
            throw new InvalidDataException($"a Region needs 10 header bytes; {bytes.Length} are left");
        }

        int size = BinaryPrimitives.ReadUInt16BigEndian(bytes);
        PictRect box = PictRect.Read(bytes[2..]);
        byte[] copy = bytes.ToArray();
        if (size <= 10)
        {
            return new PictRegion(copy, box, null);
        }

        List<(int V, List<int> Hs)> records = [];
        int position = 10;
        while (position + 2 <= bytes.Length)
        {
            int v = BinaryPrimitives.ReadInt16BigEndian(bytes[position..]);
            position += 2;
            if (v == 0x7FFF)
            {
                break;
            }

            List<int> hs = [];
            while (true)
            {
                if (position + 2 > bytes.Length)
                {
                    throw new InvalidDataException($"a Region scanline at +0x{position:X} runs past the region's end");
                }

                int h = BinaryPrimitives.ReadInt16BigEndian(bytes[position..]);
                position += 2;
                if (h == 0x7FFF)
                {
                    break;
                }

                hs.Add(h);
            }

            records.Add((v, hs));
        }

        Dictionary<int, (int From, int To)[]> rows = new Dictionary<int, (int From, int To)[]>();
        HashSet<int> toggles = [];
        for (int index = 0; index < records.Count; index++)
        {
            (int v, List<int> hs) = records[index];
            toggles.SymmetricExceptWith(hs);
            int next = index + 1 < records.Count ? records[index + 1].V : box.Bottom;
            int[] sorted = [.. toggles.Order()];
            List<(int From, int To)> runs = [];
            for (int k = 0; k + 1 < sorted.Length; k += 2)
            {
                runs.Add((sorted[k], sorted[k + 1]));
            }

            (int From, int To)[] runArray = [.. runs];
            for (int vv = v; vv < next; vv++)
            {
                rows[vv] = runArray;
            }
        }

        return new PictRegion(copy, box, rows);
    }

    /// <summary>Whether the point <c>(v, h)</c> is inside the region.</summary>
    /// <param name="v">The row.</param>
    /// <param name="h">The column.</param>
    public bool Contains(int v, int h)
    {
        if (v < BoundingBox.Top || v >= BoundingBox.Bottom || h < BoundingBox.Left || h >= BoundingBox.Right)
        {
            return false;
        }

        if (_rows is null)
        {
            return true;
        }

        if (!_rows.TryGetValue(v, out (int From, int To)[]? runs))
        {
            return false;
        }

        foreach ((int from, int to) in runs)
        {
            if (from <= h && h < to)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// The 36 bytes of a PixMap record that follow <c>rowBytes</c> and <c>bounds</c> in a bits opcode
/// (Inside Macintosh: Imaging With QuickDraw 4-46, `platform`).
/// </summary>
/// <param name="Version">pmVersion.</param>
/// <param name="PackType">packType: 0 default, 1 unpacked, 2 32-bit pad dropped, 3 word runs, 4 component planes.</param>
/// <param name="PackSize">packSize.</param>
/// <param name="HorizontalResolution">hRes, Fixed 16.16 as stored.</param>
/// <param name="VerticalResolution">vRes, Fixed 16.16 as stored.</param>
/// <param name="PixelType">pixelType: 0 indexed, 16 RGB direct.</param>
/// <param name="PixelSize">pixelSize, bits per pixel.</param>
/// <param name="ComponentCount">cmpCount.</param>
/// <param name="ComponentSize">cmpSize.</param>
/// <param name="PlaneBytes">planeBytes.</param>
/// <param name="Table">pmTable (a handle; meaningless in a picture).</param>
/// <param name="Reserved">pmReserved.</param>
public readonly record struct PictPixMapHeader(
    ushort Version,
    ushort PackType,
    uint PackSize,
    uint HorizontalResolution,
    uint VerticalResolution,
    ushort PixelType,
    ushort PixelSize,
    ushort ComponentCount,
    ushort ComponentSize,
    uint PlaneBytes,
    uint Table,
    uint Reserved)
{
    /// <summary>The stored size in bytes.</summary>
    public const int Size = 36;

    /// <summary>Reads the 36 bytes at the start of <paramref name="bytes"/>.</summary>
    /// <param name="bytes">At least 36 bytes.</param>
    public static PictPixMapHeader Read(ReadOnlySpan<byte> bytes) => new(
        BinaryPrimitives.ReadUInt16BigEndian(bytes),
        BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]),
        BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]),
        BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]),
        BinaryPrimitives.ReadUInt32BigEndian(bytes[12..]),
        BinaryPrimitives.ReadUInt16BigEndian(bytes[16..]),
        BinaryPrimitives.ReadUInt16BigEndian(bytes[18..]),
        BinaryPrimitives.ReadUInt16BigEndian(bytes[20..]),
        BinaryPrimitives.ReadUInt16BigEndian(bytes[22..]),
        BinaryPrimitives.ReadUInt32BigEndian(bytes[24..]),
        BinaryPrimitives.ReadUInt32BigEndian(bytes[28..]),
        BinaryPrimitives.ReadUInt32BigEndian(bytes[32..]));

    /// <summary>Appends the stored form.</summary>
    /// <param name="output">Where the 36 bytes go.</param>
    public void WriteTo(List<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        PictWriter.U16(output, Version);
        PictWriter.U16(output, PackType);
        PictWriter.U32(output, PackSize);
        PictWriter.U32(output, HorizontalResolution);
        PictWriter.U32(output, VerticalResolution);
        PictWriter.U16(output, PixelType);
        PictWriter.U16(output, PixelSize);
        PictWriter.U16(output, ComponentCount);
        PictWriter.U16(output, ComponentSize);
        PictWriter.U32(output, PlaneBytes);
        PictWriter.U32(output, Table);
        PictWriter.U32(output, Reserved);
    }
}

/// <summary>How a bits opcode stores its pixel rows.</summary>
public enum PictPacking
{
    /// <summary>Rows stored as they are (<c>rowBytes</c> &lt; 8, a BitsRect/BitsRgn, or <c>packType</c> 1).</summary>
    Unpacked,

    /// <summary>Each row = a byte count (u8, or u16 when rowBytes &gt; 250) + byte PackBits.</summary>
    PackBits,

    /// <summary><c>packType</c> 3: count + PackBits over 16-bit words.</summary>
    PackBitsWords,

    /// <summary><c>packType</c> 4: count + byte PackBits over component planes.</summary>
    PackBitsPlanes,

    /// <summary><c>packType</c> 2: 32-bit pixels with the pad byte dropped, unpacked.</summary>
    Direct24,
}

/// <summary>
/// One opcode of a picture, in stored order.  A bits opcode points at its <see cref="PictBitmap"/>; every
/// other opcode keeps its data bytes.
/// </summary>
/// <param name="Offset">Where the opcode starts in the body (after any alignment pad).</param>
/// <param name="Opcode">The opcode (one byte in a v1 picture, a word in v2).</param>
/// <param name="Data">The opcode's data bytes (empty for a bits opcode, whose data is its bitmap).</param>
/// <param name="BitmapIndex">The bitmap this opcode draws, for a bits opcode.</param>
/// <param name="PadByte">
/// The alignment byte a v2 picture skipped before this opcode (every v2 opcode starts word-aligned), or
/// null when there was none.
/// </param>
public sealed record PictOp(int Offset, int Opcode, byte[] Data, int? BitmapIndex = null, byte? PadByte = null)
{
    /// <summary>Whether this is one of the bits opcodes 0x90/0x91/0x98/0x99/0x9A/0x9B.</summary>
    public bool IsBits => BitmapIndex is not null;
}

/// <summary>One bits opcode's record: its header fields and its pixel rows.</summary>
/// <remarks>
/// Layout (Imaging With QuickDraw App. A, `platform`): <c>[baseAddr u32 — DirectBits only]</c>,
/// <c>rowBytes</c> u16 (bit 15 = PixMap), <c>bounds</c>, <c>[PixMap 36 B]</c>,
/// <c>[ColorTable — indexed PixMap]</c>, <c>srcRect</c>, <c>dstRect</c>, <c>mode</c> u16,
/// <c>[maskRgn — the Rgn variants]</c>, pixel data.
/// </remarks>
public sealed class PictBitmap
{
    /// <summary>The bits opcode (0x90, 0x91, 0x98, 0x99, 0x9A, 0x9B).</summary>
    public required int Opcode { get; init; }

    /// <summary>DirectBits' baseAddr (always 0x000000FF in practice), or null for the other opcodes.</summary>
    public uint? BaseAddress { get; init; }

    /// <summary>The rowBytes word as stored, flag bits included.</summary>
    public required ushort RowBytesWord { get; init; }

    /// <summary>The row length in bytes (the word's low 14 bits).</summary>
    public int RowBytes => RowBytesWord & 0x3FFF;

    /// <summary>Whether the record is a PixMap (rowBytes bit 15, or any DirectBits).</summary>
    public bool IsPixMap => (RowBytesWord & 0x8000) != 0 || IsDirect;

    /// <summary>Whether the opcode is DirectBitsRect/Rgn.</summary>
    public bool IsDirect => Opcode is 0x9A or 0x9B;

    /// <summary>Whether the opcode carries a mask region.</summary>
    public bool HasRegion => Opcode is 0x91 or 0x99 or 0x9B;

    /// <summary>The bitmap's bounds: its rows and columns in picture coordinates.</summary>
    public required PictRect Bounds { get; init; }

    /// <summary>The PixMap fields, or null for a 1-bit BitMap.</summary>
    public PictPixMapHeader? PixMap { get; init; }

    /// <summary>The embedded ColorTable of an indexed PixMap, or null.</summary>
    public PictColorTable? ColorTable { get; init; }

    /// <summary>srcRect.</summary>
    public required PictRect SourceRect { get; init; }

    /// <summary>dstRect.</summary>
    public required PictRect DestinationRect { get; init; }

    /// <summary>The transfer mode.</summary>
    public required ushort Mode { get; init; }

    /// <summary>The mask region of a Rgn opcode, or null.</summary>
    public PictRegion? Region { get; init; }

    /// <summary>Bits per pixel: the PixMap's pixelSize, 1 for a BitMap.</summary>
    public int PixelSize => PixMap?.PixelSize ?? 1;

    /// <summary>The PixMap's packType, 0 for a BitMap.</summary>
    public int PackType => PixMap?.PackType ?? 0;

    /// <summary>How the rows are stored.</summary>
    public PictPacking Packing => PackingOf(Opcode, RowBytes, PackType);

    /// <summary>Whether each stored row starts with a u16 byte count rather than a u8.</summary>
    public bool WordCounts => RowBytes > 250;

    /// <summary>Whether the pixels are palette indices (not DirectBits, not 16/32-bit).</summary>
    public bool IsIndexed => !IsDirect && PixelSize is not (16 or 32);

    /// <summary>The number of pixel rows (bounds height).</summary>
    public int RowCount => Math.Max(0, Bounds.Height);

    /// <summary>
    /// The rows as stored, one per bounds row: for a packed bitmap the packet bytes WITHOUT the count;
    /// for an unpacked one the row bytes.
    /// </summary>
    public required IReadOnlyList<byte[]> StoredRows { get; init; }

    /// <summary>The rows expanded, one per bounds row (what PackBits produced from each stored row).</summary>
    public required IReadOnlyList<byte[]> Rows { get; init; }

    /// <summary>Where the opcode starts in the body.</summary>
    public int Offset { get; init; }

    /// <summary>Where the pixel data starts in the body.</summary>
    public int DataOffset { get; init; }

    /// <summary>How many bytes the pixel data occupies.</summary>
    public int DataLength { get; init; }

    /// <summary>The packing rule of a bits opcode, as the reference decoder applies it.</summary>
    /// <param name="opcode">The bits opcode.</param>
    /// <param name="rowBytes">The row length.</param>
    /// <param name="packType">The PixMap's packType (0 for a BitMap).</param>
    public static PictPacking PackingOf(int opcode, int rowBytes, int packType)
    {
        if (rowBytes < 8 || opcode is 0x90 or 0x91 || packType == 1)
        {
            return PictPacking.Unpacked;
        }

        return packType switch
        {
            2 => PictPacking.Direct24,
            3 => PictPacking.PackBitsWords,
            4 => PictPacking.PackBitsPlanes,
            _ => PictPacking.PackBits,
        };
    }

    /// <summary>
    /// The pixel values of one expanded row (indices for an indexed bitmap), <see cref="Bounds"/> wide; a
    /// pixel past the row's bytes reads 0.  Only 1/2/4/8-bit indexed rows are split here.
    /// </summary>
    /// <param name="row">An expanded row.</param>
    /// <exception cref="NotSupportedException">The bitmap is not 1/2/4/8-bit indexed.</exception>
    public byte[] RowToIndices(ReadOnlySpan<byte> row)
    {
        int bits = PixelSize;
        if (!IsIndexed || bits is not (1 or 2 or 4 or 8))
        {
            throw new NotSupportedException($"a {bits}-bit {(IsDirect ? "direct" : "indexed")} row is not split into indices");
        }

        int width = Math.Max(0, Bounds.Width);
        int perByte = 8 / bits;
        int mask = (1 << bits) - 1;
        byte[] pixels = new byte[width];
        for (int x = 0; x < width; x++)
        {
            int at = x / perByte;
            int value = at < row.Length ? row[at] : 0;
            int shift = 8 - (bits * ((x % perByte) + 1));
            pixels[x] = (byte)((value >> shift) & mask);
        }

        return pixels;
    }

    /// <summary>
    /// The row bytes a row of indices packs into: <see cref="RowBytes"/> long, pixels most-significant
    /// first, every bit past the last pixel zero.
    /// </summary>
    /// <param name="indices">The row's pixel values, <see cref="Bounds"/> wide.</param>
    /// <exception cref="NotSupportedException">The bitmap is not 1/2/4/8-bit indexed.</exception>
    public byte[] IndicesToRow(ReadOnlySpan<byte> indices)
    {
        int bits = PixelSize;
        if (!IsIndexed || bits is not (1 or 2 or 4 or 8))
        {
            throw new NotSupportedException($"a {bits}-bit {(IsDirect ? "direct" : "indexed")} row is not packed from indices");
        }

        int perByte = 8 / bits;
        int mask = (1 << bits) - 1;
        byte[] row = new byte[RowBytes];
        for (int x = 0; x < indices.Length; x++)
        {
            int at = x / perByte;
            if (at >= row.Length)
            {
                break;
            }

            int shift = 8 - (bits * ((x % perByte) + 1));
            row[at] |= (byte)((indices[x] & mask) << shift);
        }

        return row;
    }
}

/// <summary>A parsed QuickDraw picture (a <c>PICT</c> resource body).</summary>
/// <remarks>
/// Body layout (Imaging With QuickDraw App. A, `platform`): <c>picSize</c> u16 (low 16 bits only —
/// unreliable past 64 KB), <c>picFrame</c>, then the version opcode (v1 <c>11 01</c>, v2
/// <c>00 11 02 FF</c>) and the opcode stream up to <c>OpEndPic</c>.  <see cref="Ops"/> starts AFTER the
/// version opcode and ends WITH <c>OpEndPic</c>; whatever follows it is <see cref="Trailing"/>.
/// </remarks>
public sealed class PictImage
{
    /// <summary>1 or 2.</summary>
    public required int Version { get; init; }

    /// <summary>picSize as stored.</summary>
    public required ushort PicSize { get; init; }

    /// <summary>picFrame.</summary>
    public required PictRect Frame { get; init; }

    /// <summary>The frame's width.</summary>
    public int Width => Frame.Width;

    /// <summary>The frame's height.</summary>
    public int Height => Frame.Height;

    /// <summary>Every opcode after the version opcode, OpEndPic included.</summary>
    public required IReadOnlyList<PictOp> Ops { get; init; }

    /// <summary>The bits opcodes' records, in stored order.</summary>
    public required IReadOnlyList<PictBitmap> Bitmaps { get; init; }

    /// <summary>Bytes after OpEndPic (none in the Mac edition).</summary>
    public byte[] Trailing { get; init; } = [];

    /// <summary>Renders the picture (the reference renderer's rules; see <see cref="PictRenderer"/>).</summary>
    public RenderedPicture Render() => PictRenderer.Render(this);
}

/// <summary>A rendered picture: frame-sized straight RGBA, uncovered pixels transparent white.</summary>
/// <param name="Width">Pixels per row.</param>
/// <param name="Height">Rows.</param>
/// <param name="Rgba">Four bytes per pixel, row-major.</param>
public sealed record RenderedPicture(int Width, int Height, byte[] Rgba);

/// <summary>Big-endian appends shared by the PICT and instrument writers.</summary>
internal static class PictWriter
{
    public static void U16(List<byte> output, ushort value)
    {
        output.Add((byte)(value >> 8));
        output.Add((byte)value);
    }

    public static void I16(List<byte> output, short value) => U16(output, unchecked((ushort)value));

    public static void U32(List<byte> output, uint value)
    {
        output.Add((byte)(value >> 24));
        output.Add((byte)(value >> 16));
        output.Add((byte)(value >> 8));
        output.Add((byte)value);
    }

    public static void I32(List<byte> output, int value) => U32(output, unchecked((uint)value));
}
