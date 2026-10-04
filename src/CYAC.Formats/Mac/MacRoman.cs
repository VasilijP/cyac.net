using System.Text;

namespace CYAC.Formats.Mac;

/// <summary>
/// The Mac OS Roman character set — the encoding of every name a classic Macintosh file system or
/// resource map stores (file and folder names, volume names, resource types and names).
/// </summary>
/// <remarks>
/// Bytes <c>0x00..0x7F</c> are ASCII; the upper half is the Apple "ROMAN.TXT" mapping (`platform`:
/// Apple's Mac OS Roman ↔ Unicode table, the same one Python's <c>mac_roman</c> codec carries, which
/// generated the table below).  The table is spelled out here rather than taken from
/// <c>Encoding.GetEncoding(10000)</c> so the formats library needs no code-pages provider.  Every CYAC
/// name is ASCII; the rest of the table is here so a name is never silently mangled.
/// </remarks>
public static class MacRoman
{
    private const string UpperHalf =
        "ÄÅÇÉÑÖÜáàâäãåçéè" +
        "êëíìîïñóòôöõúùûü" +
        "†°¢£§•¶ß®©™´¨≠ÆØ" +
        "∞±≤≥¥µ∂∑∏π∫ªºΩæø" +
        "¿¡¬√ƒ≈∆«»… ÀÃÕŒœ" +
        "–—“”‘’÷◊ÿŸ⁄€‹›ﬁﬂ" +
        "‡·‚„‰ÂÊÁËÈÍÎÏÌÓÔ" +
        "ÒÚÛÙıˆ˜¯˘˙˚¸˝˛ˇ";

    private static readonly Dictionary<char, byte> Reverse = BuildReverse();

    /// <summary>Decodes Mac Roman bytes to a string.</summary>
    /// <param name="bytes">The bytes, exactly as stored (no length prefix).</param>
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        StringBuilder text = new StringBuilder(bytes.Length);
        foreach (byte b in bytes)
        {
            text.Append(b < 0x80 ? (char)b : UpperHalf[b - 0x80]);
        }

        return text.ToString();
    }

    /// <summary>Encodes a string as Mac Roman.</summary>
    /// <param name="text">The text; every character must be in the Mac Roman repertoire.</param>
    /// <exception cref="ArgumentException">A character has no Mac Roman byte.</exception>
    public static byte[] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] bytes = new byte[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x80)
            {
                bytes[i] = (byte)c;
            }
            else if (Reverse.TryGetValue(c, out byte b))
            {
                bytes[i] = b;
            }
            else
            {
                throw new ArgumentException($"'{c}' (U+{(int)c:X4}) at index {i} has no Mac Roman byte.", nameof(text));
            }
        }

        return bytes;
    }

    private static Dictionary<char, byte> BuildReverse()
    {
        Dictionary<char, byte> reverse = new Dictionary<char, byte>(UpperHalf.Length);
        for (int i = 0; i < UpperHalf.Length; i++)
        {
            reverse[UpperHalf[i]] = (byte)(0x80 + i);
        }

        return reverse;
    }
}
