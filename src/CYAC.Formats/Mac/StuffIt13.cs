namespace CYAC.Formats.Mac;

/// <summary>
/// StuffIt compression method 13 — StuffIt 3's "LZ + Huffman": a 64 KB sliding-window LZ77 whose
/// literals, match lengths and match distances are Huffman-coded with tables sent at the head of the
/// fork.  Every fork of <c>sources/Mac/Chuck_Yeagers_Air_Combat.sit</c> is stored this way (`external:mac`).
/// </summary>
/// <remarks>
/// <para>
/// The format as this expander reads it (the project's own write-up is):
/// </para>
/// <list type="bullet">
/// <item>Byte 0 of the fork is a mode byte.  High nibble 0: the code tables follow in the bit stream.
/// High nibble 1..5: one of five preset table sets built into StuffIt (not carried here — the CYAC
/// archive never uses them; <see cref="NotSupportedException"/>).  Anything higher is damage.  With
/// tables sent, bit 3 says the "after a match" table is the "after a literal" table (sent once), and
/// bits 0..2 plus 10 give the distance alphabet's size.</item>
/// <item>From byte 1 on everything is one bit stream read least-significant bit first; a multi-bit
/// field is read low bit first; a Huffman code is walked in its own bit order, one stream bit per step.</item>
/// <item>Each table is a list of code lengths drawn with a fixed 37-symbol "meta" code: symbols 0..30
/// set the running length to symbol + 1; 31 sets it to "absent"; 32/33 step it up/down; 34 repeats it
/// once or twice (one extra bit); 35 repeats it 3..10 times (three bits + 3); 36 repeats it 11..74
/// times (six bits + 11).  Every symbol except the repeats emits the running length once.  The code
/// itself is canonical: shorter codes first, ties by symbol order, the first code all zeros, walked
/// most-significant bit first.</item>
/// <item>The literal/length alphabet has 321 symbols: 0..255 literal bytes; 256..317 match lengths
/// 3..64; 318 a 10-bit field + 65; 319 a 15-bit field + 65; 320 ends the stream.  Two tables share
/// that alphabet — one drives the symbol after a literal (and the first), the other the symbol after
/// a match.</item>
/// <item>A match is followed by a distance-alphabet symbol n: n = 0 means distance 1, n = 1 distance 2,
/// otherwise an (n - 1)-bit field f gives distance 2^(n-1) + f + 1.</item>
/// </list>
/// <para>
/// Learned from the StuffIt 13 handler of The Unarchiver's XADMaster library,
/// `external:https://github.com/MacPaw/XADMaster/blob/master/XADStuffIt13Handle.m` (read for the format only;
/// this is an independent implementation, no code or comments taken), which is also where the meta code's 37
/// codes and lengths — format constants — come from.  Checked end to end against the CYAC archive: all ten
/// packed forks expand to their declared lengths with matching CRC-16/ARC.
/// </para>
/// </remarks>
public static class StuffIt13
{
    /// <summary>The sliding window: no distance can reach further back than this.</summary>
    public const int WindowSize = 65536;

    /// <summary>The literal/length alphabet's size.</summary>
    public const int LiteralLengthSymbols = 321;

    /// <summary>The literal/length symbol that ends the stream.</summary>
    public const int EndOfStream = 320;

    // The meta code, as (code, length) pairs whose code is written in stream order: bit 0 is the
    // first bit read.  Format constants (see the class remarks for where they were learned).
    private static readonly int[] MetaCodes =
    [
        0x5d8, 0x058, 0x040, 0x0c0, 0x000, 0x078, 0x02b, 0x014,
        0x00c, 0x01c, 0x01b, 0x00b, 0x010, 0x020, 0x038, 0x018,
        0x0d8, 0xbd8, 0x180, 0x680, 0x380, 0xf80, 0x780, 0x480,
        0x080, 0x280, 0x3d8, 0xfd8, 0x7d8, 0x9d8, 0x1d8, 0x004,
        0x001, 0x002, 0x007, 0x003, 0x008,
    ];

    // The meta code's lengths, one row per row of codes above.
    private static readonly int[] MetaLengths =
    [
        11, 8, 8, 8, 8, 7, 6, 5,
        5, 5, 5, 6, 5, 6, 7, 7,
        9, 12, 10, 11, 11, 12, 12, 11,
        11, 11, 12, 12, 12, 12, 12, 5,
        2, 2, 3, 4, 5,
    ];

    // The most output one bit of stream can buy: symbol 319 with one-bit codes for itself and its
    // distance spends 1 + 15 + 1 = 17 bits on at most 65 + 32767 bytes.
    private const int LongestMatch = 65 + 32767;
    private const int CheapestLongMatchBits = 17;

    private static readonly StuffItPrefixCode MetaCode = StuffItPrefixCode.FromStreamOrderCodes(MetaCodes, MetaLengths);

    /// <summary>Expands one method-13 fork.</summary>
    /// <param name="packed">The stored fork, mode byte first.</param>
    /// <param name="expandedLength">The expanded length the entry header declares.</param>
    /// <returns>Exactly <paramref name="expandedLength"/> bytes.</returns>
    /// <exception cref="NotSupportedException">The fork uses one of StuffIt's preset table sets.</exception>
    /// <exception cref="InvalidDataException">
    /// The stream is damaged or truncated, ends early, reaches before its start, or is too short to
    /// expand to <paramref name="expandedLength"/> at all (checked before allocating); the message names
    /// the bit position.
    /// </exception>
    public static byte[] Expand(ReadOnlySpan<byte> packed, int expandedLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expandedLength);
        if (packed.Length == 0)
        {
            throw new InvalidDataException("method-13 stream is empty: no mode byte.");
        }

        // A damaged header can declare any length; refuse one the stream cannot possibly produce before
        // allocating it.
        long ceiling = ((long)(packed.Length - 1) * 8 / CheapestLongMatchBits + 1) * LongestMatch;
        if (expandedLength > ceiling)
        {
            throw new InvalidDataException(
                $"method-13 stream of {packed.Length} bytes cannot expand to the {expandedLength} bytes declared (at most {ceiling}).");
        }

        int mode = packed[0];
        if (mode >> 4 is >= 1 and <= 5)
        {
            throw new NotSupportedException(
                $"method-13 stream uses StuffIt's preset table set {mode >> 4} (mode byte 0x{mode:X2}), which is not carried here.");
        }

        if (mode >> 4 != 0)
        {
            throw new InvalidDataException($"method-13 stream has mode byte 0x{mode:X2}; the high nibble must be 0..5.");
        }

        StuffItBitReader bits = new StuffItBitReader(packed, 1);
        StuffItPrefixCode afterLiteral = ReadTable(ref bits, LiteralLengthSymbols);
        StuffItPrefixCode afterMatch = (mode & 0x08) != 0 ? afterLiteral : ReadTable(ref bits, LiteralLengthSymbols);
        StuffItPrefixCode distances = ReadTable(ref bits, (mode & 0x07) + 10);

        byte[] output = new byte[expandedLength];
        int pos = 0;
        StuffItPrefixCode current = afterLiteral;
        while (pos < expandedLength)
        {
            int symbol = current.Decode(ref bits);
            if (symbol < 256)
            {
                output[pos++] = (byte)symbol;
                current = afterLiteral;
                continue;
            }

            if (symbol == EndOfStream)
            {
                break;
            }

            current = afterMatch;
            int length = symbol switch
            {
                < 318 => symbol - 256 + 3,
                318 => (int)bits.Read(10) + 65,
                _ => (int)bits.Read(15) + 65,
            };

            int n = distances.Decode(ref bits);
            int distance = n switch
            {
                0 => 1,
                1 => 2,
                _ => (1 << (n - 1)) + (int)bits.Read(n - 1) + 1,
            };

            if (distance > pos || distance > WindowSize)
            {
                throw new InvalidDataException(
                    $"method-13 stream at bit {bits.BitPosition}: a match reaches {distance} bytes back from output byte {pos}.");
            }

            int end = Math.Min(expandedLength, pos + length);
            for (int from = pos - distance; pos < end; pos++, from++)
            {
                output[pos] = output[from];
            }
        }

        if (pos != expandedLength)
        {
            throw new InvalidDataException(
                $"method-13 stream ends (at bit {bits.BitPosition}) after {pos} bytes; {expandedLength} were declared.");
        }

        return output;
    }

    /// <summary>Reads one table's code lengths with the meta code and builds its canonical code.</summary>
    /// <param name="bits">The stream, positioned at the table.</param>
    /// <param name="symbols">The alphabet's size.</param>
    internal static StuffItPrefixCode ReadTable(ref StuffItBitReader bits, int symbols)
    {
        int[] lengths = new int[symbols];
        int running = 0;
        int i = 0;
        while (i < symbols)
        {
            long at = bits.BitPosition;
            int meta = MetaCode.Decode(ref bits);
            int count = 1;
            switch (meta)
            {
                case 31: running = -1; break;
                case 32: running++; break;
                case 33: running--; break;
                case 34: count = 1 + (int)bits.Read(1); break;
                case 35: count = (int)bits.Read(3) + 3; break;
                case 36: count = (int)bits.Read(6) + 11; break;
                default: running = meta + 1; break;
            }

            if (i + count > symbols)
            {
                throw new InvalidDataException(
                    $"method-13 stream at bit {at}: a code-length run of {count} overruns the {symbols}-symbol table at symbol {i}.");
            }

            lengths.AsSpan(i, count).Fill(Math.Max(running, 0));
            i += count;
        }

        return StuffItPrefixCode.FromLengths(lengths);
    }
}

/// <summary>
/// A bit stream read least-significant bit first — how StuffIt method 13 packs its fields.  Reading past
/// the end throws; peeking past the end sees zeros.
/// </summary>
internal ref struct StuffItBitReader
{
    /// <summary>The widest peek or read.</summary>
    public const int MaxBits = 25;

    private readonly ReadOnlySpan<byte> _bytes;
    private readonly long _bitLength;
    private long _bitPosition;

    /// <summary>Starts a reader at a byte.</summary>
    /// <param name="bytes">The stream.</param>
    /// <param name="startByte">The first byte to read.</param>
    public StuffItBitReader(ReadOnlySpan<byte> bytes, int startByte)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startByte);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(startByte, bytes.Length);
        _bytes = bytes;
        _bitLength = (long)bytes.Length * 8;
        _bitPosition = (long)startByte * 8;
    }

    /// <summary>The bit position from the start of the bytes given.</summary>
    public readonly long BitPosition => _bitPosition;

    /// <summary>The next bits without consuming them: the first bit in bit 0; zeros past the end.</summary>
    /// <param name="count">0..<see cref="MaxBits"/>.</param>
    public readonly uint Peek(int count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)count, (uint)MaxBits, nameof(count));
        long index = _bitPosition >> 3;
        uint window = 0;
        for (int k = 0; k < 4 && index + k < _bytes.Length; k++)
        {
            window |= (uint)_bytes[(int)(index + k)] << (8 * k);
        }

        return (window >> (int)(_bitPosition & 7)) & ((1u << count) - 1);
    }

    /// <summary>Consumes bits.</summary>
    /// <param name="count">How many.</param>
    /// <exception cref="InvalidDataException">The stream holds fewer.</exception>
    public void Skip(int count)
    {
        if (_bitPosition + count > _bitLength)
        {
            throw new InvalidDataException(
                $"method-13 stream is truncated: {count} bit(s) needed at bit {_bitPosition}, {_bitLength - _bitPosition} left.");
        }

        _bitPosition += count;
    }

    /// <summary>Reads a field, its first bit landing in bit 0.</summary>
    /// <param name="count">0..<see cref="MaxBits"/>.</param>
    /// <exception cref="InvalidDataException">The stream holds fewer bits.</exception>
    public uint Read(int count)
    {
        uint value = Peek(count);
        Skip(count);
        return value;
    }
}

/// <summary>
/// A Huffman (prefix) code for StuffIt method 13: either canonical from code lengths, or given code by
/// code.  Decoding looks the next bits up in a table and walks the canonical code bit by bit for codes
/// longer than the table.
/// </summary>
internal sealed class StuffItPrefixCode
{
    /// <summary>The longest code a length list may give.</summary>
    public const int MaxLength = 32;

    // The widest lookup table a canonical code gets; longer codes are walked bit by bit.  A code given
    // symbol by symbol has no bit-by-bit walk, so its table is always as wide as its longest code.
    private const int MaxTableBits = 11;

    // The longest code a code given symbol by symbol may have (the meta code's longest is 12).
    private const int MaxStreamOrderLength = 16;

    private readonly int[] _lengths;
    private readonly uint[] _streamCodes;
    private readonly int _tableBits;
    private readonly int[] _table; // symbol << 8 | length; 0 = no code of <= _tableBits bits starts here
    private readonly bool _canonical;
    private readonly int[] _countPerLength = new int[MaxLength + 1];
    private readonly int[] _sortedSymbols;
    private readonly int _longest;

    private StuffItPrefixCode(int[] lengths, uint[] streamCodes, bool canonical)
    {
        _lengths = lengths;
        _streamCodes = streamCodes;
        _canonical = canonical;
        int longest = 0;
        List<int> sorted = [];
        for (int length = 1; length <= MaxLength; length++)
        {
            for (int s = 0; s < lengths.Length; s++)
            {
                if (lengths[s] == length)
                {
                    sorted.Add(s);
                    _countPerLength[length]++;
                    longest = length;
                }
            }
        }

        _sortedSymbols = [.. sorted];
        _longest = longest;
        _tableBits = canonical ? Math.Max(1, Math.Min(longest, MaxTableBits)) : Math.Max(1, longest);
        _table = new int[1 << _tableBits];
        for (int s = 0; s < lengths.Length; s++)
        {
            int length = lengths[s];
            if (length == 0 || length > _tableBits)
            {
                continue;
            }

            for (uint index = streamCodes[s]; index < _table.Length; index += 1u << length)
            {
                if (_table[index] != 0)
                {
                    throw new InvalidDataException($"prefix code is not prefix-free: symbol {s} collides with symbol {_table[index] >> 8}.");
                }

                _table[index] = (s << 8) | length;
            }
        }
    }

    /// <summary>The alphabet's size.</summary>
    public int SymbolCount => _lengths.Length;

    /// <summary>A symbol's code length (0 = the symbol has no code).</summary>
    /// <param name="symbol">The symbol.</param>
    public int LengthOf(int symbol) => _lengths[symbol];

    /// <summary>A symbol's code in stream order: bit 0 is the first bit read.</summary>
    /// <param name="symbol">The symbol.</param>
    public uint StreamCodeOf(int symbol) => _streamCodes[symbol];

    /// <summary>
    /// The canonical code for some lengths: by length, then by symbol, counting up from all zeros; a code
    /// is sent most-significant bit first.  Lengths of 0 mean "no code"; an incomplete code is allowed
    /// (its unused bit patterns fail to decode), an over-full one is not.
    /// </summary>
    /// <param name="lengths">One length per symbol, 0..<see cref="MaxLength"/>.</param>
    /// <exception cref="InvalidDataException">A length is out of range or the lengths over-fill the code space.</exception>
    public static StuffItPrefixCode FromLengths(ReadOnlySpan<int> lengths)
    {
        int[] copy = lengths.ToArray();
        ulong space = 0; // in units of 2^-32
        foreach (int length in copy)
        {
            if (length < 0 || length > MaxLength)
            {
                throw new InvalidDataException($"prefix code length {length} is outside 0..{MaxLength}.");
            }

            if (length > 0)
            {
                space += 1ul << (MaxLength - length);
            }
        }

        if (space > 1ul << MaxLength)
        {
            throw new InvalidDataException("prefix code lengths over-fill the code space (not a prefix code).");
        }

        uint[] codes = new uint[copy.Length];
        ulong next = 0;
        for (int length = 1; length <= MaxLength; length++)
        {
            for (int s = 0; s < copy.Length; s++)
            {
                if (copy[s] == length)
                {
                    codes[s] = Reverse((uint)next, length);
                    next++;
                }
            }

            next <<= 1;
        }

        return new StuffItPrefixCode(copy, codes, canonical: true);
    }

    /// <summary>A code given symbol by symbol, each code in stream order (bit 0 is read first).</summary>
    /// <param name="codes">The codes.</param>
    /// <param name="lengths">Their lengths, 1..16.</param>
    /// <exception cref="InvalidDataException">Two codes collide.</exception>
    public static StuffItPrefixCode FromStreamOrderCodes(ReadOnlySpan<int> codes, ReadOnlySpan<int> lengths)
    {
        if (codes.Length != lengths.Length)
        {
            throw new ArgumentException("one length per code.", nameof(lengths));
        }

        uint[] streamCodes = new uint[codes.Length];
        for (int s = 0; s < codes.Length; s++)
        {
            if (lengths[s] < 1 || lengths[s] > MaxStreamOrderLength || (uint)codes[s] >> lengths[s] != 0)
            {
                throw new ArgumentException($"code {s} (0x{codes[s]:X}, {lengths[s]} bits) does not fit.", nameof(codes));
            }

            streamCodes[s] = (uint)codes[s];
        }

        int[] copy = lengths.ToArray();
        return new StuffItPrefixCode(copy, streamCodes, canonical: false);
    }

    /// <summary>Reads one symbol.</summary>
    /// <param name="bits">The stream.</param>
    /// <exception cref="InvalidDataException">The bits spell no code, or the stream ends inside one.</exception>
    public int Decode(ref StuffItBitReader bits)
    {
        int entry = _table[bits.Peek(_tableBits)];
        if (entry != 0)
        {
            bits.Skip(entry & 0xFF);
            return entry >> 8;
        }

        if (_canonical)
        {
            // Walk the canonical code: after each bit, the codes of the current length form one
            // consecutive run starting at 'first'.
            long at = bits.BitPosition;
            ulong code = 0;
            ulong first = 0;
            int index = 0;
            for (int length = 1; length <= _longest; length++)
            {
                code |= bits.Read(1);
                int count = _countPerLength[length];
                if (code - first < (ulong)count)
                {
                    return _sortedSymbols[index + (int)(code - first)];
                }

                index += count;
                first = (first + (ulong)count) << 1;
                code <<= 1;
            }

            throw new InvalidDataException($"method-13 stream at bit {at}: the bits spell no code of a {SymbolCount}-symbol table.");
        }

        throw new InvalidDataException($"method-13 stream at bit {bits.BitPosition}: the bits spell no code of a {SymbolCount}-symbol table.");
    }

    private static uint Reverse(uint value, int length)
    {
        uint result = 0;
        for (int i = 0; i < length; i++)
        {
            result = (result << 1) | ((value >> i) & 1);
        }

        return result;
    }
}
