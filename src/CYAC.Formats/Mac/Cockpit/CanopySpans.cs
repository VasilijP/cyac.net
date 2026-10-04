using System.Buffers.Binary;
using CYAC.Formats.Mac.Pict;

namespace CYAC.Formats.Mac.Cockpit;

/// <summary>
/// The Mac edition's canopy overlay: a <c>ckof</c> span list (<c>20000 + i</c>) and the <c>ckdt</c>
/// pixel indices it consumes (<c>20100 + i</c>) — everything of the cockpit above the instrument panel.
/// </summary>
/// <remarks>
/// <para>
/// Format (`external:mac`): for each window row from the top down to the panel's top edge, <c>u16 n</c>
/// (bytes) then <c>n / 2</c> i16 runs; a run &lt; 0 skips <c>−run</c> pixels (the 3-D view shows through), a
/// run &gt; 0 copies <c>run</c> pixels from <c>ckdt</c>, consumed in order.  Every row's runs sum to the
/// window width, and the copy runs sum to <c>ckdt</c>'s length — 18/18 resources.  The indices mean the game
/// palette <c>clut 256</c> of <c>Extra Color Graphics</c>, not the panel's table.
/// </para>
/// <para>
/// It is the data form of the DOS compositor packs (<c>3a.lib/&lt;n&gt;_&lt;mode&gt;.BIN</c>): the same
/// canopy alpha, plus the in-band art whose DOS index is not 9.  Behaviour reference: <c>parse_ckof</c>.
/// </para>
/// </remarks>
public sealed class CanopySpans
{
    private CanopySpans(int width, IReadOnlyList<short[]> rows, byte[] pixels)
    {
        Width = width;
        Rows = rows;
        Pixels = pixels;
    }

    /// <summary>The window width every row covers.</summary>
    public int Width { get; }

    /// <summary>The number of rows (window rows above the panel).</summary>
    public int Height => Rows.Count;

    /// <summary>Each row's runs as stored: negative = skip, positive = copy.</summary>
    public IReadOnlyList<short[]> Rows { get; }

    /// <summary>The <c>ckdt</c> indices, in the order the copy runs consume them.</summary>
    public byte[] Pixels { get; }

    /// <summary>The first row with a copy run, or −1 for a canopy with none.</summary>
    public int FirstOpaqueRow
    {
        get
        {
            for (int y = 0; y < Rows.Count; y++)
            {
                if (Rows[y].Any(run => run > 0))
                {
                    return y;
                }
            }

            return -1;
        }
    }

    /// <summary>Parses a <c>ckof</c>/<c>ckdt</c> pair and checks the two invariants.</summary>
    /// <param name="ckof">The span list.</param>
    /// <param name="ckdt">The pixel indices.</param>
    /// <exception cref="InvalidDataException">
    /// A row's byte count is odd or runs past the end, rows differ in width, or the copy runs do not
    /// consume <c>ckdt</c> exactly.
    /// </exception>
    public static CanopySpans Parse(ReadOnlySpan<byte> ckof, ReadOnlySpan<byte> ckdt)
    {
        List<short[]> rows = [];
        int position = 0;
        int width = -1;
        long consumed = 0;
        while (position < ckof.Length)
        {
            if (position + 2 > ckof.Length)
            {
                throw new InvalidDataException($"ckof row {rows.Count}: its byte count at +0x{position:X} is cut off");
            }

            int bytes = BinaryPrimitives.ReadUInt16BigEndian(ckof[position..]);
            if ((bytes & 1) != 0 || position + 2 + bytes > ckof.Length)
            {
                throw new InvalidDataException(
                    $"ckof row {rows.Count} at +0x{position:X}: {bytes} bytes of runs (odd, or past the end at 0x{ckof.Length:X})");
            }

            short[] runs = new short[bytes / 2];
            int x = 0;
            for (int k = 0; k < runs.Length; k++)
            {
                runs[k] = BinaryPrimitives.ReadInt16BigEndian(ckof[(position + 2 + (2 * k))..]);
                x += Math.Abs((int)runs[k]);
                if (runs[k] > 0)
                {
                    consumed += runs[k];
                }
            }

            if (width < 0)
            {
                width = x;
            }
            else if (x != width)
            {
                throw new InvalidDataException($"ckof row {rows.Count} covers {x} pixels; row 0 covers {width}");
            }

            rows.Add(runs);
            position += 2 + bytes;
        }

        if (consumed != ckdt.Length)
        {
            throw new InvalidDataException($"the ckof copy runs consume {consumed} pixels; ckdt holds {ckdt.Length}");
        }

        return new CanopySpans(Math.Max(width, 0), rows, ckdt.ToArray());
    }

    /// <summary>Builds a canopy from its rows and pixels (the inverse path), checking the invariants.</summary>
    /// <param name="width">The window width.</param>
    /// <param name="rows">Each row's runs.</param>
    /// <param name="pixels">The indices the copy runs consume.</param>
    /// <exception cref="InvalidDataException">A row does not cover the width, or the pixel count is wrong.</exception>
    public static CanopySpans Create(int width, IReadOnlyList<short[]> rows, byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(pixels);
        long consumed = 0;
        for (int y = 0; y < rows.Count; y++)
        {
            int x = rows[y].Sum(run => Math.Abs((int)run));
            if (x != width)
            {
                throw new InvalidDataException($"canopy row {y} covers {x} pixels, not the window's {width}");
            }

            consumed += rows[y].Where(run => run > 0).Sum(run => (long)run);
        }

        if (consumed != pixels.Length)
        {
            throw new InvalidDataException($"the copy runs consume {consumed} pixels; {pixels.Length} were given");
        }

        return new CanopySpans(width, rows, pixels);
    }

    /// <summary>The <c>ckof</c> body.</summary>
    public byte[] EmitOffsets()
    {
        List<byte> output = [];
        foreach (short[] runs in Rows)
        {
            PictWriter.U16(output, (ushort)(runs.Length * 2));
            foreach (short run in runs)
            {
                PictWriter.I16(output, run);
            }
        }

        return [.. output];
    }

    /// <summary>The <c>ckdt</c> body.</summary>
    public byte[] EmitPixels() => (byte[])Pixels.Clone();

    /// <summary>Each row's opaque spans as <c>(x, length)</c>, in order.</summary>
    public IReadOnlyList<IReadOnlyList<(int X, int Length)>> Spans()
    {
        List<IReadOnlyList<(int X, int Length)>> spans = new List<IReadOnlyList<(int X, int Length)>>(Rows.Count);
        foreach (short[] runs in Rows)
        {
            List<(int X, int Length)> row = [];
            int x = 0;
            foreach (short run in runs)
            {
                if (run > 0)
                {
                    row.Add((x, run));
                }

                x += Math.Abs((int)run);
            }

            spans.Add(row);
        }

        return spans;
    }

    /// <summary>
    /// The runs a row's spans are canonically written as: a skip before each span that does not start
    /// where the previous one ended, the span, and a trailing skip to the width; an empty row is one skip
    /// of the width.  Runs longer than 32,767 are split.
    /// </summary>
    /// <param name="width">The window width.</param>
    /// <param name="spans">The row's spans, ascending and not overlapping.</param>
    /// <exception cref="InvalidDataException">The spans overlap, run backwards or leave the window.</exception>
    public static short[] CanonicalRuns(int width, IReadOnlyList<(int X, int Length)> spans)
    {
        ArgumentNullException.ThrowIfNull(spans);
        List<short> runs = [];
        int x = 0;
        foreach ((int start, int length) in spans)
        {
            if (start < x || length <= 0 || start + length > width)
            {
                throw new InvalidDataException($"span ({start}, {length}) overlaps, is empty, or leaves the {width}-pixel window");
            }

            Add(runs, -(start - x));
            Add(runs, length);
            x = start + length;
        }

        Add(runs, -(width - x));
        return [.. runs];

        static void Add(List<short> runs, int run)
        {
            int sign = Math.Sign(run);
            int left = Math.Abs(run);
            while (left > 0)
            {
                int piece = Math.Min(left, short.MaxValue);
                runs.Add((short)(sign * piece));
                left -= piece;
            }
        }
    }

    /// <summary>
    /// The canopy as a <see cref="Width"/> × <see cref="Height"/> index image: every copied pixel at its
    /// window position, <paramref name="fill"/> where the view shows through.
    /// </summary>
    /// <param name="fill">The index written where no span covers.</param>
    public byte[] ToIndexImage(byte fill = 0)
    {
        byte[] image = new byte[Width * Height];
        Array.Fill(image, fill);
        int k = 0;
        for (int y = 0; y < Rows.Count; y++)
        {
            int x = 0;
            foreach (short run in Rows[y])
            {
                if (run > 0)
                {
                    Pixels.AsSpan(k, run).CopyTo(image.AsSpan((y * Width) + x, run));
                    k += run;
                }

                x += Math.Abs((int)run);
            }
        }

        return image;
    }

    /// <summary>
    /// Reads the copied pixels back out of an index image in span order — the inverse of
    /// <see cref="ToIndexImage"/> for the given rows.
    /// </summary>
    /// <param name="width">The window width.</param>
    /// <param name="rows">Each row's runs.</param>
    /// <param name="image">The index image, <paramref name="width"/> × rows.</param>
    /// <exception cref="InvalidDataException">The image is not the rows' size.</exception>
    public static byte[] PixelsFromIndexImage(int width, IReadOnlyList<short[]> rows, ReadOnlySpan<byte> image)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (image.Length != width * rows.Count)
        {
            throw new InvalidDataException($"the canopy image has {image.Length} pixels; {width} × {rows.Count} were expected");
        }

        List<byte> pixels = [];
        for (int y = 0; y < rows.Count; y++)
        {
            int x = 0;
            foreach (short run in rows[y])
            {
                if (run > 0)
                {
                    if (x + run > width)
                    {
                        throw new InvalidDataException($"canopy row {y}: a copy run ends at {x + run}, past the width {width}");
                    }

                    for (int i = 0; i < run; i++)
                    {
                        pixels.Add(image[(y * width) + x + i]);
                    }
                }

                x += Math.Abs((int)run);
            }
        }

        return [.. pixels];
    }
}
