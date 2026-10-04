using System.Buffers.Binary;

namespace CYAC.Formats.Mac.Pict;

/// <summary>
/// Draws a parsed picture into frame-sized RGBA — the reference renderer of (<c>render</c> /
/// <c>_blit</c>), reproduced rule for rule so its PNGs are an oracle for this code.
/// </summary>
/// <remarks>
/// <para>
/// The canvas starts as transparent white (alpha 0), so an overlay picture shows which pixels it
/// covers; every drawing write sets alpha 255.  State opcodes are applied in stream order: the clip
/// region (as its bounding box), <c>Origin</c>, the old-style (<c>0x0E/0x0F</c>, the eight QuickDraw
/// colour longs of Inside Macintosh I-173, `platform`) and RGB (<c>0x1A/0x1B</c>) fore/back colours, the
/// pen pattern; lines are 1-px Bresenham in the pen pattern (pen size ignored); rect opcodes
/// <c>0x30..0x34</c> fill in the frame's coordinates.
/// </para>
/// <para>
/// A bits opcode maps <c>srcRect</c> onto <c>dstRect</c> (nearest, by integer floor), honours the clip
/// and a Rgn opcode's mask region, and draws a 1-bit BitMap with transfer modes 0..7 (srcCopy, srcOr,
/// srcXor, srcBic and their not- forms) in the current fore/back colours; any other bitmap draws its
/// pixels through its ColorTable (a missing entry is magenta), mode 36 (transparent) skipping pixels equal
/// to the back colour.  The ditherCopy flag (64) is ignored.
/// </para>
/// </remarks>
public static class PictRenderer
{
    private static readonly (byte R, byte G, byte B) Black = (0, 0, 0);
    private static readonly (byte R, byte G, byte B) White = (255, 255, 255);
    private static readonly (byte R, byte G, byte B) Magenta = (255, 0, 255);

    /// <summary>Renders a picture.</summary>
    /// <param name="picture">The parsed picture.</param>
    public static RenderedPicture Render(PictImage picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        Canvas canvas = new Canvas(picture.Frame);
        foreach (PictOp op in picture.Ops)
        {
            if (op.BitmapIndex is { } index)
            {
                Blit(picture.Bitmaps[index], canvas);
                continue;
            }

            Apply(op, canvas);
        }

        return new RenderedPicture(canvas.Width, canvas.Height, canvas.Rgba);
    }

    private static void Apply(PictOp op, Canvas canvas)
    {
        ReadOnlySpan<byte> data = op.Data;
        switch (op.Opcode)
        {
            case 0x01:
                canvas.Clip = PictRect.Read(data[2..]);
                break;
            case 0x0E:
                canvas.Foreground = OldColour(BinaryPrimitives.ReadUInt32BigEndian(data), Black);
                break;
            case 0x0F:
                canvas.Background = OldColour(BinaryPrimitives.ReadUInt32BigEndian(data), White);
                break;
            case 0x1A:
                canvas.Foreground = Rgb16(data);
                break;
            case 0x1B:
                canvas.Background = Rgb16(data);
                break;
            case 0x0C:
                canvas.OriginX += BinaryPrimitives.ReadInt16BigEndian(data);
                canvas.OriginY += BinaryPrimitives.ReadInt16BigEndian(data[2..]);
                break;
            case >= 0x30 and <= 0x34:
                FillRect(op.Opcode, PictRect.Read(data), canvas);
                break;
            case 0x20:
            {
                (int V, int H) from = (BinaryPrimitives.ReadInt16BigEndian(data), BinaryPrimitives.ReadInt16BigEndian(data[2..]));
                (int V, int H) to = (BinaryPrimitives.ReadInt16BigEndian(data[4..]), BinaryPrimitives.ReadInt16BigEndian(data[6..]));
                Line(from, to, canvas);
                break;
            }

            case 0x21:
            {
                (int V, int H) to = (BinaryPrimitives.ReadInt16BigEndian(data), BinaryPrimitives.ReadInt16BigEndian(data[2..]));
                Line(canvas.Pen, to, canvas);
                break;
            }

            case 0x22:
            {
                int v = BinaryPrimitives.ReadInt16BigEndian(data);
                int h = BinaryPrimitives.ReadInt16BigEndian(data[2..]);
                int dh = (sbyte)data[4];
                int dv = (sbyte)data[5];
                Line((v, h), (v + dv, h + dh), canvas);
                break;
            }

            case 0x23:
            {
                int dh = (sbyte)data[0];
                int dv = (sbyte)data[1];
                Line(canvas.Pen, (canvas.Pen.V + dv, canvas.Pen.H + dh), canvas);
                break;
            }

            case 0x09:
                canvas.PenPattern = data[..8].ToArray();
                break;
        }
    }

    private static (byte R, byte G, byte B) OldColour(uint value, (byte R, byte G, byte B) fallback) => value switch
    {
        30 => (255, 255, 255),
        33 => (0, 0, 0),
        69 => (252, 243, 5),
        137 => (242, 8, 132),
        205 => (221, 8, 6),
        273 => (2, 171, 234),
        341 => (0, 128, 17),
        409 => (0, 0, 212),
        _ => fallback,
    };

    private static (byte R, byte G, byte B) Rgb16(ReadOnlySpan<byte> data) =>
        ((byte)(BinaryPrimitives.ReadUInt16BigEndian(data) >> 8),
         (byte)(BinaryPrimitives.ReadUInt16BigEndian(data[2..]) >> 8),
         (byte)(BinaryPrimitives.ReadUInt16BigEndian(data[4..]) >> 8));

    private static void FillRect(int opcode, PictRect rect, Canvas canvas)
    {
        int fy = canvas.Frame.Top;
        int fx = canvas.Frame.Left;
        for (int y = Math.Max(rect.Top, fy); y < Math.Min(rect.Bottom, fy + canvas.Height); y++)
        {
            for (int x = Math.Max(rect.Left, fx); x < Math.Min(rect.Right, fx + canvas.Width); x++)
            {
                if (opcode == 0x30 && !(y == rect.Top || y == rect.Bottom - 1 || x == rect.Left || x == rect.Right - 1))
                {
                    continue;
                }

                int i = (((y - fy) * canvas.Width) + (x - fx)) * 4;
                (byte R, byte G, byte B) colour = opcode switch
                {
                    0x32 => canvas.Background,
                    0x33 => ((byte)(255 - canvas.Rgba[i]), (byte)(255 - canvas.Rgba[i + 1]), (byte)(255 - canvas.Rgba[i + 2])),
                    _ => canvas.Foreground,
                };
                canvas.Put(i, colour);
            }
        }
    }

    private static void Line((int V, int H) from, (int V, int H) to, Canvas canvas)
    {
        (int v0, int h0) = from;
        (int v1, int h1) = to;
        int dv = Math.Abs(v1 - v0);
        int dh = Math.Abs(h1 - h0);
        int sv = v1 >= v0 ? 1 : -1;
        int sh = h1 >= h0 ? 1 : -1;
        int error = dh - dv;
        while (true)
        {
            Plot(v0, h0, canvas);
            if (v0 == v1 && h0 == h1)
            {
                break;
            }

            int e2 = 2 * error;
            if (e2 > -dv)
            {
                error -= dv;
                h0 += sh;
            }

            if (e2 < dh)
            {
                error += dh;
                v0 += sv;
            }
        }

        canvas.Pen = to;
    }

    private static void Plot(int v, int h, Canvas canvas)
    {
        int fy = canvas.Frame.Top;
        int fx = canvas.Frame.Left;
        if (v < fy || v >= fy + canvas.Height || h < fx || h >= fx + canvas.Width)
        {
            return;
        }

        if (canvas.Clip is { } clip && !(clip.Top <= v && v < clip.Bottom && clip.Left <= h && h < clip.Right))
        {
            return;
        }

        int bit = (canvas.PenPattern[v & 7] >> (7 - (h & 7))) & 1;
        canvas.Put((((v - fy) * canvas.Width) + (h - fx)) * 4, bit != 0 ? canvas.Foreground : canvas.Background);
    }

    private static void Blit(PictBitmap bitmap, Canvas canvas)
    {
        PictRect bounds = bitmap.Bounds;
        PictRect source = bitmap.SourceRect;
        PictRect destination = bitmap.DestinationRect;
        int mode = bitmap.Mode & ~64;
        int sourceWidth = source.Width;
        int sourceHeight = source.Height;
        int destinationWidth = destination.Width;
        int destinationHeight = destination.Height;
        int fx = canvas.Frame.Left - canvas.OriginX;
        int fy = canvas.Frame.Top - canvas.OriginY;
        IReadOnlyDictionary<int, (byte R, byte G, byte B)>? table = bitmap.ColorTable?.Lookup();
        bool indexed = bitmap.IsIndexed;
        bool oneBit = bitmap.PixelSize == 1 && !bitmap.IsPixMap;
        PictRegion? mask = bitmap.Region;

        int cachedRow = -1;
        int[] row = [];
        for (int dy = 0; dy < destinationHeight; dy++)
        {
            int sy = source.Top + FloorDivide(dy * sourceHeight, destinationHeight);
            int ry = sy - bounds.Top;
            if (ry < 0 || ry >= bitmap.Rows.Count)
            {
                continue;
            }

            if (ry != cachedRow)
            {
                row = PixelsOfRow(bitmap, bitmap.Rows[ry]);
                cachedRow = ry;
            }

            int y = destination.Top + dy;
            if (canvas.Clip is { } clipY && !(clipY.Top <= y && y < clipY.Bottom))
            {
                continue;
            }

            int cy = y - fy;
            if (cy < 0 || cy >= canvas.Height)
            {
                continue;
            }

            for (int dx = 0; dx < destinationWidth; dx++)
            {
                int sx = source.Left + FloorDivide(dx * sourceWidth, destinationWidth);
                int rx = sx - bounds.Left;
                if (rx < 0 || rx >= row.Length)
                {
                    continue;
                }

                int x = destination.Left + dx;
                if (canvas.Clip is { } clipX && !(clipX.Left <= x && x < clipX.Right))
                {
                    continue;
                }

                if (mask is not null && !mask.Contains(y, x))
                {
                    continue;
                }

                int cx = x - fx;
                if (cx < 0 || cx >= canvas.Width)
                {
                    continue;
                }

                int value = row[rx];
                int i = ((cy * canvas.Width) + cx) * 4;
                if (oneBit)
                {
                    int bit = value;
                    int m = mode;
                    if (mode is >= 4 and <= 7)
                    {
                        bit ^= 1;
                        m = mode - 4;
                    }

                    (byte R, byte G, byte B) paint;
                    switch (m)
                    {
                        case 0:
                            paint = bit != 0 ? canvas.Foreground : canvas.Background;
                            break;
                        case 1:
                            if (bit == 0)
                            {
                                continue;
                            }

                            paint = canvas.Foreground;
                            break;
                        case 2:
                            if (bit == 0)
                            {
                                continue;
                            }

                            (byte R, byte G, byte B) old = canvas.Rgba[i + 3] != 0
                                ? (canvas.Rgba[i], canvas.Rgba[i + 1], canvas.Rgba[i + 2])
                                : White;
                            paint = ((byte)(255 - old.R), (byte)(255 - old.G), (byte)(255 - old.B));
                            break;
                        case 3:
                            if (bit == 0)
                            {
                                continue;
                            }

                            paint = canvas.Background;
                            break;
                        default:
                            paint = bit != 0 ? canvas.Foreground : canvas.Background;
                            break;
                    }

                    canvas.Put(i, paint);
                    continue;
                }

                (byte R, byte G, byte B) colour;
                if (indexed)
                {
                    colour = table is null
                        ? ((byte)value, (byte)value, (byte)value)
                        : table.TryGetValue(value, out (byte R, byte G, byte B) hit) ? hit : Magenta;
                }
                else
                {
                    colour = ((byte)(value >> 16), (byte)(value >> 8), (byte)value);
                }

                if (mode == 36 && colour == canvas.Background)
                {
                    continue;
                }

                canvas.Put(i, colour);
            }
        }
    }

    // One row's pixels: indices for an indexed bitmap, 0xRRGGBB for a direct one.
    private static int[] PixelsOfRow(PictBitmap bitmap, byte[] data)
    {
        int width = Math.Max(0, bitmap.Bounds.Width);
        int bits = bitmap.PixelSize;
        int[] pixels = new int[width];
        if (bitmap.IsDirect || bits is 16 or 32)
        {
            for (int x = 0; x < width; x++)
            {
                if (bits == 16)
                {
                    int v = (At(data, 2 * x) << 8) | At(data, (2 * x) + 1);
                    pixels[x] = Pack(((v >> 10) & 31) * 255 / 31, ((v >> 5) & 31) * 255 / 31, (v & 31) * 255 / 31);
                }
                else if (bitmap.PackType == 4)
                {
                    int components = bitmap.PixMap?.ComponentCount ?? 3;
                    int offset = width * (components - 3);
                    pixels[x] = Pack(At(data, offset + x), At(data, offset + width + x), At(data, offset + (2 * width) + x));
                }
                else
                {
                    pixels[x] = Pack(At(data, 3 * x), At(data, (3 * x) + 1), At(data, (3 * x) + 2));
                }
            }

            return pixels;
        }

        int perByte = 8 / bits;
        int mask = (1 << bits) - 1;
        for (int x = 0; x < width; x++)
        {
            int at = x / perByte;
            int value = at < data.Length ? data[at] : 0;
            int shift = 8 - (bits * ((x % perByte) + 1));
            pixels[x] = (value >> shift) & mask;
        }

        return pixels;
    }

    private static int At(byte[] data, int index) => index >= 0 && index < data.Length ? data[index] : 0;

    private static int Pack(int r, int g, int b) => (r << 16) | (g << 8) | b;

    private static int FloorDivide(int numerator, int denominator)
    {
        int quotient = numerator / denominator;
        return (numerator % denominator != 0) && ((numerator < 0) != (denominator < 0)) ? quotient - 1 : quotient;
    }

    private sealed class Canvas
    {
        public Canvas(PictRect frame)
        {
            Frame = frame;
            Width = Math.Max(0, frame.Width);
            Height = Math.Max(0, frame.Height);
            Rgba = new byte[Width * Height * 4];
            for (int i = 0; i < Rgba.Length; i += 4)
            {
                Rgba[i] = 255;
                Rgba[i + 1] = 255;
                Rgba[i + 2] = 255;
            }
        }

        public PictRect Frame { get; }

        public int Width { get; }

        public int Height { get; }

        public byte[] Rgba { get; }

        public (byte R, byte G, byte B) Foreground { get; set; } = Black;

        public (byte R, byte G, byte B) Background { get; set; } = White;

        public PictRect? Clip { get; set; }

        public int OriginX { get; set; }

        public int OriginY { get; set; }

        public (int V, int H) Pen { get; set; }

        public byte[] PenPattern { get; set; } = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];

        public void Put(int index, (byte R, byte G, byte B) colour)
        {
            Rgba[index] = colour.R;
            Rgba[index + 1] = colour.G;
            Rgba[index + 2] = colour.B;
            Rgba[index + 3] = 255;
        }
    }
}
