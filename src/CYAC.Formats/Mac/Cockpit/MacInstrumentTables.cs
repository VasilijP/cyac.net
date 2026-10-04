using System.Buffers.Binary;
using CYAC.Formats.Mac.Pict;

namespace CYAC.Formats.Mac.Cockpit;

/// <summary>
/// One 62-byte record of a Mac <c>dial</c> resource, with the field names of the application's own
/// <c>TMPL 132 'dial'</c> (`external:mac`).
/// </summary>
/// <remarks>
/// The record is the DOS 72-byte <c>s_dial_instrument_record</c> minus its 10-byte backing-store
/// descriptor, byte-swapped: the TMPL labels are the original source names of the DOS fields
/// (<c>DIAL_FMT</c>).  Offsets are within the record.
/// </remarks>
public sealed record MacDialRecord
{
    /// <summary>The stored size in bytes.</summary>
    public const int Size = 62;

    /// <summary>+0x00 Box.x Box.y Box.w Box.h (i16 × 4).</summary>
    public required short[] Box { get; init; }

    /// <summary>+0x08 xcenter, ycenter — the needle pivot.</summary>
    public required short[] Center { get; init; }

    /// <summary>+0x0C color1.</summary>
    public required byte Color1 { get; init; }

    /// <summary>+0x0D color2.</summary>
    public required byte Color2 { get; init; }

    /// <summary>+0x0E minValue.</summary>
    public required short MinValue { get; init; }

    /// <summary>+0x10 maxValue.</summary>
    public required short MaxValue { get; init; }

    /// <summary>+0x12 positionZero.</summary>
    public required short PositionZero { get; init; }

    /// <summary>+0x14 # needles.</summary>
    public required short Needles { get; init; }

    /// <summary>+0x16 currentpos1 (runtime; i32).</summary>
    public required int CurrentPos1 { get; init; }

    /// <summary>+0x1A currentpos2 (runtime; i32).</summary>
    public required int CurrentPos2 { get; init; }

    /// <summary>+0x1E radius.</summary>
    public required short Radius { get; init; }

    /// <summary>+0x20 SaveBox (Rect: t, l, b, r; runtime).</summary>
    public required short[] SaveBox { get; init; }

    /// <summary>+0x28 otherSaveBox (Rect; runtime).</summary>
    public required short[] OtherSaveBox { get; init; }

    /// <summary>+0x30 backgroundProc (u32; runtime).</summary>
    public required uint BackgroundProc { get; init; }

    /// <summary>+0x34 updateRate.</summary>
    public required short UpdateRate { get; init; }

    /// <summary>+0x36 nextUpdate (i32; runtime).</summary>
    public required int NextUpdate { get; init; }

    /// <summary>+0x3A updateFromOtherPage.</summary>
    public required byte UpdateFromOtherPage { get; init; }

    /// <summary>+0x3B used.</summary>
    public required byte Used { get; init; }

    /// <summary>+0x3C reverse.</summary>
    public required byte Reverse { get; init; }

    /// <summary>+0x3D ozone (the one field with Mac-only content).</summary>
    public required byte Ozone { get; init; }

    /// <summary>Reads a record.</summary>
    /// <param name="bytes">At least <see cref="Size"/> bytes.</param>
    public static MacDialRecord Read(ReadOnlySpan<byte> bytes) => new()
    {
        Box = [I16(bytes, 0x00), I16(bytes, 0x02), I16(bytes, 0x04), I16(bytes, 0x06)],
        Center = [I16(bytes, 0x08), I16(bytes, 0x0A)],
        Color1 = bytes[0x0C],
        Color2 = bytes[0x0D],
        MinValue = I16(bytes, 0x0E),
        MaxValue = I16(bytes, 0x10),
        PositionZero = I16(bytes, 0x12),
        Needles = I16(bytes, 0x14),
        CurrentPos1 = BinaryPrimitives.ReadInt32BigEndian(bytes[0x16..]),
        CurrentPos2 = BinaryPrimitives.ReadInt32BigEndian(bytes[0x1A..]),
        Radius = I16(bytes, 0x1E),
        SaveBox = [I16(bytes, 0x20), I16(bytes, 0x22), I16(bytes, 0x24), I16(bytes, 0x26)],
        OtherSaveBox = [I16(bytes, 0x28), I16(bytes, 0x2A), I16(bytes, 0x2C), I16(bytes, 0x2E)],
        BackgroundProc = BinaryPrimitives.ReadUInt32BigEndian(bytes[0x30..]),
        UpdateRate = I16(bytes, 0x34),
        NextUpdate = BinaryPrimitives.ReadInt32BigEndian(bytes[0x36..]),
        UpdateFromOtherPage = bytes[0x3A],
        Used = bytes[0x3B],
        Reverse = bytes[0x3C],
        Ozone = bytes[0x3D],
    };

    /// <summary>Appends the stored form.</summary>
    /// <param name="output">Where the 62 bytes go.</param>
    /// <exception cref="InvalidDataException">An array field has the wrong length.</exception>
    public void WriteTo(List<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        Shorts(output, Box, 4, "Box");
        Shorts(output, Center, 2, "center");
        output.Add(Color1);
        output.Add(Color2);
        PictWriter.I16(output, MinValue);
        PictWriter.I16(output, MaxValue);
        PictWriter.I16(output, PositionZero);
        PictWriter.I16(output, Needles);
        PictWriter.I32(output, CurrentPos1);
        PictWriter.I32(output, CurrentPos2);
        PictWriter.I16(output, Radius);
        Shorts(output, SaveBox, 4, "SaveBox");
        Shorts(output, OtherSaveBox, 4, "otherSaveBox");
        PictWriter.U32(output, BackgroundProc);
        PictWriter.I16(output, UpdateRate);
        PictWriter.I32(output, NextUpdate);
        output.Add(UpdateFromOtherPage);
        output.Add(Used);
        output.Add(Reverse);
        output.Add(Ozone);
    }

    private static short I16(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadInt16BigEndian(bytes[at..]);

    private static void Shorts(List<byte> output, short[] values, int count, string name)
    {
        if (values.Length != count)
        {
            throw new InvalidDataException($"dial field {name} has {values.Length} values, not {count}");
        }

        foreach (short value in values)
        {
            PictWriter.I16(output, value);
        }
    }
}

/// <summary>
/// A Mac <c>dial</c> resource (<c>1000 + i</c> per aircraft): <c>u16 count</c> then <c>count</c>
/// <see cref="MacDialRecord"/>s.
/// </summary>
public static class MacDialTable
{
    /// <summary>Parses a <c>dial</c> body.</summary>
    /// <param name="body">The resource body.</param>
    /// <exception cref="InvalidDataException">The length is not <c>2 + 62 × count</c>.</exception>
    public static IReadOnlyList<MacDialRecord> Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length < 2)
        {
            throw new InvalidDataException($"a dial table needs its count word; the body is {body.Length} B");
        }

        int count = BinaryPrimitives.ReadUInt16BigEndian(body);
        if (body.Length != 2 + (MacDialRecord.Size * count))
        {
            throw new InvalidDataException(
                $"a dial table of {count} records is {2 + (MacDialRecord.Size * count)} B; this one is {body.Length} B");
        }

        MacDialRecord[] records = new MacDialRecord[count];
        for (int i = 0; i < count; i++)
        {
            records[i] = MacDialRecord.Read(body.Slice(2 + (MacDialRecord.Size * i), MacDialRecord.Size));
        }

        return records;
    }

    /// <summary>Writes a <c>dial</c> body.</summary>
    /// <param name="records">The records, in slot order.</param>
    public static byte[] Emit(IReadOnlyList<MacDialRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        List<byte> output = new List<byte>(2 + (MacDialRecord.Size * records.Count));
        PictWriter.U16(output, (ushort)records.Count);
        foreach (MacDialRecord record in records)
        {
            record.WriteTo(output);
        }

        return [.. output];
    }
}

/// <summary>
/// A Mac <c>box </c> resource (<c>1000 + k</c> per cockpit region: flap, brake, gear, ammo, horizon,
/// radar, rwr, compass, ecm): six aircraft × <c>(x, y, w, h)</c> i16 = 48 bytes (<c>TMPL 133</c>;
/// the DOS per-region per-aircraft rect tables, converted).
/// </summary>
public static class MacBoxTable
{
    /// <summary>The number of aircraft rects in one resource.</summary>
    public const int Aircraft = 6;

    /// <summary>The stored size in bytes.</summary>
    public const int Size = Aircraft * 8;

    /// <summary>The region each id offset names, in id order (<c>BOX_NAMES</c>).</summary>
    public static IReadOnlyList<string> RegionNames { get; } =
        ["flap", "brake", "gear", "ammo", "horizon", "radar", "rwr", "compass", "ecm"];

    /// <summary>Parses a <c>box </c> body.</summary>
    /// <param name="body">The resource body.</param>
    /// <exception cref="InvalidDataException">The body is not 48 bytes.</exception>
    public static IReadOnlyList<short[]> Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length != Size)
        {
            throw new InvalidDataException($"a box table is {Size} B; this one is {body.Length} B");
        }

        short[][] rects = new short[Aircraft][];
        for (int a = 0; a < Aircraft; a++)
        {
            rects[a] =
            [
                BinaryPrimitives.ReadInt16BigEndian(body[(8 * a)..]),
                BinaryPrimitives.ReadInt16BigEndian(body[((8 * a) + 2)..]),
                BinaryPrimitives.ReadInt16BigEndian(body[((8 * a) + 4)..]),
                BinaryPrimitives.ReadInt16BigEndian(body[((8 * a) + 6)..]),
            ];
        }

        return rects;
    }

    /// <summary>Writes a <c>box </c> body.</summary>
    /// <param name="rects">Six <c>(x, y, w, h)</c> rects in aircraft order.</param>
    /// <exception cref="InvalidDataException">Not six rects of four values.</exception>
    public static byte[] Emit(IReadOnlyList<short[]> rects)
    {
        ArgumentNullException.ThrowIfNull(rects);
        if (rects.Count != Aircraft || rects.Any(r => r.Length != 4))
        {
            throw new InvalidDataException($"a box table holds {Aircraft} rects of 4 values");
        }

        List<byte> output = new List<byte>(Size);
        foreach (short[] rect in rects)
        {
            foreach (short value in rect)
            {
                PictWriter.I16(output, value);
            }
        }

        return [.. output];
    }
}
