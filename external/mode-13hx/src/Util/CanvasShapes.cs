using mode13hx.Model;

namespace mode13hx.Util;

// Extra shapes over Canvas's public API (rectangle fills, lines, triangles): filled and outlined boxes, filled circles,
// convex quads. All clip through Canvas, so nothing here can write outside the frame (or the canvas clip).
public static class CanvasShapes
{
    public static Canvas FillRect(this Canvas canvas, int x, int y, int w, int h, uint color)
    {
        if (w <= 0 || h <= 0) return canvas;
        canvas.SetPenColor(color).Rectangle(x, y, w, h);
        return canvas;
    }

    // A 1-pixel outline inside the rectangle (x, y, w, h).
    public static Canvas DrawRect(this Canvas canvas, int x, int y, int w, int h, uint color)
    {
        if (w <= 0 || h <= 0) return canvas;
        canvas.SetPenColor(color);
        canvas.Rectangle(x, y, w, 1);
        canvas.Rectangle(x, y + h - 1, w, 1);
        canvas.Rectangle(x, y, 1, h);
        canvas.Rectangle(x + w - 1, y, 1, h);
        return canvas;
    }

    // Column spans of a disc of radius r (pixel centres within r of (cx, cy)).
    public static Canvas FillCircle(this Canvas canvas, int cx, int cy, int r, uint color)
    {
        if (r < 0) return canvas;
        canvas.SetPenColor(color);
        long r2 = (long)r * r + r; // + r rounds the rim so small discs are not diamonds
        for (int dx = -r; dx <= r; dx++)
        {
            int half = (int)Math.Sqrt(Math.Max(0, r2 - (long)dx * dx));
            canvas.Rectangle(cx + dx, cy - half, 1, 2 * half + 1);
        }
        return canvas;
    }

    // A convex quad given in order (either winding): two triangles.
    public static Canvas FillQuad(this Canvas canvas, int x1, int y1, int x2, int y2, int x3, int y3, int x4, int y4, uint color)
    {
        canvas.SetPenColor(color);
        canvas.FillTriangle(x1, y1, x2, y2, x3, y3);
        canvas.FillTriangle(x1, y1, x3, y3, x4, y4);
        return canvas;
    }

    // A w×h rectangle centred at (cx, cy), rotated by angle radians (screen coordinates: +y down, so + turns clockwise).
    public static Canvas FillRotatedRect(this Canvas canvas, float cx, float cy, float w, float h, float angle, uint color)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        float hx = w / 2f, hy = h / 2f;
        (int, int) Corner(float u, float v) => ((int)MathF.Round(cx + u * c - v * s), (int)MathF.Round(cy + u * s + v * c));
        (int ax, int ay) = Corner(-hx, -hy);
        (int bx, int by) = Corner(hx, -hy);
        (int qx, int qy) = Corner(hx, hy);
        (int dx, int dy) = Corner(-hx, hy);
        return canvas.FillQuad(ax, ay, bx, by, qx, qy, dx, dy, color);
    }

    // Horizontal ellipsis: not in the 256-glyph fonts, drawn as three copies of the '.' glyph (see DrawStringScaled).
    public const char Ellipsis = '\u2026';

    // Canvas.DrawString at an integer scale, nearest-neighbour: each lit font pixel becomes a scale×scale block in the
    // current pen colour. Same glyph lookup as DrawString (byte-indexed 256-glyph texture, white = lit, '\n' / '\r'
    // start a new line), plus '…' (U+2026), drawn as three '.' glyphs squeezed into one cell. Clips through Canvas.
    public static Canvas DrawStringScaled(this Canvas canvas, string text, int x, int y, Font font, int scale)
    {
        if (string.IsNullOrEmpty(text)) return canvas;
        font ??= Canvas.Font9X16;
        scale = Math.Max(1, scale);
        int cw = font.CharacterWidth, ch = font.CharacterHeight;
        int drawX = x, drawY = y;
        foreach (char c in text)
        {
            if (c == '\r' || c == '\n') { drawX = x; drawY += ch * scale; continue; }
            if (c == Ellipsis)
            {
                int third = Math.Max(1, cw / 3);
                for (int k = -1; k <= 1; k++) DrawGlyphScaled(canvas, font, '.', drawX, drawY, scale, k * third);
            }
            else DrawGlyphScaled(canvas, font, (byte)c, drawX, drawY, scale, 0);
            drawX += cw * scale;
        }
        return canvas;
    }

    // One glyph, its pixels shifted by shift font pixels and kept inside the character cell.
    private static void DrawGlyphScaled(Canvas canvas, Font font, int charIndex, int drawX, int drawY, int scale, int shift)
    {
        int cw = font.CharacterWidth, ch = font.CharacterHeight;
        int charactersPerRow = font.Texture.Width / cw;
        int sourceX = charIndex % charactersPerRow * cw;
        int sourceY = charIndex / charactersPerRow * ch;
        uint[] data = font.Texture.Data;
        int texHeight = font.Texture.Height;
        for (int gx = 0; gx < cw; gx++)
        {
            int tx = gx + shift;
            if (tx < 0 || tx >= cw) continue;
            for (int gy = 0; gy < ch; gy++)
            {
                if (data[(sourceX + gx) * texHeight + sourceY + gy] != 0xFFFFFFFF) continue;
                if (scale == 1) canvas.SetPixel(drawX + tx, drawY + gy);
                else canvas.Rectangle(drawX + tx * scale, drawY + gy * scale, scale, scale);
            }
        }
    }
}
