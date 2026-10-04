namespace CYAC.Formats.Mac.Pict;

/// <summary>
/// Writes a picture body back from its parsed skeleton — the inverse of <see cref="PictDecoder"/> — and
/// decides which rows the canonical packer cannot reproduce.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Encode"/> lays out exactly what the decoder read: the header, the version opcode, every
/// opcode with its data (and its alignment byte in a v2 picture), and each bitmap's header fields and
/// stored rows.  So <c>Encode(Parse(body)) == body</c> for any body the decoder accepts, and a caller
/// that REPLACES a bitmap's stored rows — with <see cref="CanonicalRow"/> of pixels it holds elsewhere —
/// gets the original back wherever the canonical packing is the one the picture used.
/// </para>
/// <para>
/// Where it is not (281 of 17,302 packed rows — a trailing pair stored as a repeat packet, the
/// Toolbox packer reading one byte past the row `(hypothesis)`, and 8 odd rows), and where a row's unused
/// pad bits are not zero, <see cref="Residue"/> names the row so the caller can carry its stored bytes
/// verbatim.
/// </para>
/// </remarks>
public static class PictEncoder
{
    /// <summary>Writes a picture body.</summary>
    /// <param name="picture">The skeleton: header, opcodes, bitmaps with their stored rows.</param>
    /// <exception cref="InvalidDataException">
    /// A bitmap's row count differs from its bounds, or a packed row is too long for its count field.
    /// </exception>
    public static byte[] Encode(PictImage picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        List<byte> output = new List<byte>(64 * 1024);
        PictWriter.U16(output, picture.PicSize);
        picture.Frame.WriteTo(output);
        bool v2 = picture.Version == 2;
        if (v2)
        {
            output.AddRange(PictDecoder.Version2Marker);
        }
        else if (picture.Version == 1)
        {
            output.AddRange(PictDecoder.Version1Marker);
        }
        else
        {
            throw new InvalidDataException($"picture version {picture.Version} is neither 1 nor 2");
        }

        foreach (PictOp op in picture.Ops)
        {
            if (v2 && (output.Count & 1) != 0)
            {
                output.Add(op.PadByte ?? 0);
            }

            if (v2)
            {
                PictWriter.U16(output, (ushort)op.Opcode);
            }
            else
            {
                output.Add((byte)op.Opcode);
            }

            if (op.BitmapIndex is { } index)
            {
                WriteBitmap(output, picture.Bitmaps[index]);
            }
            else
            {
                output.AddRange(op.Data);
            }
        }

        output.AddRange(picture.Trailing);
        return [.. output];
    }

    /// <summary>
    /// The stored form of one expanded row as the canonical writer would produce it: PackBits
    /// (<see cref="PackBits.EncodeCanonical"/>) for a packed bitmap, the row itself for an unpacked one.
    /// </summary>
    /// <param name="bitmap">The bitmap the row belongs to (its packing decides).</param>
    /// <param name="row">The expanded row, <see cref="PictBitmap.RowBytes"/> long.</param>
    /// <exception cref="NotSupportedException">The packing is word or plane PackBits, or 24-bit direct.</exception>
    public static byte[] CanonicalRow(PictBitmap bitmap, ReadOnlySpan<byte> row)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        return bitmap.Packing switch
        {
            PictPacking.PackBits => PackBits.EncodeCanonical(row),
            PictPacking.Unpacked => row.ToArray(),
            _ => throw new NotSupportedException($"{bitmap.Packing} rows are carried as stored, not re-packed"),
        };
    }

    /// <summary>
    /// Whether this writer regenerates a bitmap's rows from its pixel indices: 1/2/4/8-bit indexed rows,
    /// stored unpacked or byte-PackBits.  Anything else is carried as stored.
    /// </summary>
    /// <param name="bitmap">The bitmap.</param>
    public static bool RegeneratesRows(PictBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        return bitmap.IsIndexed
            && bitmap.PixelSize is 1 or 2 or 4 or 8
            && bitmap.Packing is PictPacking.PackBits or PictPacking.Unpacked;
    }

    /// <summary>
    /// The bytes of an expanded row that hold PAD bits — the bits past the last pixel of the bounds — when
    /// any of them is set: the row from the byte holding the first pad bit to <see cref="PictBitmap.RowBytes"/>.
    /// Null when every pad bit is zero (the usual case; the corpus's exceptions are a few wide pictures
    /// whose rows carry the source pixmap's next pixels).
    /// </summary>
    /// <param name="bitmap">A bitmap for which <see cref="RegeneratesRows"/> is true.</param>
    /// <param name="row">The expanded row.</param>
    public static byte[]? PadBits(PictBitmap bitmap, ReadOnlySpan<byte> row)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        int start = PadStart(bitmap, out byte pixelMask);
        if (start >= bitmap.RowBytes)
        {
            return null;
        }

        byte[] tail = new byte[bitmap.RowBytes - start];
        for (int i = 0; i < tail.Length; i++)
        {
            tail[i] = start + i < row.Length ? row[start + i] : (byte)0;
        }

        bool set = (tail[0] & (byte)~pixelMask) != 0;
        for (int i = 1; i < tail.Length && !set; i++)
        {
            set = tail[i] != 0;
        }

        return set ? tail : null;
    }

    /// <summary>
    /// The expanded row a row of pixel indices stands for: the indices packed most-significant first,
    /// then — when the row had any — its pad bits put back from <see cref="PadBits"/>.
    /// </summary>
    /// <param name="bitmap">A bitmap for which <see cref="RegeneratesRows"/> is true.</param>
    /// <param name="indices">The row's pixels, bounds wide.</param>
    /// <param name="padBits">The row's pad bytes, or null for all-zero pad bits.</param>
    /// <exception cref="InvalidDataException">The pad bytes do not fit the row.</exception>
    public static byte[] RowFromIndices(PictBitmap bitmap, ReadOnlySpan<byte> indices, byte[]? padBits)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        byte[] row = bitmap.IndicesToRow(indices);
        if (padBits is null)
        {
            return row;
        }

        int start = PadStart(bitmap, out byte pixelMask);
        if (start + padBits.Length != row.Length)
        {
            throw new InvalidDataException(
                $"{padBits.Length} pad bytes from byte {start} do not fill a {row.Length}-byte row");
        }

        row[start] = (byte)((row[start] & pixelMask) | (padBits[0] & ~pixelMask));
        padBits.AsSpan(1).CopyTo(row.AsSpan(start + 1));
        return row;
    }

    /// <summary>
    /// The rows of a bitmap whose stored bytes the canonical writer does NOT reproduce from the expanded
    /// row (its pixels and its pad bits) — the row's index and its stored bytes.
    /// </summary>
    /// <param name="bitmap">A bitmap for which <see cref="RegeneratesRows"/> is true.</param>
    public static IReadOnlyList<(int Row, byte[] Stored)> Residue(PictBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        List<(int Row, byte[] Stored)> residue = [];
        for (int y = 0; y < bitmap.StoredRows.Count; y++)
        {
            byte[] expanded = bitmap.Rows[y];
            byte[] regenerated = CanonicalRow(
                bitmap, RowFromIndices(bitmap, bitmap.RowToIndices(expanded), PadBits(bitmap, expanded)));
            if (!regenerated.AsSpan().SequenceEqual(bitmap.StoredRows[y]))
            {
                residue.Add((y, bitmap.StoredRows[y]));
            }
        }

        return residue;
    }

    // The first byte holding a pad bit, and the mask of that byte's PIXEL bits.
    private static int PadStart(PictBitmap bitmap, out byte pixelMask)
    {
        int pixelBits = Math.Max(0, bitmap.Bounds.Width) * bitmap.PixelSize;
        int start = pixelBits / 8;
        int used = pixelBits % 8;
        pixelMask = (byte)(0xFF << (8 - used));
        return start;
    }

    private static void WriteBitmap(List<byte> output, PictBitmap bitmap)
    {
        if (bitmap.IsDirect)
        {
            PictWriter.U32(output, bitmap.BaseAddress ?? 0xFF);
        }

        PictWriter.U16(output, bitmap.RowBytesWord);
        bitmap.Bounds.WriteTo(output);
        if (bitmap.IsPixMap)
        {
            PictPixMapHeader header = bitmap.PixMap
                ?? throw new InvalidDataException("a PixMap bitmap has no PixMap fields");
            header.WriteTo(output);
            if (!bitmap.IsDirect)
            {
                PictColorTable table = bitmap.ColorTable
                    ?? throw new InvalidDataException("an indexed PixMap has no ColorTable");
                table.WriteTo(output);
            }
        }

        bitmap.SourceRect.WriteTo(output);
        bitmap.DestinationRect.WriteTo(output);
        PictWriter.U16(output, bitmap.Mode);
        if (bitmap.HasRegion)
        {
            PictRegion region = bitmap.Region
                ?? throw new InvalidDataException($"a 0x{bitmap.Opcode:X} bitmap has no mask region");
            output.AddRange(region.Bytes);
        }

        if (bitmap.StoredRows.Count != bitmap.RowCount)
        {
            throw new InvalidDataException(
                $"a bitmap with bounds {bitmap.Bounds} has {bitmap.RowCount} rows, not {bitmap.StoredRows.Count}");
        }

        bool counted = bitmap.Packing is not (PictPacking.Unpacked or PictPacking.Direct24);
        foreach (byte[] stored in bitmap.StoredRows)
        {
            if (counted)
            {
                if (bitmap.WordCounts)
                {
                    if (stored.Length > ushort.MaxValue)
                    {
                        throw new InvalidDataException($"a packed row of {stored.Length} B does not fit a u16 count");
                    }

                    PictWriter.U16(output, (ushort)stored.Length);
                }
                else
                {
                    if (stored.Length > byte.MaxValue)
                    {
                        throw new InvalidDataException($"a packed row of {stored.Length} B does not fit a u8 count");
                    }

                    output.Add((byte)stored.Length);
                }
            }

            output.AddRange(stored);
        }
    }
}
