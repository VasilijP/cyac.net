using System.Buffers.Binary;

namespace CYAC.Formats.Mac;

/// <summary>One entry of an Apple partition map.</summary>
/// <param name="Index">The entry's block number in the map (1-based: block 0 is the driver descriptor).</param>
/// <param name="StartBlock">pmPyPartStart — the partition's first block.</param>
/// <param name="BlockCount">pmPartBlkCnt — its length in blocks.</param>
/// <param name="BlockSize">The size of a block, in bytes (512 unless the driver descriptor says otherwise).</param>
/// <param name="Name">pmPartName.</param>
/// <param name="Type">pmParType (<c>Apple_HFS</c>, <c>Apple_partition_map</c>, <c>Apple_Driver43</c>, …).</param>
public sealed record ApplePartition(int Index, long StartBlock, long BlockCount, int BlockSize, string Name, string Type)
{
    /// <summary>The partition's first byte in the image.</summary>
    public long ByteOffset => StartBlock * BlockSize;

    /// <summary>The partition's length in bytes.</summary>
    public long ByteLength => BlockCount * BlockSize;

    /// <summary>Whether this is an HFS partition.</summary>
    public bool IsHfs => string.Equals(Type, HfsVolume.HfsPartitionType, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override string ToString() => $"partition @ block {StartBlock} ({BlockCount} blocks) '{Name}' {Type}";
}

/// <summary>One extent of a fork: a run of allocation blocks.</summary>
/// <param name="StartBlock">The first allocation block.</param>
/// <param name="BlockCount">The number of allocation blocks.</param>
public readonly record struct HfsExtent(int StartBlock, int BlockCount);

/// <summary>A folder of an HFS volume.</summary>
public sealed class HfsFolder
{
    internal HfsFolder(uint id, uint parentId, string name)
    {
        Id = id;
        ParentId = parentId;
        Name = name;
    }

    /// <summary>The directory id (2 = root).</summary>
    public uint Id { get; }

    /// <summary>The parent's directory id (1 for the root).</summary>
    public uint ParentId { get; }

    /// <summary>The folder's name, Mac Roman.</summary>
    public string Name { get; }

    /// <summary>The path from the root, <c>/</c>-separated; empty for the root.</summary>
    public string Path { get; internal set; } = string.Empty;

    /// <summary>The sub-folders, in catalog order (HFS's case-insensitive name order).</summary>
    public IReadOnlyList<HfsFolder> Folders => FolderList;

    /// <summary>The files, in catalog order.</summary>
    public IReadOnlyList<HfsFile> Files => FileList;

    internal List<HfsFolder> FolderList { get; } = [];

    internal List<HfsFile> FileList { get; } = [];

    /// <inheritdoc/>
    public override string ToString() => $"[{Name}] {Folders.Count} folders, {Files.Count} files";
}

/// <summary>A file of an HFS volume: its Finder info and its two forks.</summary>
public sealed class HfsFile
{
    private readonly HfsVolume _volume;

    internal HfsFile(HfsVolume volume, uint id, uint parentId, string name)
    {
        _volume = volume;
        Id = id;
        ParentId = parentId;
        Name = name;
    }

    /// <summary>The file number (filFlNum).</summary>
    public uint Id { get; }

    /// <summary>The containing folder's id.</summary>
    public uint ParentId { get; }

    /// <summary>The file's name, Mac Roman.</summary>
    public string Name { get; }

    /// <summary>The path from the root, <c>/</c>-separated.</summary>
    public string Path { get; internal set; } = string.Empty;

    /// <summary>The Finder file type (<c>"APPL"</c>, <c>"CYgr"</c>, <c>"TEXT"</c>).</summary>
    public string Type { get; internal init; } = string.Empty;

    /// <summary>The Finder creator (<c>"CYAC"</c>).</summary>
    public string Creator { get; internal init; } = string.Empty;

    /// <summary>The Finder flags word.</summary>
    public ushort FinderFlags { get; internal init; }

    /// <summary>The data fork's logical length (filLgLen).</summary>
    public long DataForkLength { get; internal init; }

    /// <summary>The resource fork's logical length (filRLgLen).</summary>
    public long ResourceForkLength { get; internal init; }

    /// <summary>Creation date, seconds since 1904-01-01 local time.</summary>
    public uint CreationDate { get; internal init; }

    /// <summary>Modification date, seconds since 1904-01-01 local time.</summary>
    public uint ModificationDate { get; internal init; }

    /// <summary>The data fork's first three extents as the catalog record holds them (filExtRec).</summary>
    public IReadOnlyList<HfsExtent> DataExtents { get; internal init; } = [];

    /// <summary>The resource fork's first three extents as the catalog record holds them (filRExtRec).</summary>
    public IReadOnlyList<HfsExtent> ResourceExtents { get; internal init; } = [];

    /// <summary>Reads the data fork (its logical length).</summary>
    /// <exception cref="InvalidDataException">The fork's extents are damaged.</exception>
    public byte[] ReadDataFork() => _volume.ReadFork(this, resource: false);

    /// <summary>Reads the resource fork (its logical length).</summary>
    /// <exception cref="InvalidDataException">The fork's extents are damaged.</exception>
    public byte[] ReadResourceFork() => _volume.ReadFork(this, resource: true);

    /// <summary>Every extent of a fork, the overflow records included, in file order.</summary>
    /// <param name="resource">True for the resource fork.</param>
    public IReadOnlyList<HfsExtent> AllExtents(bool resource) => _volume.ForkExtents(this, resource);

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Name} type={Type} creator={Creator} data={DataForkLength} rsrc={ResourceForkLength}";
}

/// <summary>
/// A read-only HFS ("Mac OS Standard") volume over a random-access stream: the catalog walked into a
/// folder tree, forks read on demand.
/// </summary>
/// <remarks>
/// <para>
/// The image may carry an Apple partition map — block 0 the driver descriptor (<c>"ER"</c>, block size
/// u16 at +2; may be zero), entries of 512 bytes from block 1 with <c>"PM"</c>, pmMapBlkCnt at +4,
/// pmPyPartStart at +8, pmPartBlkCnt at +12, pmPartName at +16 and pmParType at +48 — and the first
/// <c>Apple_HFS</c> partition holding a volume is opened; or it is a bare volume.  Either way the Master
/// Directory Block is volume byte 0x400 (Inside Macintosh: Files ch. 2, pp. 2-60..2-64, `platform`):
/// drSigWord <c>"BD"</c>, drNmAlBlks +18, drAlBlkSiz +20, drAlBlSt +28 (sectors), drVN +36, drXTFlSize
/// +130, drXTExtRec +134, drCTFlSize +146, drCTExtRec +150.  Allocation block N starts at sector
/// drAlBlSt + N·(drAlBlkSiz/512) of the volume.
/// </para>
/// <para>
/// The catalog and extents-overflow files are B-trees of 512-byte nodes (header node 0: firstLeaf at
/// record +10, nodeSize +18); the catalog's leaves are walked along fLink, and a fork whose three
/// catalog extents do not cover it continues in the extents-overflow tree under the key (fork type
/// 0x00/0xFF, file id, first allocation block of the continuation).  The two B-tree files are read into
/// memory (a CD's are a few hundred KB); fork contents are read from the stream when asked for, so a 381
/// MB CD image is never loaded whole.  Reference walk of the partition map: cmd_hfs</c>.
/// </para>
/// <para>
/// Not thread-safe with respect to the stream beyond the lock this class takes around each read; the
/// caller keeps the stream open for the volume's lifetime.
/// </para>
/// </remarks>
public sealed class HfsVolume
{
    /// <summary>The partition type of an HFS partition.</summary>
    public const string HfsPartitionType = "Apple_HFS";

    /// <summary>The MDB signature <c>"BD"</c>.</summary>
    public const ushort HfsSignature = 0x4244;

    /// <summary>The root folder's directory id.</summary>
    public const uint RootFolderId = 2;

    private const int SectorSize = 512;
    private const int MdbOffset = 0x400;
    private const uint ExtentsFileId = 3;
    private const uint CatalogFileId = 4;

    private readonly Stream _stream;
    private readonly long _volumeOffset;
    private readonly long _firstBlockSector;
    private readonly Dictionary<(byte Fork, uint FileId, int StartBlock), HfsExtent[]> _overflow = new();

    private HfsVolume(Stream stream, long volumeOffset, ApplePartition? partition, IReadOnlyList<ApplePartition> partitions)
    {
        _stream = stream;
        _volumeOffset = volumeOffset;
        Partition = partition;
        Partitions = partitions;

        byte[] mdb = ReadAt(volumeOffset + MdbOffset, SectorSize, "the master directory block");
        ushort signature = BinaryPrimitives.ReadUInt16BigEndian(mdb);
        if (signature != HfsSignature)
        {
            throw new InvalidDataException(
                $"no HFS volume: signature 0x{signature:X4} at image offset 0x{volumeOffset + MdbOffset:X} (expected 0x4244 \"BD\").");
        }

        AllocationBlockCount = BinaryPrimitives.ReadUInt16BigEndian(mdb.AsSpan(18));
        AllocationBlockSize = BinaryPrimitives.ReadUInt32BigEndian(mdb.AsSpan(20));
        _firstBlockSector = BinaryPrimitives.ReadUInt16BigEndian(mdb.AsSpan(28));
        if (AllocationBlockSize == 0 || AllocationBlockSize % SectorSize != 0)
        {
            throw new InvalidDataException(
                $"HFS MDB at image offset 0x{volumeOffset + MdbOffset + 20:X}: allocation block size {AllocationBlockSize} is not a positive multiple of 512.");
        }

        int nameLength = Math.Min((int)mdb[36], 27);
        Name = MacRoman.Decode(mdb.AsSpan(37, nameLength));
        CreationDate = BinaryPrimitives.ReadUInt32BigEndian(mdb.AsSpan(2));
        ModificationDate = BinaryPrimitives.ReadUInt32BigEndian(mdb.AsSpan(6));

        uint extentsSize = BinaryPrimitives.ReadUInt32BigEndian(mdb.AsSpan(130));
        HfsExtent[] extentsExtents = ReadExtentRecord(mdb, 134);
        uint catalogSize = BinaryPrimitives.ReadUInt32BigEndian(mdb.AsSpan(146));
        HfsExtent[] catalogExtents = ReadExtentRecord(mdb, 150);

        byte[] extentsTree = ReadExtents(extentsExtents, extentsSize, "the extents-overflow file");
        LoadOverflow(extentsTree);

        List<HfsExtent> catalogAll = ChainExtents(0x00, CatalogFileId, catalogExtents, catalogSize, "the catalog file");
        byte[] catalogTree = ReadExtents(catalogAll, catalogSize, "the catalog file");
        Root = LoadCatalog(catalogTree);
    }

    /// <summary>The volume name (drVN).</summary>
    public string Name { get; }

    /// <summary>The volume's creation date (drCrDate), seconds since 1904-01-01.</summary>
    public uint CreationDate { get; }

    /// <summary>The volume's last-modification date (drLsMod), seconds since 1904-01-01.</summary>
    public uint ModificationDate { get; }

    /// <summary>drNmAlBlks.</summary>
    public int AllocationBlockCount { get; }

    /// <summary>drAlBlkSiz, bytes.</summary>
    public uint AllocationBlockSize { get; }

    /// <summary>The partition the volume was found in, or null for a bare volume.</summary>
    public ApplePartition? Partition { get; }

    /// <summary>The image's whole partition map (empty for a bare volume).</summary>
    public IReadOnlyList<ApplePartition> Partitions { get; }

    /// <summary>Where the volume starts in the image, bytes.</summary>
    public long VolumeOffset => _volumeOffset;

    /// <summary>The root folder (id 2).</summary>
    public HfsFolder Root { get; }

    /// <summary>Every file of the volume, depth-first in catalog order.</summary>
    public IEnumerable<HfsFile> EnumerateFiles() => EnumerateFiles(Root);

    /// <summary>The file at a <c>/</c>-separated path from the root (case-insensitive, as HFS is), or null.</summary>
    /// <param name="path">The path, e.g. <c>"Air Combat/13\" Color Graphics"</c>.</param>
    public HfsFile? FindFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return EnumerateFiles().FirstOrDefault(file => string.Equals(file.Path, path.Trim('/'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Opens the HFS volume in an image: the first <c>Apple_HFS</c> partition of an Apple partition
    /// map, or a bare volume.
    /// </summary>
    /// <param name="stream">A readable, seekable stream over the image; kept open by the caller.</param>
    /// <exception cref="InvalidDataException">No HFS volume, or the volume is damaged.</exception>
    /// <exception cref="NotSupportedException">The volume is HFS+ or MFS.</exception>
    public static HfsVolume Open(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException("the stream must be readable and seekable.", nameof(stream));
        }

        IReadOnlyList<ApplePartition> partitions = ReadPartitionMap(stream);
        foreach (ApplePartition partition in partitions.Where(p => p.IsHfs))
        {
            if (SignatureAt(stream, partition.ByteOffset + MdbOffset) == HfsSignature)
            {
                return new HfsVolume(stream, partition.ByteOffset, partition, partitions);
            }
        }

        ushort bare = SignatureAt(stream, MdbOffset);
        return bare switch
        {
            HfsSignature => new HfsVolume(stream, 0, null, partitions),
            0x482B => throw new NotSupportedException("the volume is HFS+ (signature \"H+\" at offset 0x400); only HFS is read."),
            0xD2D7 => throw new NotSupportedException("the volume is MFS (signature 0xD2D7 at offset 0x400); only HFS is read."),
            _ => throw new InvalidDataException(partitions.Count > 0
                ? $"the partition map lists {partitions.Count} partitions and no Apple_HFS one holds an HFS volume (\"BD\" at partition offset 0x400)."
                : $"no Apple partition map (\"PM\" at offset 0x200) and no HFS volume (\"BD\" at offset 0x400; found 0x{bare:X4})."),
        };
    }

    /// <summary>
    /// Reads an image's Apple partition map, or answers an empty list when block 1 does not start with
    /// <c>"PM"</c>.
    /// </summary>
    /// <param name="stream">A readable, seekable stream over the image.</param>
    public static IReadOnlyList<ApplePartition> ReadPartitionMap(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] block0 = ReadRaw(stream, 0, SectorSize);
        int descriptorBlockSize = block0.Length >= 4 && block0[0] == (byte)'E' && block0[1] == (byte)'R'
            ? BinaryPrimitives.ReadUInt16BigEndian(block0.AsSpan(2))
            : SectorSize;

        // Entries sit at 512-byte strides with 512-byte units on every disk this project has seen; a
        // driver descriptor declaring larger blocks (2048-byte CD mastering) may instead space them at
        // its own block size, so that stride is tried second.
        List<int> strides = [SectorSize];
        if (descriptorBlockSize > SectorSize && descriptorBlockSize % SectorSize == 0)
        {
            strides.Add(descriptorBlockSize);
        }

        foreach (int stride in strides)
        {
            List<ApplePartition> partitions = [];
            int count = int.MaxValue;
            for (int index = 1; index <= count && index <= 256; index++)
            {
                byte[] entry = ReadRaw(stream, (long)index * stride, SectorSize);
                if (entry.Length < SectorSize || entry[0] != (byte)'P' || entry[1] != (byte)'M')
                {
                    break;
                }

                if (index == 1)
                {
                    count = (int)Math.Max(1u, BinaryPrimitives.ReadUInt32BigEndian(entry.AsSpan(4)));
                }

                partitions.Add(new ApplePartition(
                    index,
                    BinaryPrimitives.ReadUInt32BigEndian(entry.AsSpan(8)),
                    BinaryPrimitives.ReadUInt32BigEndian(entry.AsSpan(12)),
                    stride,
                    CString(entry.AsSpan(16, 32)),
                    CString(entry.AsSpan(48, 32))));
            }

            if (partitions.Count > 0)
            {
                return partitions;
            }
        }

        return [];
    }

    internal byte[] ReadFork(HfsFile file, bool resource)
    {
        long length = resource ? file.ResourceForkLength : file.DataForkLength;
        IReadOnlyList<HfsExtent> extents = ForkExtents(file, resource);
        return ReadExtents(extents, length, $"the {(resource ? "resource" : "data")} fork of '{file.Path}'");
    }

    internal IReadOnlyList<HfsExtent> ForkExtents(HfsFile file, bool resource)
    {
        long length = resource ? file.ResourceForkLength : file.DataForkLength;
        IReadOnlyList<HfsExtent> first = resource ? file.ResourceExtents : file.DataExtents;
        return ChainExtents(resource ? (byte)0xFF : (byte)0x00, file.Id, first, length, $"'{file.Path}'");
    }

    private static IEnumerable<HfsFile> EnumerateFiles(HfsFolder folder)
    {
        foreach (HfsFile file in folder.Files)
        {
            yield return file;
        }

        foreach (HfsFolder child in folder.Folders)
        {
            foreach (HfsFile file in EnumerateFiles(child))
            {
                yield return file;
            }
        }
    }

    private List<HfsExtent> ChainExtents(byte forkType, uint fileId, IReadOnlyList<HfsExtent> first, long length, string what)
    {
        long needed = (length + AllocationBlockSize - 1) / AllocationBlockSize;
        List<HfsExtent> extents = [];
        long covered = 0;
        foreach (HfsExtent extent in first)
        {
            if (extent.BlockCount == 0 || covered >= needed)
            {
                break;
            }

            extents.Add(extent);
            covered += extent.BlockCount;
        }

        while (covered < needed)
        {
            if (!_overflow.TryGetValue((forkType, fileId, (int)covered), out HfsExtent[]? more))
            {
                throw new InvalidDataException(
                    $"{what} (file id {fileId}, fork 0x{forkType:X2}) needs {needed} allocation blocks; its extents cover {covered} and the extents-overflow tree has no record starting at block {covered}.");
            }

            long before = covered;
            foreach (HfsExtent extent in more)
            {
                if (extent.BlockCount == 0 || covered >= needed)
                {
                    break;
                }

                extents.Add(extent);
                covered += extent.BlockCount;
            }

            if (covered == before)
            {
                throw new InvalidDataException(
                    $"{what}: the extents-overflow record for file id {fileId} at block {before} is empty.");
            }
        }

        return extents;
    }

    private byte[] ReadExtents(IReadOnlyList<HfsExtent> extents, long length, string what)
    {
        if (length > int.MaxValue)
        {
            throw new InvalidDataException($"{what}: {length} bytes is too long to read into memory.");
        }

        // Check that the extents reach the length inside the image BEFORE allocating: a damaged catalog
        // may claim a fork of up to 2 GB over a huge allocation block size.
        long reachable = 0;
        long imageLength = _stream.Length;
        foreach (HfsExtent extent in extents)
        {
            if (reachable >= length)
            {
                break;
            }

            long extentAt = _volumeOffset + (_firstBlockSector * SectorSize) + ((long)extent.StartBlock * AllocationBlockSize);
            long extentTake = Math.Min((long)extent.BlockCount * AllocationBlockSize, length - reachable);
            if (extentAt + extentTake > imageLength)
            {
                throw new InvalidDataException(
                    $"{what}: extent {extent.StartBlock}+{extent.BlockCount} ({extentTake} bytes at image offset 0x{extentAt:X}) runs past the image's end (0x{imageLength:X}).");
            }

            reachable += extentTake;
        }

        if (reachable < length)
        {
            throw new InvalidDataException($"{what}: its extents hold {reachable} of its {length} bytes.");
        }

        byte[] result = new byte[length];
        long done = 0;
        foreach (HfsExtent extent in extents)
        {
            if (done >= length)
            {
                break;
            }

            if (extent.StartBlock + (long)extent.BlockCount > AllocationBlockCount && AllocationBlockCount > 0)
            {
                throw new InvalidDataException(
                    $"{what}: extent {extent.StartBlock}+{extent.BlockCount} runs past the volume's {AllocationBlockCount} allocation blocks.");
            }

            long offset = _volumeOffset + (_firstBlockSector * SectorSize) + ((long)extent.StartBlock * AllocationBlockSize);
            long take = Math.Min((long)extent.BlockCount * AllocationBlockSize, length - done);
            byte[] chunk = ReadAt(offset, (int)take, what);
            chunk.CopyTo(result, done);
            done += take;
        }

        if (done < length)
        {
            throw new InvalidDataException($"{what}: its extents hold {done} of its {length} bytes.");
        }

        return result;
    }

    private byte[] ReadAt(long offset, int length, string what)
    {
        byte[] buffer;
        lock (_stream)
        {
            buffer = ReadRaw(_stream, offset, length);
        }

        if (buffer.Length < length)
        {
            throw new InvalidDataException(
                $"{what}: {length} bytes at image offset 0x{offset:X} run past the image's end (0x{_stream.Length:X}).");
        }

        return buffer;
    }

    private static byte[] ReadRaw(Stream stream, long offset, int length)
    {
        if (offset >= stream.Length)
        {
            return [];
        }

        int available = (int)Math.Min(length, stream.Length - offset);
        byte[] buffer = new byte[available];
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static ushort SignatureAt(Stream stream, long offset)
    {
        byte[] two = ReadRaw(stream, offset, 2);
        return two.Length == 2 ? BinaryPrimitives.ReadUInt16BigEndian(two) : (ushort)0;
    }

    private static string CString(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return MacRoman.Decode(end < 0 ? bytes : bytes[..end]);
    }

    private static HfsExtent[] ReadExtentRecord(ReadOnlySpan<byte> bytes, int at)
    {
        HfsExtent[] extents = new HfsExtent[3];
        for (int i = 0; i < 3; i++)
        {
            extents[i] = new HfsExtent(
                BinaryPrimitives.ReadUInt16BigEndian(bytes[(at + i * 4)..]),
                BinaryPrimitives.ReadUInt16BigEndian(bytes[(at + i * 4 + 2)..]));
        }

        return extents;
    }

    private void LoadOverflow(byte[] tree)
    {
        if (tree.Length == 0)
        {
            return;
        }

        foreach ((byte[] node, int nodeIndex, int recordAt, int recordEnd) in LeafRecords(tree, "the extents-overflow tree"))
        {
            // Key: keyLen u8 (7), forkType u8, fileId u32, startBlock u16; then 3 extents.
            int keyLength = node[recordAt];
            int dataAt = recordAt + 1 + keyLength;
            dataAt += dataAt & 1; // the data record is word-aligned after the key
            if (keyLength < 7 || dataAt + 12 > recordEnd)
            {
                throw new InvalidDataException(
                    $"extents-overflow node {nodeIndex}: record at node offset 0x{recordAt:X} has key length {keyLength} and does not fit.");
            }

            byte fork = node[recordAt + 1];
            uint fileId = BinaryPrimitives.ReadUInt32BigEndian(node.AsSpan(recordAt + 2));
            int start = BinaryPrimitives.ReadUInt16BigEndian(node.AsSpan(recordAt + 6));
            _overflow[(fork, fileId, start)] = ReadExtentRecord(node, dataAt);
        }
    }

    private HfsFolder LoadCatalog(byte[] tree)
    {
        Dictionary<uint, HfsFolder> folders = new Dictionary<uint, HfsFolder>();
        List<HfsFile> files = [];
        foreach ((byte[] node, int nodeIndex, int recordAt, int recordEnd) in LeafRecords(tree, "the catalog"))
        {
            // Key: keyLen u8, reserved u8, parentId u32, name (Pascal); data record word-aligned after it.
            int keyLength = node[recordAt];
            if (keyLength == 0)
            {
                continue; // a deleted record
            }

            if (keyLength < 6 || recordAt + 1 + keyLength > recordEnd)
            {
                throw new InvalidDataException(
                    $"catalog node {nodeIndex}: record at node offset 0x{recordAt:X} has key length {keyLength} and does not fit.");
            }

            uint parentId = BinaryPrimitives.ReadUInt32BigEndian(node.AsSpan(recordAt + 2));
            int nameLength = Math.Min((int)node[recordAt + 6], keyLength - 6);
            string name = MacRoman.Decode(node.AsSpan(recordAt + 7, nameLength));
            int at = recordAt + 1 + keyLength;
            at += at & 1;
            if (at >= recordEnd)
            {
                throw new InvalidDataException($"catalog node {nodeIndex}: record at node offset 0x{recordAt:X} has no data.");
            }

            switch (node[at])
            {
                case 1:
                    RequireRecord(at, 70, recordEnd, nodeIndex, "folder");
                    uint folderId = BinaryPrimitives.ReadUInt32BigEndian(node.AsSpan(at + 6));
                    folders[folderId] = new HfsFolder(folderId, parentId, name);
                    break;
                case 2:
                    RequireRecord(at, 102, recordEnd, nodeIndex, "file");
                    ReadOnlySpan<byte> r = node.AsSpan(at);
                    files.Add(new HfsFile(this, BinaryPrimitives.ReadUInt32BigEndian(r[20..]), parentId, name)
                    {
                        Type = MacRoman.Decode(r.Slice(4, 4)),
                        Creator = MacRoman.Decode(r.Slice(8, 4)),
                        FinderFlags = BinaryPrimitives.ReadUInt16BigEndian(r[12..]),
                        DataForkLength = BinaryPrimitives.ReadUInt32BigEndian(r[26..]),
                        ResourceForkLength = BinaryPrimitives.ReadUInt32BigEndian(r[36..]),
                        CreationDate = BinaryPrimitives.ReadUInt32BigEndian(r[44..]),
                        ModificationDate = BinaryPrimitives.ReadUInt32BigEndian(r[48..]),
                        DataExtents = ReadExtentRecord(r, 74),
                        ResourceExtents = ReadExtentRecord(r, 86),
                    });
                    break;
                case 3:
                case 4:
                    break; // thread records: the key/name pairs are already in the folder and file records
                default:
                    throw new InvalidDataException(
                        $"catalog node {nodeIndex}: record at node offset 0x{at:X} has type {node[at]} (expected 1..4).");
            }
        }

        if (!folders.TryGetValue(RootFolderId, out HfsFolder? root))
        {
            throw new InvalidDataException("the catalog has no root folder (directory id 2).");
        }

        foreach (HfsFolder folder in folders.Values)
        {
            if (folder.Id != RootFolderId && folders.TryGetValue(folder.ParentId, out HfsFolder? parent))
            {
                parent.FolderList.Add(folder);
            }
        }

        foreach (HfsFile file in files)
        {
            if (folders.TryGetValue(file.ParentId, out HfsFolder? parent))
            {
                parent.FileList.Add(file);
            }
        }

        AssignPaths(root, string.Empty, 0);
        return root;
    }

    private static void AssignPaths(HfsFolder folder, string path, int depth)
    {
        if (depth > 1000)
        {
            throw new InvalidDataException("the catalog's folder tree is more than 1000 levels deep (a parent cycle).");
        }

        folder.Path = path;
        foreach (HfsFile file in folder.FileList)
        {
            file.Path = path.Length == 0 ? file.Name : path + "/" + file.Name;
        }

        foreach (HfsFolder child in folder.FolderList)
        {
            AssignPaths(child, path.Length == 0 ? child.Name : path + "/" + child.Name, depth + 1);
        }
    }

    private static void RequireRecord(int at, int length, int end, int nodeIndex, string kind)
    {
        if (at + length > end)
        {
            throw new InvalidDataException(
                $"catalog node {nodeIndex}: {kind} record at node offset 0x{at:X} is shorter than {length} bytes.");
        }
    }

    // Walks a B-tree's leaf chain from the header's firstLeaf along fLink, yielding each record's
    // (node, node index, record start, record end) — the end is the next record's offset or the
    // offset table's start.
    private static IEnumerable<(byte[] Node, int Index, int RecordAt, int RecordEnd)> LeafRecords(byte[] tree, string what)
    {
        if (tree.Length < SectorSize)
        {
            throw new InvalidDataException($"{what} is {tree.Length} bytes, shorter than its header node.");
        }

        if ((sbyte)tree[8] != 1)
        {
            throw new InvalidDataException($"{what}: node 0 has kind {(sbyte)tree[8]} at tree offset 0x8, not a header node (1).");
        }

        uint firstLeaf = BinaryPrimitives.ReadUInt32BigEndian(tree.AsSpan(14 + 10));
        int nodeSize = BinaryPrimitives.ReadUInt16BigEndian(tree.AsSpan(14 + 18));
        if (nodeSize < 64 || nodeSize > tree.Length || tree.Length % nodeSize != 0)
        {
            throw new InvalidDataException($"{what}: node size {nodeSize} at tree offset 0x20 does not divide the tree's {tree.Length} bytes.");
        }

        int nodeCount = tree.Length / nodeSize;
        HashSet<uint> seen = [];
        uint current = firstLeaf;
        while (current != 0)
        {
            if (current >= nodeCount || !seen.Add(current))
            {
                throw new InvalidDataException($"{what}: leaf link to node {current} is out of range or loops ({nodeCount} nodes).");
            }

            byte[] node = tree.AsSpan((int)current * nodeSize, nodeSize).ToArray();
            if ((sbyte)node[8] != -1)
            {
                throw new InvalidDataException(
                    $"{what}: node {current} (tree offset 0x{current * nodeSize:X}) has kind {(sbyte)node[8]}, not a leaf (-1).");
            }

            int records = BinaryPrimitives.ReadUInt16BigEndian(node.AsSpan(10));
            int tableStart = nodeSize - 2 * (records + 1);
            if (tableStart < 14)
            {
                throw new InvalidDataException($"{what}: node {current} claims {records} records, more than fit.");
            }

            for (int i = 0; i < records; i++)
            {
                int start = BinaryPrimitives.ReadUInt16BigEndian(node.AsSpan(nodeSize - 2 * (i + 1)));
                int end = BinaryPrimitives.ReadUInt16BigEndian(node.AsSpan(nodeSize - 2 * (i + 2)));
                if (start < 14 || end > tableStart || end < start)
                {
                    throw new InvalidDataException(
                        $"{what}: node {current} record {i} spans node offsets 0x{start:X}..0x{end:X}, outside 0xE..0x{tableStart:X}.");
                }

                yield return (node, (int)current, start, end);
            }

            current = BinaryPrimitives.ReadUInt32BigEndian(node.AsSpan(0));
        }
    }
}
