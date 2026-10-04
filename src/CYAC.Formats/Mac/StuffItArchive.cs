using System.Buffers.Binary;

namespace CYAC.Formats.Mac;

/// <summary>What a StuffIt 1.x entry header stands for.</summary>
public enum StuffItEntryKind
{
    /// <summary>A file: a resource fork and a data fork follow the header.</summary>
    File,

    /// <summary>A folder start (method 32): the folder's entries follow, up to the matching end.</summary>
    FolderStart,

    /// <summary>A folder end (method 33): closes the innermost open folder; no payload.</summary>
    FolderEnd,
}

/// <summary>One 112-byte entry header of a StuffIt 1.x archive, with where its forks sit.</summary>
public sealed class StuffItEntry
{
    /// <summary>The method byte that opens a folder.</summary>
    public const byte FolderStartMethod = 32;

    /// <summary>The method byte that closes a folder.</summary>
    public const byte FolderEndMethod = 33;

    /// <summary>The entry's position in the archive's header sequence (0-based).</summary>
    public required int Index { get; init; }

    /// <summary>What the header stands for.</summary>
    public required StuffItEntryKind Kind { get; init; }

    /// <summary>The name as stored (a folder end repeats a folder name; see <see cref="Path"/>).</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The entry's path from the archive root, <c>/</c>-separated: the file's or the opened folder's
    /// path; for a folder end, the path of the folder it closes.
    /// </summary>
    public required string Path { get; init; }

    /// <summary>The folder nesting depth (0 = top level); a folder end has its folder start's depth.</summary>
    public required int Depth { get; init; }

    /// <summary>The raw resource-fork method byte (+0).</summary>
    public required byte ResourceMethod { get; init; }

    /// <summary>The raw data-fork method byte (+1).</summary>
    public required byte DataMethod { get; init; }

    /// <summary>Finder type (+66).</summary>
    public required string Type { get; init; }

    /// <summary>Finder creator (+70).</summary>
    public required string Creator { get; init; }

    /// <summary>Finder flags (+74).</summary>
    public required ushort FinderFlags { get; init; }

    /// <summary>Creation date (+76), seconds since 1904-01-01.</summary>
    public required uint CreationDate { get; init; }

    /// <summary>Modification date (+80), seconds since 1904-01-01.</summary>
    public required uint ModificationDate { get; init; }

    /// <summary>The resource fork's expanded length (+84).</summary>
    public required uint ResourceLength { get; init; }

    /// <summary>The data fork's expanded length (+88).</summary>
    public required uint DataLength { get; init; }

    /// <summary>The resource fork's stored length (+92).</summary>
    public required uint ResourceCompressedLength { get; init; }

    /// <summary>The data fork's stored length (+96).</summary>
    public required uint DataCompressedLength { get; init; }

    /// <summary>CRC-16/ARC of the expanded resource fork (+100).</summary>
    public required ushort ResourceCrc { get; init; }

    /// <summary>CRC-16/ARC of the expanded data fork (+102).</summary>
    public required ushort DataCrc { get; init; }

    /// <summary>The header CRC as stored (+110).</summary>
    public required ushort HeaderCrc { get; init; }

    /// <summary>Whether <see cref="HeaderCrc"/> equals CRC-16/ARC of the header's first 110 bytes.</summary>
    public required bool HeaderCrcMatches { get; init; }

    /// <summary>The header's offset in the archive.</summary>
    public required int HeaderOffset { get; init; }

    /// <summary>Where the stored resource fork starts (right after the header).</summary>
    public int ResourceOffset => HeaderOffset + StuffItArchive.EntryHeaderLength;

    /// <summary>Where the stored data fork starts (after the stored resource fork).</summary>
    public int DataOffset => ResourceOffset + (Kind == StuffItEntryKind.File ? (int)ResourceCompressedLength : 0);

    /// <summary>The compression method of the resource fork (the method byte without its 0x10 encryption flag).</summary>
    public int ResourceCompression => ResourceMethod & 0x0F;

    /// <summary>The compression method of the data fork.</summary>
    public int DataCompression => DataMethod & 0x0F;

    /// <inheritdoc/>
    public override string ToString() =>
        $"[{Index}] {Kind} {Path} {Type}/{Creator} rsrc m{ResourceMethod} {ResourceLength}/{ResourceCompressedLength} data m{DataMethod} {DataLength}/{DataCompressedLength}";
}

/// <summary>
/// A StuffIt 1.x (<c>SIT!</c>) archive: its entry headers walked into paths, stored forks read.
/// </summary>
/// <remarks>
/// <para>
/// Layout, as observed in <c>sources/Mac/Chuck_Yeagers_Air_Combat.sit</c> (`external:mac`; all
/// big-endian): a 22-byte archive header — <c>"SIT!"</c>, top-level entry count u16, archive length
/// u32, <c>"rLau"</c>, version u8, 7 reserved — then 112-byte entry headers: resource method u8, data
/// method u8, name (Pascal, 1 + 63), type +66, creator +70, Finder flags +74, created +76, modified
/// +80, resource length +84, data length +88, stored resource length +92, stored data length +96,
/// resource CRC +100, data CRC +102, 6 reserved, header CRC +110.  A file's stored resource fork then
/// its stored data fork follow its header.  Method 32 opens a folder (its entries follow; the header's
/// lengths are the folder's totals, not a payload) and method 33 closes it.
/// </para>
/// <para>
/// The CRCs are CRC-16/ARC (poly 0x8005 reflected, init 0): the header CRC over the header's first 110
/// bytes matches all 14 headers of the CYAC archive, and the fork CRCs match the forks
/// <c>unar</c> expanded (<c>Last Film</c> 0x6DE0, <c>Pilot Data</c> 0x2BD6) — `external:mac`, checked
/// when this reader was written (Mac cockpit-art slice S1).  A header CRC mismatch is reported
/// (<see cref="StuffItEntry.HeaderCrcMatches"/>), not thrown; an expanded fork whose CRC mismatches
/// throws.
/// </para>
/// <para>
/// Methods: 0 (stored) and 13 (StuffIt 3's LZ + Huffman, <see cref="StuffIt13"/> — slice S4) are read.
/// Every fork of the CYAC archive is method 13.
/// </para>
/// </remarks>
public sealed class StuffItArchive
{
    /// <summary>The archive header's length.</summary>
    public const int ArchiveHeaderLength = 22;

    /// <summary>An entry header's length.</summary>
    public const int EntryHeaderLength = 112;

    private StuffItArchive(ReadOnlyMemory<byte> bytes, int topLevelCount, uint archiveLength, byte version, IReadOnlyList<StuffItEntry> entries)
    {
        Bytes = bytes;
        TopLevelCount = topLevelCount;
        ArchiveLength = archiveLength;
        Version = version;
        Entries = entries;
    }

    /// <summary>The archive's bytes.</summary>
    public ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>The header's top-level entry count.</summary>
    public int TopLevelCount { get; }

    /// <summary>The header's archive length.</summary>
    public uint ArchiveLength { get; }

    /// <summary>The header's version byte.</summary>
    public byte Version { get; }

    /// <summary>Every entry header in archive order, folder starts and ends included.</summary>
    public IReadOnlyList<StuffItEntry> Entries { get; }

    /// <summary>The file entries only.</summary>
    public IEnumerable<StuffItEntry> Files => Entries.Where(e => e.Kind == StuffItEntryKind.File);

    /// <summary>Whether the bytes start like a StuffIt 1.x archive (<c>"SIT!"</c> at 0, <c>"rLau"</c> at 10).</summary>
    /// <param name="bytes">At least the first 14 bytes of a candidate.</param>
    public static bool IsStuffIt(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 14 && bytes[..4].SequenceEqual("SIT!"u8) && bytes.Slice(10, 4).SequenceEqual("rLau"u8);

    /// <summary>Reads an archive from a file.</summary>
    /// <param name="path">The <c>.sit</c> file.</param>
    public static StuffItArchive Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Parse(File.ReadAllBytes(path));
    }

    /// <summary>Walks an archive's entry headers.</summary>
    /// <param name="bytes">The archive.</param>
    /// <exception cref="InvalidDataException">Not a StuffIt 1.x archive, or damaged; the message names the offset.</exception>
    public static StuffItArchive Parse(ReadOnlyMemory<byte> bytes)
    {
        ReadOnlySpan<byte> span = bytes.Span;
        if (!IsStuffIt(span) || span.Length < ArchiveHeaderLength)
        {
            throw new InvalidDataException("not a StuffIt 1.x archive: no \"SIT!\" at offset 0x0 and \"rLau\" at offset 0xA.");
        }

        int topLevel = BinaryPrimitives.ReadUInt16BigEndian(span[4..]);
        uint archiveLength = BinaryPrimitives.ReadUInt32BigEndian(span[6..]);
        byte version = span[14];
        if (archiveLength > (uint)span.Length || archiveLength < ArchiveHeaderLength)
        {
            throw new InvalidDataException(
                $"StuffIt header at offset 0x6: archive length {archiveLength} is outside 22..{span.Length} (the bytes given).");
        }

        List<StuffItEntry> entries = [];
        Stack<(string Path, int Depth)> open = new Stack<(string Path, int Depth)>();
        int topSeen = 0;
        int pos = ArchiveHeaderLength;
        while (pos < archiveLength)
        {
            if (pos + EntryHeaderLength > archiveLength)
            {
                throw new InvalidDataException(
                    $"StuffIt entry header at offset 0x{pos:X} runs past the archive's end (0x{archiveLength:X}).");
            }

            ReadOnlySpan<byte> h = span.Slice(pos, EntryHeaderLength);
            byte rsrcMethod = h[0];
            byte dataMethod = h[1];
            int nameLength = Math.Min((int)h[2], 63);
            string name = MacRoman.Decode(h.Slice(3, nameLength));
            ushort storedCrc = BinaryPrimitives.ReadUInt16BigEndian(h[110..]);
            StuffItEntryKind kind = rsrcMethod == StuffItEntry.FolderStartMethod || dataMethod == StuffItEntry.FolderStartMethod
                ? StuffItEntryKind.FolderStart
                : rsrcMethod == StuffItEntry.FolderEndMethod || dataMethod == StuffItEntry.FolderEndMethod
                    ? StuffItEntryKind.FolderEnd
                    : StuffItEntryKind.File;

            string parent = open.Count > 0 ? open.Peek().Path : string.Empty;
            string path;
            int depth;
            if (kind == StuffItEntryKind.FolderEnd)
            {
                if (open.Count == 0)
                {
                    throw new InvalidDataException($"StuffIt entry header at offset 0x{pos:X} closes a folder that is not open.");
                }

                (path, depth) = open.Pop();
            }
            else
            {
                path = parent.Length == 0 ? name : parent + "/" + name;
                depth = open.Count;
                if (depth == 0)
                {
                    topSeen++;
                }
            }

            StuffItEntry entry = new StuffItEntry
            {
                Index = entries.Count,
                Kind = kind,
                Name = name,
                Path = path,
                Depth = depth,
                ResourceMethod = rsrcMethod,
                DataMethod = dataMethod,
                Type = MacRoman.Decode(h.Slice(66, 4)),
                Creator = MacRoman.Decode(h.Slice(70, 4)),
                FinderFlags = BinaryPrimitives.ReadUInt16BigEndian(h[74..]),
                CreationDate = BinaryPrimitives.ReadUInt32BigEndian(h[76..]),
                ModificationDate = BinaryPrimitives.ReadUInt32BigEndian(h[80..]),
                ResourceLength = BinaryPrimitives.ReadUInt32BigEndian(h[84..]),
                DataLength = BinaryPrimitives.ReadUInt32BigEndian(h[88..]),
                ResourceCompressedLength = BinaryPrimitives.ReadUInt32BigEndian(h[92..]),
                DataCompressedLength = BinaryPrimitives.ReadUInt32BigEndian(h[96..]),
                ResourceCrc = BinaryPrimitives.ReadUInt16BigEndian(h[100..]),
                DataCrc = BinaryPrimitives.ReadUInt16BigEndian(h[102..]),
                HeaderCrc = storedCrc,
                HeaderCrcMatches = Crc16Arc.Compute(h[..110]) == storedCrc,
                HeaderOffset = pos,
            };
            entries.Add(entry);

            pos += EntryHeaderLength;
            if (kind == StuffItEntryKind.FolderStart)
            {
                open.Push((path, depth));
            }
            else if (kind == StuffItEntryKind.File)
            {
                long end = (long)pos + entry.ResourceCompressedLength + entry.DataCompressedLength;
                if (end > archiveLength)
                {
                    throw new InvalidDataException(
                        $"StuffIt entry '{path}' at offset 0x{entry.HeaderOffset:X}: its stored forks ({entry.ResourceCompressedLength} + {entry.DataCompressedLength} bytes) run past the archive's end (0x{archiveLength:X}).");
                }

                pos = (int)end;
            }
        }

        if (open.Count > 0)
        {
            throw new InvalidDataException($"StuffIt archive ends at offset 0x{archiveLength:X} with folder '{open.Peek().Path}' still open.");
        }

        if (topSeen != topLevel)
        {
            throw new InvalidDataException(
                $"StuffIt header at offset 0x4 counts {topLevel} top-level entries; the walk found {topSeen}.");
        }

        return new StuffItArchive(bytes, topLevel, archiveLength, version, entries);
    }

    /// <summary>The stored (possibly compressed) bytes of an entry's resource fork.</summary>
    /// <param name="entry">A file entry of this archive.</param>
    public ReadOnlyMemory<byte> StoredResourceFork(StuffItEntry entry)
    {
        RequireFile(entry);
        return Bytes.Slice(entry.ResourceOffset, (int)entry.ResourceCompressedLength);
    }

    /// <summary>The stored (possibly compressed) bytes of an entry's data fork.</summary>
    /// <param name="entry">A file entry of this archive.</param>
    public ReadOnlyMemory<byte> StoredDataFork(StuffItEntry entry)
    {
        RequireFile(entry);
        return Bytes.Slice(entry.DataOffset, (int)entry.DataCompressedLength);
    }

    /// <summary>Expands an entry's resource fork.</summary>
    /// <param name="entry">A file entry of this archive.</param>
    /// <exception cref="NotSupportedException">The fork's compression method is not implemented.</exception>
    /// <exception cref="InvalidDataException">The expanded fork's length or CRC is wrong.</exception>
    public byte[] ReadResourceFork(StuffItEntry entry)
    {
        RequireFile(entry);
        return StuffItMethods.Expand(
            entry.ResourceMethod, StoredResourceFork(entry).Span, entry.ResourceLength, entry.ResourceCrc,
            $"the resource fork of '{entry.Path}' (stored at offset 0x{entry.ResourceOffset:X})");
    }

    /// <summary>Expands an entry's data fork.</summary>
    /// <param name="entry">A file entry of this archive.</param>
    /// <exception cref="NotSupportedException">The fork's compression method is not implemented.</exception>
    /// <exception cref="InvalidDataException">The expanded fork's length or CRC is wrong.</exception>
    public byte[] ReadDataFork(StuffItEntry entry)
    {
        RequireFile(entry);
        return StuffItMethods.Expand(
            entry.DataMethod, StoredDataFork(entry).Span, entry.DataLength, entry.DataCrc,
            $"the data fork of '{entry.Path}' (stored at offset 0x{entry.DataOffset:X})");
    }

    private void RequireFile(StuffItEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Index >= Entries.Count || !ReferenceEquals(Entries[entry.Index], entry))
        {
            throw new ArgumentException("the entry is not one of this archive's.", nameof(entry));
        }

        if (entry.Kind != StuffItEntryKind.File)
        {
            throw new ArgumentException($"'{entry.Path}' is a {entry.Kind}, which has no forks.", nameof(entry));
        }
    }
}

/// <summary>
/// The StuffIt compression methods this reader expands: stored (0) and LZ + Huffman (13).
/// </summary>
public static class StuffItMethods
{
    /// <summary>Method 0: stored.</summary>
    public const int Stored = 0;

    /// <summary>Method 13: StuffIt 3's LZ + Huffman (<see cref="StuffIt13"/>).</summary>
    public const int LzHuffman = 13;

    /// <summary>Whether a method byte can be expanded.</summary>
    /// <param name="method">The raw method byte.</param>
    public static bool IsSupported(byte method) => (method & 0x10) == 0 && (method & 0x0F) is Stored or LzHuffman;

    /// <summary>Expands one stored fork and checks its length and CRC-16/ARC.</summary>
    /// <param name="method">The raw method byte (0x10 = encrypted).</param>
    /// <param name="stored">The stored bytes.</param>
    /// <param name="length">The expanded length the header declares.</param>
    /// <param name="crc">The CRC the header declares.</param>
    /// <param name="what">Names the fork in messages.</param>
    /// <exception cref="NotSupportedException">The method is not implemented, or the fork is encrypted.</exception>
    /// <exception cref="InvalidDataException">The expanded length or CRC is wrong.</exception>
    public static byte[] Expand(byte method, ReadOnlySpan<byte> stored, uint length, ushort crc, string what)
    {
        if ((method & 0x10) != 0)
        {
            throw new NotSupportedException($"{what} is encrypted (method byte 0x{method:X2}); StuffIt encryption is not supported.");
        }

        byte[] expanded = (method & 0x0F) switch
        {
            Stored => stored.ToArray(),
            LzHuffman => ExpandLzHuffman(stored, length, what),
            int other => throw new NotSupportedException($"{what} uses StuffIt compression method {other}, which is not supported."),
        };

        if (expanded.Length != length)
        {
            throw new InvalidDataException($"{what} expands to {expanded.Length} bytes; its header says {length}.");
        }

        ushort actual = Crc16Arc.Compute(expanded);
        if (actual != crc)
        {
            throw new InvalidDataException($"{what} has CRC 0x{actual:X4}; its header says 0x{crc:X4}.");
        }

        return expanded;
    }

    // Method 13, with the stream's own complaints prefixed by the fork they are about.
    private static byte[] ExpandLzHuffman(ReadOnlySpan<byte> stored, uint length, string what)
    {
        if (length > int.MaxValue)
        {
            throw new InvalidDataException($"{what} declares {length} expanded bytes, more than this reader holds.");
        }

        // An empty fork has no mode byte to read; treat it as stored.
        if (length == 0 && stored.IsEmpty)
        {
            return [];
        }

        try
        {
            return StuffIt13.Expand(stored, (int)length);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"{what}: {ex.Message}", ex);
        }
        catch (NotSupportedException ex)
        {
            throw new NotSupportedException($"{what}: {ex.Message}", ex);
        }
    }
}

/// <summary>CRC-16/ARC: polynomial 0x8005 reflected (0xA001), initial value 0, no final XOR (`platform`).</summary>
public static class Crc16Arc
{
    private static readonly ushort[] Table = BuildTable();

    /// <summary>The CRC of some bytes.</summary>
    /// <param name="bytes">The bytes.</param>
    public static ushort Compute(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0;
        foreach (byte b in bytes)
        {
            crc = (ushort)((crc >> 8) ^ Table[(crc ^ b) & 0xFF]);
        }

        return crc;
    }

    private static ushort[] BuildTable()
    {
        ushort[] table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (c >> 1) ^ 0xA001 : c >> 1;
            }

            table[i] = (ushort)c;
        }

        return table;
    }
}
