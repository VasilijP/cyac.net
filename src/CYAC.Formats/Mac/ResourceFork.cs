using System.Buffers.Binary;

namespace CYAC.Formats.Mac;

/// <summary>How a resource fork reached the reader.</summary>
public enum ResourceForkWrapping
{
    /// <summary>The bytes are the fork itself — a CD fork copied out of HFS, or macOS's <c>..namedfork/rsrc</c>.</summary>
    Raw,

    /// <summary>An AppleSingle container (magic <c>0x00051600</c>, RFC 1740) holding the fork as entry 2.</summary>
    AppleSingle,

    /// <summary>An AppleDouble header file (magic <c>0x00051607</c>, RFC 1740) — what <c>unar -k visible</c> writes as <c>*.rsrc</c>.</summary>
    AppleDouble,
}

/// <summary>One resource of a fork: its type, id, name, attributes and body.</summary>
/// <param name="Type">
/// The four-character type code, Mac Roman, trailing spaces KEPT (<c>"PICT"</c>, <c>"box "</c>, <c>"snd "</c>).
/// </param>
/// <param name="Id">The resource id (signed).</param>
/// <param name="Name">The resource name, Mac Roman, or null when the reference has none (name offset -1).</param>
/// <param name="Attributes">
/// The reference's attribute byte: 0x40 sysHeap, 0x20 purgeable, 0x10 locked, 0x08 protected,
/// 0x04 preload, 0x02 changed, 0x01 compressed (Inside Macintosh: More Macintosh Toolbox 1-122, `platform`).
/// </param>
/// <param name="DataOffset">
/// The reference's data offset as stored: relative to the fork's data area, pointing at the body's u32 length
/// word (<c>data_rel_offset</c> in's manifest).
/// </param>
/// <param name="BodyOffset">
/// Where the body's first byte sits in the fork: data-area offset + <see cref="DataOffset"/> + 4
/// (<c>fork_offset</c> in the manifest) — the offset a citation into the fork names.
/// </param>
/// <param name="Body">The resource's bytes (a slice of the fork, not a copy).</param>
public sealed record ResourceEntry(
    string Type,
    short Id,
    string? Name,
    byte Attributes,
    int DataOffset,
    int BodyOffset,
    ReadOnlyMemory<byte> Body)
{
    /// <inheritdoc/>
    public override string ToString() =>
        $"'{Type}' {Id,6} {Body.Length,8} B" + (Name is null ? string.Empty : $" \"{Name}\"");
}

/// <summary>
/// A classic Macintosh resource fork, parsed: every resource of its map with its body.
/// </summary>
/// <remarks>
/// <para>
/// Layout (Inside Macintosh: More Macintosh Toolbox ch. 1 "Resource Manager", pp. 1-121..1-124,
/// `platform`; all big-endian):
/// </para>
/// <list type="bullet">
/// <item>header <c>+0</c> data offset u32, <c>+4</c> map offset u32, <c>+8</c> data length u32,
/// <c>+12</c> map length u32 (then system/application bytes up to the data area);</item>
/// <item>data area: per resource a u32 length and the body;</item>
/// <item>map: <c>+0</c> a copy of the header (16 B), handle u32, file reference u16, map attributes u16,
/// <c>+24</c> type-list offset u16 and <c>+26</c> name-list offset u16 (both from the map start); the type
/// list is (count − 1) u16 then 8-byte entries (type, (count − 1) u16, reference-list offset u16 from the
/// type list); a reference is 12 bytes (id i16, name offset i16 or −1, attributes u8, data offset u24,
/// handle u32); a name is a Pascal string at name-list + name offset.</item>
/// </list>
/// <para>
/// Reference behaviour: <c>load_fork</c> / <c>parse_full</c>; a type count of <c>0xFFFF</c> is an empty
/// map there and here.  The fork is kept as the memory it was given; bodies are slices of it.
/// </para>
/// </remarks>
public sealed class ResourceFork
{
    /// <summary>AppleSingle's magic number (RFC 1740).</summary>
    public const uint AppleSingleMagic = 0x00051600;

    /// <summary>AppleDouble's magic number (RFC 1740).</summary>
    public const uint AppleDoubleMagic = 0x00051607;

    /// <summary>The AppleSingle/AppleDouble entry id of the resource fork (RFC 1740).</summary>
    public const uint ResourceForkEntryId = 2;

    private const int HeaderLength = 16;
    private const int MinimumMapLength = 30;

    private ResourceFork(
        ReadOnlyMemory<byte> fork,
        ResourceForkWrapping wrapping,
        int forkOffset,
        int dataOffset,
        int dataLength,
        int mapOffset,
        int mapLength,
        ushort mapAttributes,
        bool headerCopyMatches,
        IReadOnlyList<ResourceEntry> entries,
        IReadOnlyList<string> types)
    {
        Fork = fork;
        Wrapping = wrapping;
        ForkOffset = forkOffset;
        DataAreaOffset = dataOffset;
        DataAreaLength = dataLength;
        MapOffset = mapOffset;
        MapLength = mapLength;
        MapAttributes = mapAttributes;
        MapHeaderCopyMatches = headerCopyMatches;
        Entries = entries;
        Types = types;
    }

    /// <summary>The fork's bytes (unwrapped).</summary>
    public ReadOnlyMemory<byte> Fork { get; }

    /// <summary>The container the fork came in.</summary>
    public ResourceForkWrapping Wrapping { get; }

    /// <summary>Where the fork starts in the bytes that were parsed (0 for a raw fork).</summary>
    public int ForkOffset { get; }

    /// <summary>The header's data-area offset.</summary>
    public int DataAreaOffset { get; }

    /// <summary>The header's data-area length.</summary>
    public int DataAreaLength { get; }

    /// <summary>The header's map offset.</summary>
    public int MapOffset { get; }

    /// <summary>The header's map length.</summary>
    public int MapLength { get; }

    /// <summary>The map's attribute word (0x80 read-only, 0x40 compact, 0x20 changed).</summary>
    public ushort MapAttributes { get; }

    /// <summary>
    /// Whether the map's first 16 bytes repeat the fork header.  Informational: every CYAC fork has
    /// the copy, but the Resource Manager does not require it, so a mismatch is not damage.
    /// </summary>
    public bool MapHeaderCopyMatches { get; }

    /// <summary>The resources in map order (type-list order, then reference-list order).</summary>
    public IReadOnlyList<ResourceEntry> Entries { get; }

    /// <summary>The type codes in type-list order.</summary>
    public IReadOnlyList<string> Types { get; }

    /// <summary>The resource of a type and id, or null.</summary>
    /// <param name="type">The four-character type, trailing spaces included (<c>"box "</c>).</param>
    /// <param name="id">The id.</param>
    public ResourceEntry? Find(string type, short id)
    {
        ArgumentNullException.ThrowIfNull(type);
        foreach (ResourceEntry entry in Entries)
        {
            if (entry.Id == id && string.Equals(entry.Type, type, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>Every resource of a type, in map order.</summary>
    /// <param name="type">The four-character type, trailing spaces included.</param>
    public IEnumerable<ResourceEntry> OfType(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return Entries.Where(entry => string.Equals(entry.Type, type, StringComparison.Ordinal));
    }

    /// <summary>
    /// Parses a resource fork given raw or wrapped in AppleSingle/AppleDouble.
    /// </summary>
    /// <param name="bytes">The fork, or the AppleSingle/AppleDouble file holding it.</param>
    /// <exception cref="InvalidDataException">
    /// The bytes are neither; the message names the offending offset.
    /// </exception>
    public static ResourceFork Parse(ReadOnlyMemory<byte> bytes)
    {
        (ReadOnlyMemory<byte> fork, ResourceForkWrapping wrapping, int forkOffset) = Unwrap(bytes);
        return ParseRaw(fork, wrapping, forkOffset);
    }

    /// <summary>Parses a resource fork, answering false instead of throwing on bytes that are not one.</summary>
    /// <param name="bytes">The fork, or the AppleSingle/AppleDouble file holding it.</param>
    /// <param name="fork">The parsed fork, or null.</param>
    public static bool TryParse(ReadOnlyMemory<byte> bytes, out ResourceFork? fork)
    {
        try
        {
            fork = Parse(bytes);
            return true;
        }
        catch (InvalidDataException)
        {
            fork = null;
            return false;
        }
    }

    /// <summary>
    /// Whether the bytes look like a resource fork (raw or wrapped) — the header check only, without
    /// walking the map;
    /// </summary>
    /// <param name="bytes">The candidate bytes.</param>
    public static bool LooksLikeFork(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4)
        {
            uint magic = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            if (magic is AppleSingleMagic or AppleDoubleMagic)
            {
                return true;
            }
        }

        return HeaderProblem(bytes) is null;
    }

    /// <summary>
    /// Loads the resource fork of a file, trying in order: the path itself (a raw fork or an
    /// AppleSingle/AppleDouble file), macOS's <c>&lt;path&gt;/..namedfork/rsrc</c>, the AppleDouble
    /// sibling <c>._&lt;name&gt;</c> and the sibling <c>&lt;name&gt;.rsrc</c>.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <exception cref="FileNotFoundException">No candidate holds a resource fork.</exception>
    public static ResourceFork Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return TryLoad(path, out ResourceFork? fork, out _)
            ? fork!
            : throw new FileNotFoundException($"{path}: no resource fork found (tried {string.Join(", ", Candidates(path))}).", path);
    }

    /// <summary>
    /// Loads the resource fork of a file (see <see cref="Load"/>), answering false when none of the
    /// candidates holds one.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="fork">The fork, or null.</param>
    /// <param name="source">The candidate path it was read from, or null.</param>
    public static bool TryLoad(string path, out ResourceFork? fork, out string? source)
    {
        ArgumentNullException.ThrowIfNull(path);
        foreach (string candidate in Candidates(path))
        {
            byte[] bytes;
            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                bytes = File.ReadAllBytes(candidate);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (bytes.Length > 0 && TryParse(bytes, out fork))
            {
                source = candidate;
                return true;
            }
        }

        fork = null;
        source = null;
        return false;
    }

    /// <summary>The paths <see cref="Load"/> tries, in order.</summary>
    /// <param name="path">The file.</param>
    public static IReadOnlyList<string> Candidates(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string directory = Path.GetDirectoryName(path) ?? string.Empty;
        string name = Path.GetFileName(path);
        return
        [
            path,
            Path.Combine(path, "..namedfork", "rsrc"),
            Path.Combine(directory, "._" + name),
            path + ".rsrc",
        ];
    }

    private static (ReadOnlyMemory<byte> Fork, ResourceForkWrapping Wrapping, int Offset) Unwrap(ReadOnlyMemory<byte> bytes)
    {
        ReadOnlySpan<byte> span = bytes.Span;
        if (span.Length < 4)
        {
            return (bytes, ResourceForkWrapping.Raw, 0);
        }

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(span);
        if (magic is not (AppleSingleMagic or AppleDoubleMagic))
        {
            return (bytes, ResourceForkWrapping.Raw, 0);
        }

        ResourceForkWrapping wrapping = magic == AppleSingleMagic ? ResourceForkWrapping.AppleSingle : ResourceForkWrapping.AppleDouble;

        // magic u32, version u32, 16 filler bytes, entry count u16, then {id, offset, length} u32 triples.
        const int countAt = 24;
        if (span.Length < countAt + 2)
        {
            throw new InvalidDataException($"{wrapping} header truncated at offset 0x{span.Length:X} (the entry count is at 0x{countAt:X}).");
        }

        int count = BinaryPrimitives.ReadUInt16BigEndian(span[countAt..]);
        for (int i = 0; i < count; i++)
        {
            int at = countAt + 2 + i * 12;
            if (at + 12 > span.Length)
            {
                throw new InvalidDataException($"{wrapping} entry {i} at offset 0x{at:X} runs past the end (0x{span.Length:X}).");
            }

            uint id = BinaryPrimitives.ReadUInt32BigEndian(span[at..]);
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(span[(at + 4)..]);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(span[(at + 8)..]);
            if (id != ResourceForkEntryId)
            {
                continue;
            }

            if ((ulong)offset + length > (ulong)span.Length)
            {
                throw new InvalidDataException(
                    $"{wrapping} resource-fork entry at offset 0x{at:X} points at 0x{offset:X}+{length} past the end (0x{span.Length:X}).");
            }

            return (bytes.Slice((int)offset, (int)length), wrapping, (int)offset);
        }

        throw new InvalidDataException($"{wrapping} header at offset 0x0 lists {count} entries and none is the resource fork (id 2).");
    }

    // The header rules of looks_like_fork, made strict: both areas inside the buffer, the data area
    // ending no later than the map starts.
    private static string? HeaderProblem(ReadOnlySpan<byte> fork)
    {
        if (fork.Length < HeaderLength)
        {
            return $"fork is {fork.Length} bytes, shorter than its 16-byte header (offset 0x0)";
        }

        ulong dataOffset = BinaryPrimitives.ReadUInt32BigEndian(fork);
        ulong mapOffset = BinaryPrimitives.ReadUInt32BigEndian(fork[4..]);
        ulong dataLength = BinaryPrimitives.ReadUInt32BigEndian(fork[8..]);
        ulong mapLength = BinaryPrimitives.ReadUInt32BigEndian(fork[12..]);
        if (dataOffset < HeaderLength)
        {
            return $"header at offset 0x0: data offset 0x{dataOffset:X} overlaps the header";
        }

        if (mapLength < MinimumMapLength)
        {
            return $"header at offset 0xC: map length {mapLength} is shorter than a map header ({MinimumMapLength})";
        }

        if (mapOffset + mapLength > (ulong)fork.Length)
        {
            return $"header at offset 0x4: map 0x{mapOffset:X}+{mapLength} runs past the fork's end (0x{fork.Length:X})";
        }

        if (dataOffset + dataLength > mapOffset)
        {
            return $"header at offset 0x0: data area 0x{dataOffset:X}+{dataLength} runs into the map at 0x{mapOffset:X}";
        }

        return null;
    }

    private static ResourceFork ParseRaw(ReadOnlyMemory<byte> memory, ResourceForkWrapping wrapping, int forkOffset)
    {
        ReadOnlySpan<byte> fork = memory.Span;
        if (HeaderProblem(fork) is { } problem)
        {
            throw new InvalidDataException($"not a resource fork: {problem}.");
        }

        int dataOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(fork);
        int mapOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(fork[4..]);
        int dataLength = (int)BinaryPrimitives.ReadUInt32BigEndian(fork[8..]);
        int mapLength = (int)BinaryPrimitives.ReadUInt32BigEndian(fork[12..]);
        ReadOnlySpan<byte> map = fork.Slice(mapOffset, mapLength);

        bool headerCopyMatches = map[..HeaderLength].SequenceEqual(fork[..HeaderLength]);
        ushort mapAttributes = BinaryPrimitives.ReadUInt16BigEndian(map[22..]);
        int typeList = BinaryPrimitives.ReadUInt16BigEndian(map[24..]);
        int nameList = BinaryPrimitives.ReadUInt16BigEndian(map[26..]);
        if (typeList + 2 > mapLength)
        {
            throw new InvalidDataException(
                $"resource map at fork offset 0x{mapOffset:X}: type list offset 0x{typeList:X} (at 0x{mapOffset + 24:X}) is outside the {mapLength}-byte map.");
        }

        if (nameList > mapLength)
        {
            throw new InvalidDataException(
                $"resource map at fork offset 0x{mapOffset:X}: name list offset 0x{nameList:X} (at 0x{mapOffset + 26:X}) is outside the {mapLength}-byte map.");
        }

        int typeCount = (BinaryPrimitives.ReadUInt16BigEndian(map[typeList..]) + 1) & 0xFFFF;
        List<ResourceEntry> entries = new List<ResourceEntry>();
        List<string> types = new List<string>(typeCount);
        long totalReferences = 0;
        for (int t = 0; t < typeCount; t++)
        {
            int typeAt = typeList + 2 + t * 8;
            if (typeAt + 8 > mapLength)
            {
                throw new InvalidDataException(
                    $"type entry {t} at fork offset 0x{mapOffset + typeAt:X} runs past the map's end (0x{mapOffset + mapLength:X}).");
            }

            string type = MacRoman.Decode(map.Slice(typeAt, 4));
            int count = BinaryPrimitives.ReadUInt16BigEndian(map[(typeAt + 4)..]) + 1;
            int referenceList = typeList + BinaryPrimitives.ReadUInt16BigEndian(map[(typeAt + 6)..]);

            // References never share bytes in a real map, so all of them together fit the map; a crafted
            // map pointing many type entries at one long reference list would otherwise multiply entries.
            totalReferences += count;
            if (totalReferences * 12L > mapLength)
            {
                throw new InvalidDataException(
                    $"type entry {t} at fork offset 0x{mapOffset + typeAt:X} brings the map to {totalReferences} references, more than its {mapLength} bytes hold.");
            }

            types.Add(type);
            for (int r = 0; r < count; r++)
            {
                int refAt = referenceList + r * 12;
                if (refAt + 12 > mapLength)
                {
                    throw new InvalidDataException(
                        $"'{type}' reference {r} at fork offset 0x{mapOffset + refAt:X} runs past the map's end (0x{mapOffset + mapLength:X}).");
                }

                short id = BinaryPrimitives.ReadInt16BigEndian(map[refAt..]);
                short nameOffset = BinaryPrimitives.ReadInt16BigEndian(map[(refAt + 2)..]);
                byte attributes = map[refAt + 4];
                int relative = (map[refAt + 5] << 16) | (map[refAt + 6] << 8) | map[refAt + 7];

                string? name = null;
                if (nameOffset != -1)
                {
                    int nameAt = nameList + (ushort)nameOffset;
                    if (nameAt >= mapLength || nameAt + 1 + map[nameAt] > mapLength)
                    {
                        throw new InvalidDataException(
                            $"'{type}' {id}: name at fork offset 0x{mapOffset + nameAt:X} runs past the map's end (0x{mapOffset + mapLength:X}).");
                    }

                    name = MacRoman.Decode(map.Slice(nameAt + 1, map[nameAt]));
                }

                if (relative + 4 > dataLength)
                {
                    throw new InvalidDataException(
                        $"'{type}' {id}: data offset 0x{relative:X} (reference at fork offset 0x{mapOffset + refAt:X}) is outside the {dataLength}-byte data area.");
                }

                int lengthAt = dataOffset + relative;
                uint bodyLength = BinaryPrimitives.ReadUInt32BigEndian(fork[lengthAt..]);
                if ((ulong)relative + 4 + bodyLength > (ulong)dataLength)
                {
                    throw new InvalidDataException(
                        $"'{type}' {id}: body of {bodyLength} bytes at fork offset 0x{lengthAt + 4:X} runs past the data area's end (0x{dataOffset + dataLength:X}).");
                }

                entries.Add(new ResourceEntry(
                    type, id, name, attributes, relative, lengthAt + 4, memory.Slice(lengthAt + 4, (int)bodyLength)));
            }
        }

        return new ResourceFork(
            memory, wrapping, forkOffset, dataOffset, dataLength, mapOffset, mapLength, mapAttributes,
            headerCopyMatches, entries, types);
    }
}
