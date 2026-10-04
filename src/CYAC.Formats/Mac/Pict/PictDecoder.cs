using System.Buffers.Binary;

namespace CYAC.Formats.Mac.Pict;

/// <summary>
/// Parses a QuickDraw picture — a <c>PICT</c> resource body, version 1 or 2 — into its opcode stream and
/// bitmaps.
/// </summary>
/// <remarks>
/// <para>
/// Behaviour reference: <c>Pict._parse</c> / <c>_bits</c> / <c>v_len_table</c> (every one of the Mac
/// edition's 176 pictures walks to <c>OpEndPic</c> exactly at the resource end).  Format: Inside
/// Macintosh: Imaging With QuickDraw App. A "Picture Opcodes", `platform`.
/// </para>
/// <para>
/// A v1 picture has one-byte opcodes, byte-aligned; a v2 picture two-byte opcodes, each starting
/// word-aligned relative to body +0 (the alignment byte is recorded on the opcode so a re-encode can put
/// it back).  Opcodes the renderer does not draw are skipped by the generic length table; an opcode whose
/// length cannot be known ends the walk with <see cref="InvalidDataException"/>, as does a walk that
/// never meets <c>OpEndPic</c>.
/// </para>
/// </remarks>
public static class PictDecoder
{
    /// <summary>The v2 version opcode bytes at body +10: <c>00 11 02 FF</c>.</summary>
    public static ReadOnlySpan<byte> Version2Marker => [0x00, 0x11, 0x02, 0xFF];

    /// <summary>The v1 version opcode bytes at body +10: <c>11 01</c>.</summary>
    public static ReadOnlySpan<byte> Version1Marker => [0x11, 0x01];

    /// <summary>Whether the bytes carry a picture header this decoder recognises.</summary>
    /// <param name="body">The candidate body.</param>
    public static bool Looks(ReadOnlySpan<byte> body) =>
        body.Length >= 14 && (body.Slice(10, 2).SequenceEqual(Version1Marker) || body.Slice(10, 4).SequenceEqual(Version2Marker));

    /// <summary>Parses a picture body.</summary>
    /// <param name="body">The <c>PICT</c> resource body.</param>
    /// <exception cref="InvalidDataException">
    /// No version opcode at +10, an opcode of unknown length, data past the end, or no <c>OpEndPic</c>;
    /// the message names the offset.
    /// </exception>
    public static PictImage Parse(ReadOnlyMemory<byte> body)
    {
        ReadOnlySpan<byte> b = body.Span;
        if (b.Length < 12)
        {
            throw new InvalidDataException($"a picture needs at least 12 bytes; this one has {b.Length}");
        }

        int version;
        int position;
        if (b.Slice(10, 2).SequenceEqual(Version1Marker))
        {
            version = 1;
            position = 12;
        }
        else if (b.Length >= 14 && b.Slice(10, 4).SequenceEqual(Version2Marker))
        {
            version = 2;
            position = 14;
        }
        else
        {
            throw new InvalidDataException("no version opcode at +0xA (expected 11 01 or 00 11 02 FF)");
        }

        bool v2 = version == 2;
        List<PictOp> ops = [];
        List<PictBitmap> bitmaps = [];
        while (true)
        {
            byte? pad = null;
            if (v2 && (position & 1) != 0)
            {
                if (position >= b.Length)
                {
                    throw new InvalidDataException($"the opcode walk ran off the end at +0x{position:X} without OpEndPic");
                }

                pad = b[position];
                position++;
            }

            if (position >= b.Length)
            {
                throw new InvalidDataException($"the opcode walk ran off the end at +0x{position:X} without OpEndPic");
            }

            int start = position;
            int opcode;
            if (v2)
            {
                Need(b, position, 2, "an opcode");
                opcode = BinaryPrimitives.ReadUInt16BigEndian(b[position..]);
                position += 2;
            }
            else
            {
                Need(b, position, 1, "an opcode");
                opcode = b[position];
                position += 1;
            }

            if (opcode == 0xFF)
            {
                ops.Add(new PictOp(start, opcode, [], null, pad));
                return new PictImage
                {
                    Version = version,
                    PicSize = BinaryPrimitives.ReadUInt16BigEndian(b),
                    Frame = PictRect.Read(b[2..]),
                    Ops = ops,
                    Bitmaps = bitmaps,
                    Trailing = b[position..].ToArray(),
                };
            }

            if (opcode is 0x90 or 0x91 or 0x98 or 0x99 or 0x9A or 0x9B)
            {
                PictBitmap bitmap = ParseBits(b, opcode, start, ref position);
                ops.Add(new PictOp(start, opcode, [], bitmaps.Count, pad));
                bitmaps.Add(bitmap);
                continue;
            }

            int length = DataLength(opcode, b, position, v2)
                ?? throw new InvalidDataException($"unknown opcode 0x{opcode:X} at +0x{start:X}");
            Need(b, position, length, $"opcode 0x{opcode:X}'s {length} data bytes");
            ops.Add(new PictOp(start, opcode, b.Slice(position, length).ToArray(), null, pad));
            position += length;
        }
    }

    /// <summary>
    /// The data length of a non-bits opcode whose data starts at <paramref name="position"/>, or null when
    /// it cannot be known (<c>v_len_table</c> in the reference).
    /// </summary>
    /// <param name="opcode">The opcode.</param>
    /// <param name="b">The body.</param>
    /// <param name="position">Where the opcode's data starts.</param>
    /// <param name="v2">Whether the picture is version 2.</param>
    public static int? DataLength(int opcode, ReadOnlySpan<byte> b, int position, bool v2)
    {
        switch (opcode)
        {
            case 0x00: case 0x17: case 0x18: case 0x19: case 0x1C: case 0x1E:
                return 0;
            case 0x04:
                return 1;
            case 0x03: case 0x05: case 0x08: case 0x0D: case 0x15: case 0x16: case 0x23: case 0xA0:
                return 2;
            case 0x06: case 0x07: case 0x0B: case 0x0C: case 0x0E: case 0x0F: case 0x21:
                return 4;
            case 0x1A: case 0x1B: case 0x1D: case 0x1F: case 0x22:
                return 6;
            case 0x02: case 0x09: case 0x0A: case 0x10: case 0x20:
                return 8;
            case 0x11:
                return v2 ? 2 : 1;
        }

        if (opcode == 0x01 || opcode is >= 0x70 and <= 0x77 || opcode is >= 0x80 and <= 0x87)
        {
            return U16At(b, position);   // region / polygon: the size word counts itself
        }

        if (opcode == 0x28)
        {
            return position + 4 < b.Length ? 5 + b[position + 4] : null;
        }

        if (opcode is 0x29 or 0x2A)
        {
            return position + 1 < b.Length ? 2 + b[position + 1] : null;
        }

        if (opcode == 0x2B)
        {
            return position + 2 < b.Length ? 3 + b[position + 2] : null;
        }

        if (opcode is >= 0x24 and <= 0x27 or >= 0x2C and <= 0x2F or >= 0x92 and <= 0x97 or >= 0x9C and <= 0x9F or >= 0xA2 and <= 0xAF)
        {
            return U16At(b, position) is { } n ? 2 + n : null;
        }

        if (opcode is >= 0x30 and <= 0x37 or >= 0x40 and <= 0x47 or >= 0x50 and <= 0x57)
        {
            return 8;
        }

        if (opcode is >= 0x38 and <= 0x3F or >= 0x48 and <= 0x4F or >= 0x58 and <= 0x5F or >= 0x78 and <= 0x7F
            or >= 0x88 and <= 0x8F or >= 0xB0 and <= 0xCF)
        {
            return 0;
        }

        if (opcode is >= 0x60 and <= 0x67)
        {
            return 12;
        }

        if (opcode is >= 0x68 and <= 0x6F)
        {
            return 4;
        }

        if (opcode == 0xA1)
        {
            return U16At(b, position + 2) is { } n ? 4 + n : null;
        }

        if (opcode is >= 0xD0 and <= 0xFE)
        {
            return U32At(b, position) is { } n and <= int.MaxValue - 4 ? 4 + (int)n : null;
        }

        if (v2)
        {
            if (opcode == 0x0C00)
            {
                return 24;
            }

            if (opcode is >= 0x0100 and <= 0x7FFF)
            {
                return (opcode >> 8) * 2;
            }

            if (opcode is >= 0x8000 and <= 0x80FF)
            {
                return 0;
            }

            if (opcode >= 0x8100)
            {
                return U32At(b, position) is { } n and <= int.MaxValue - 4 ? 4 + (int)n : null;
            }
        }

        return null;
    }

    private static PictBitmap ParseBits(ReadOnlySpan<byte> b, int opcode, int start, ref int position)
    {
        bool direct = opcode is 0x9A or 0x9B;
        uint? baseAddress = null;
        if (direct)
        {
            Need(b, position, 4, "DirectBits' baseAddr");
            baseAddress = BinaryPrimitives.ReadUInt32BigEndian(b[position..]);
            position += 4;
        }

        Need(b, position, 2 + PictRect.Size, "rowBytes and bounds");
        ushort rowBytesWord = BinaryPrimitives.ReadUInt16BigEndian(b[position..]);
        PictRect bounds = PictRect.Read(b[(position + 2)..]);
        position += 2 + PictRect.Size;

        bool pixMap = (rowBytesWord & 0x8000) != 0 || direct;
        PictPixMapHeader? header = null;
        PictColorTable? table = null;
        if (pixMap)
        {
            Need(b, position, PictPixMapHeader.Size, "the PixMap fields");
            header = PictPixMapHeader.Read(b[position..]);
            position += PictPixMapHeader.Size;
            if (!direct)
            {
                table = PictColorTable.Parse(b[position..]);
                position += table.ByteLength;
            }
        }

        Need(b, position, (2 * PictRect.Size) + 2, "srcRect, dstRect and mode");
        PictRect source = PictRect.Read(b[position..]);
        PictRect destination = PictRect.Read(b[(position + PictRect.Size)..]);
        ushort mode = BinaryPrimitives.ReadUInt16BigEndian(b[(position + (2 * PictRect.Size))..]);
        position += (2 * PictRect.Size) + 2;

        PictRegion? region = null;
        if (opcode is 0x91 or 0x99 or 0x9B)
        {
            Need(b, position, 2, "the mask region's size");
            int regionSize = BinaryPrimitives.ReadUInt16BigEndian(b[position..]);
            Need(b, position, regionSize, "the mask region");
            region = PictRegion.Parse(b.Slice(position, regionSize));
            position += regionSize;
        }

        int rowBytes = rowBytesWord & 0x3FFF;
        int rows = Math.Max(0, bounds.Height);
        int width = Math.Max(0, bounds.Width);
        PictPacking packing = PictBitmap.PackingOf(opcode, rowBytes, header?.PackType ?? 0);
        int dataOffset = position;
        List<byte[]> stored = new List<byte[]>(rows);
        List<byte[]> expanded = new List<byte[]>(rows);
        for (int y = 0; y < rows; y++)
        {
            switch (packing)
            {
                case PictPacking.Unpacked:
                {
                    Need(b, position, rowBytes, $"row {y}");
                    byte[] row = b.Slice(position, rowBytes).ToArray();
                    stored.Add(row);
                    expanded.Add(row);
                    position += rowBytes;
                    break;
                }

                case PictPacking.Direct24:
                {
                    Need(b, position, 3 * width, $"row {y}");
                    byte[] row = b.Slice(position, 3 * width).ToArray();
                    stored.Add(row);
                    expanded.Add(row);
                    position += 3 * width;
                    break;
                }

                default:
                {
                    int count;
                    if (rowBytes > 250)
                    {
                        Need(b, position, 2, $"row {y}'s byte count");
                        count = BinaryPrimitives.ReadUInt16BigEndian(b[position..]);
                        position += 2;
                    }
                    else
                    {
                        Need(b, position, 1, $"row {y}'s byte count");
                        count = b[position];
                        position += 1;
                    }

                    Need(b, position, count, $"row {y}'s {count} packed bytes");
                    ReadOnlySpan<byte> packed = b.Slice(position, count);
                    int wanted = packing == PictPacking.PackBitsPlanes
                        ? width * (header?.ComponentCount ?? 3)
                        : rowBytes;
                    stored.Add(packed.ToArray());
                    expanded.Add(PackBits.Decode(packed, wanted, packing == PictPacking.PackBitsWords));
                    position += count;
                    break;
                }
            }
        }

        return new PictBitmap
        {
            Opcode = opcode,
            BaseAddress = baseAddress,
            RowBytesWord = rowBytesWord,
            Bounds = bounds,
            PixMap = header,
            ColorTable = table,
            SourceRect = source,
            DestinationRect = destination,
            Mode = mode,
            Region = region,
            StoredRows = stored,
            Rows = expanded,
            Offset = start,
            DataOffset = dataOffset,
            DataLength = position - dataOffset,
        };
    }

    private static void Need(ReadOnlySpan<byte> b, int position, int count, string what)
    {
        if (count < 0 || position < 0 || (long)position + count > b.Length)
        {
            throw new InvalidDataException($"{what} at +0x{position:X} runs past the picture's end (0x{b.Length:X})");
        }
    }

    private static int? U16At(ReadOnlySpan<byte> b, int position) =>
        position >= 0 && position + 2 <= b.Length ? BinaryPrimitives.ReadUInt16BigEndian(b[position..]) : null;

    private static uint? U32At(ReadOnlySpan<byte> b, int position) =>
        position >= 0 && position + 4 <= b.Length ? BinaryPrimitives.ReadUInt32BigEndian(b[position..]) : null;
}
