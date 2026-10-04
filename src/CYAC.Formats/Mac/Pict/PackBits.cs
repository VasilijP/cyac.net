namespace CYAC.Formats.Mac.Pict;

/// <summary>
/// Apple PackBits — the run-length code of QuickDraw's packed bitmaps (Inside Macintosh: Imaging With
/// QuickDraw App. A, and Technical Note TN1023, `platform`).
/// </summary>
/// <remarks>
/// <para>
/// A packed row is a sequence of packets: a flag byte <c>n</c> of 0..127 is followed by <c>n + 1</c>
/// literal units; a flag of 129..255 (−127..−1) by ONE unit repeated <c>257 − n</c> times; 128 is a
/// no-op.  A unit is one byte, or one 16-bit word for a <c>packType</c> 3 pixmap.
/// </para>
/// <para>
/// <see cref="EncodeCanonical"/> is the simplest encoder that is also the one the Mac edition's pictures
/// were almost always packed with: runs of three or more become repeat packets, everything else is
/// literal, literals split at 128.  It reproduces 17,021 of the corpus's 17,302 packed rows; the rest
/// are carried verbatim by whoever re-encodes (the residue of <see cref="PictEncoder"/>). Behaviour
/// reference: <c>unpackbits</c> / <c>_packbits(row, 3)</c>.
/// </para>
/// </remarks>
public static class PackBits
{
    /// <summary>The shortest run the canonical encoder turns into a repeat packet.</summary>
    public const int MinimumRun = 3;

    /// <summary>The longest literal or repeat a packet can carry.</summary>
    public const int MaximumPacket = 128;

    /// <summary>
    /// Decodes packets from <paramref name="source"/> until it is exhausted or at least
    /// <paramref name="wanted"/> bytes are out.
    /// </summary>
    /// <param name="source">The packed bytes of one row (the row's byte count already applied).</param>
    /// <param name="wanted">How many bytes the row should expand to.</param>
    /// <param name="wordUnits">True for <c>packType</c> 3: packets count 16-bit words.</param>
    /// <returns>
    /// The expanded bytes — possibly longer than <paramref name="wanted"/> when the last packet overran
    /// the row, or shorter when the source ran out; the caller decides whether that is damage.  A packet
    /// that runs past the end of <paramref name="source"/> is cut at the end, as the reference does.
    /// </returns>
    public static byte[] Decode(ReadOnlySpan<byte> source, int wanted, bool wordUnits = false)
    {
        int unit = wordUnits ? 2 : 1;
        List<byte> output = new List<byte>(Math.Max(wanted, 0));
        int position = 0;
        while (position < source.Length && output.Count < wanted)
        {
            int flag = source[position++];
            if (flag < 128)
            {
                int count = (flag + 1) * unit;
                int available = Math.Min(count, source.Length - position);
                for (int i = 0; i < available; i++)
                {
                    output.Add(source[position + i]);
                }

                position += count;
            }
            else if (flag > 128)
            {
                int repeat = 257 - flag;
                int available = Math.Min(unit, source.Length - position);
                for (int r = 0; r < repeat; r++)
                {
                    for (int i = 0; i < available; i++)
                    {
                        output.Add(source[position + i]);
                    }
                }

                position += unit;
            }
        }

        return [.. output];
    }

    /// <summary>
    /// Packs one row the canonical way: runs of <see cref="MinimumRun"/> or more identical bytes (at most
    /// 128 per packet) become repeat packets; everything between them is literal, split at 128.
    /// </summary>
    /// <param name="row">The unpacked row.</param>
    public static byte[] EncodeCanonical(ReadOnlySpan<byte> row)
    {
        List<byte> output = new List<byte>(row.Length + (row.Length / 128) + 2);
        List<byte> literal = new List<byte>(MaximumPacket);
        int i = 0;
        while (i < row.Length)
        {
            int j = i;
            while (j < row.Length && row[j] == row[i] && j - i < MaximumPacket)
            {
                j++;
            }

            int run = j - i;
            if (run >= MinimumRun)
            {
                Flush(output, literal);
                output.Add((byte)((257 - run) & 0xFF));
                output.Add(row[i]);
            }
            else
            {
                for (int k = i; k < j; k++)
                {
                    literal.Add(row[k]);
                }

                if (literal.Count >= MaximumPacket)
                {
                    output.Add(MaximumPacket - 1);
                    output.AddRange(literal.GetRange(0, MaximumPacket));
                    literal.RemoveRange(0, MaximumPacket);
                }
            }

            i = j;
        }

        Flush(output, literal);
        return [.. output];
    }

    private static void Flush(List<byte> output, List<byte> literal)
    {
        while (literal.Count > 0)
        {
            int chunk = Math.Min(MaximumPacket, literal.Count);
            output.Add((byte)(chunk - 1));
            output.AddRange(literal.GetRange(0, chunk));
            literal.RemoveRange(0, chunk);
        }
    }
}
