using System.Buffers.Binary;
using System.Security.Cryptography;
using CYAC.Formats.Mac;
using CYAC.Formats.Mac.Cockpit;

namespace CYAC.Port.Transform.Input;

/// <summary>What one located Mac resource fork is to the port.</summary>
public enum MacForkRole
{
    /// <summary><c>13" Color Graphics</c>: the 640×460 cockpit class.</summary>
    Graphics13,

    /// <summary><c>12" Color Graphics</c>: the 512×360 cockpit class (and the Tiny 320×230 set).</summary>
    Graphics12,

    /// <summary><c>Extra Color Graphics</c>: the game palette <c>clut 256</c> and the other colour screens.</summary>
    Palette,

    /// <summary><c>CYAC Sounds</c>: the <c>snd </c> resources (effects 85xx, the intro 2000, the speech clips).</summary>
    Sounds,
}

/// <summary>What kind of note the Mac scan made.</summary>
public enum MacDiagnosticKind
{
    /// <summary>Another copy of a fork already found; the first copy is the one used.</summary>
    Duplicate,

    /// <summary>A copy of a class already found whose resources DIFFER from it; the first copy is used.</summary>
    Differs,

    /// <summary>A Mac file the port recognises but does not use (the B&amp;W graphics).</summary>
    NotUsed,

    /// <summary>
    /// A fork in a StuffIt compression method this build cannot expand (methods 0 and 13 are read; the
    /// others — none of which the CYAC archive uses — are named, once per archive).
    /// </summary>
    NeedsExtraction,

    /// <summary>A candidate that could not be read or is damaged.</summary>
    Unreadable,
}

/// <summary>One note the Mac scan made.</summary>
/// <param name="Kind">What kind of note.</param>
/// <param name="Provenance">Where it was met.</param>
/// <param name="Message">What to tell a person.</param>
public sealed record MacDiagnostic(MacDiagnosticKind Kind, string Provenance, string Message);

/// <summary>One claimed Mac resource fork: what it is, where it came from, and its identity.</summary>
/// <param name="Role">What the port uses it for.</param>
/// <param name="Provenance">
/// Where it was found: a path (<c>… (resource fork)</c> for a macOS named fork), or
/// <c>&lt;image&gt; › folder/file</c> for a file inside an HFS image or a StuffIt archive.
/// </param>
/// <param name="Container">The file on disk the fork was read from (the image, the archive, or the fork file).</param>
/// <param name="Fork">The parsed fork.</param>
/// <param name="Sha256">The lower-case hex SHA-256 of the fork's bytes (unwrapped).</param>
/// <param name="ResourceDigest">
/// The build-independent identity: SHA-256 over every resource sorted by type then id, each as type (4 Mac
/// Roman bytes), id (i16 BE), body length (u32 BE), body.  The CD fork and the <c>.sit</c> fork of the same file
/// share it although their fork bytes differ.
/// </param>
public sealed record MacInput(
    MacForkRole Role, string Provenance, string Container, ResourceFork Fork, string Sha256, string ResourceDigest)
{
    /// <summary>The canonical Mac file name of the role, as the manifest records it.</summary>
    public string Name => MacEditionInputs.NameOf(Role);

    /// <summary>The data tree folder the fork's resources go to: <c>13in</c>, <c>12in</c> or <c>extra</c>.</summary>
    public string Folder => MacEditionInputs.FolderOf(Role);

    /// <summary>The cockpit class, for a graphics fork.</summary>
    public MacDisplayClass? DisplayClass => Role switch
    {
        MacForkRole.Graphics13 => MacDisplayClass.Thirteen,
        MacForkRole.Graphics12 => MacDisplayClass.Twelve,
        _ => null,
    };

    /// <summary>The fork's length in bytes.</summary>
    public long Size => Fork.Fork.Length;

    /// <summary>The manifest row for this fork (role <see cref="InputRole.MacEdition"/>, no content).</summary>
    public InputFile ToInputFile() => new(Name, Provenance, Size, Sha256, InputRole.MacEdition);
}

/// <summary>The Mac edition's forks found in the drop zones — possibly none.</summary>
public sealed class MacEditionSet
{
    /// <summary>Creates a set.</summary>
    /// <param name="inputs">The claimed forks, at most one per role.</param>
    /// <param name="diagnostics">Everything else the scan noticed.</param>
    /// <param name="recognisedContainers">Every file on disk in which the scan recognised a Mac fork.</param>
    public MacEditionSet(
        IReadOnlyList<MacInput> inputs, IReadOnlyList<MacDiagnostic> diagnostics, IReadOnlyList<string> recognisedContainers)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        Inputs = [.. inputs.OrderBy(i => i.Role)];
        Diagnostics = diagnostics;
        RecognisedContainers = recognisedContainers;
    }

    /// <summary>A set with nothing in it.</summary>
    public static MacEditionSet Empty { get; } = new([], [], []);

    /// <summary>The claimed forks in role order (13", 12", palette).</summary>
    public IReadOnlyList<MacInput> Inputs { get; }

    /// <summary>Notes about duplicates, unused and unreadable files.</summary>
    public IReadOnlyList<MacDiagnostic> Diagnostics { get; }

    /// <summary>
    /// Every file on disk that held a recognised Mac fork — the files the DOS scan's "extract it first"
    /// note must not be shown for.
    /// </summary>
    public IReadOnlyList<string> RecognisedContainers { get; }

    /// <summary>True when no fork was claimed.</summary>
    public bool IsEmpty => Inputs.Count == 0;

    /// <summary>The fork of a role, or null.</summary>
    /// <param name="role">The role.</param>
    public MacInput? Find(MacForkRole role) => Inputs.FirstOrDefault(i => i.Role == role);

    /// <summary>The graphics forks, largest class first.</summary>
    public IReadOnlyList<MacInput> Graphics => [.. Inputs.Where(i => i.DisplayClass is not null)];

    /// <summary>The palette fork, or null.</summary>
    public MacInput? Palette => Find(MacForkRole.Palette);

    /// <summary>
    /// One line for a dashboard: <c>13" + 12" (sources/Mac/….iso), palette ✓</c>, or
    /// <c>not found (optional)</c>.
    /// </summary>
    /// <param name="show">Shortens a provenance for display.</param>
    public string Describe(Func<string, string>? show = null)
    {
        if (IsEmpty)
        {
            return "not found (optional)";
        }

        show ??= s => s;
        List<MacInput> graphics = [.. Graphics];
        string classes = graphics.Count == 0
            ? "no cockpit class"
            : string.Join(" + ", graphics.Select(g => g.DisplayClass!.Label));
        string[] containers = [.. Inputs.Select(i => show(i.Container)).Distinct(StringComparer.Ordinal)];
        string palette = Palette is null ? "palette ✗ (Extra Color Graphics not found)" : "palette ✓";
        return $"{classes} ({string.Join(", ", containers)}), {palette}";
    }
}

/// <summary>
/// The optional Mac-edition locate pass: sniffs the drop zones for resource forks, HFS images
/// and StuffIt archives, and claims the graphics forks by CONTENT.
/// </summary>
/// <remarks>
/// <para>
/// It runs beside <see cref="InputSet"/>, not inside its size/hash catalogue: a Mac fork is recognised by
/// the resources it holds, whatever it is called and however it is wrapped.  A fork with
/// <c>PICT 12000..12005</c> + <c>ckof 20000..20005</c> + <c>dial 1000..1005</c> is a cockpit graphics
/// class, the class read from <c>PICT 12000</c>'s width (640 = 13", 512 = 12"); a fork with
/// <c>clut 256</c> is the palette source.  The B&amp;W file (compiled <c>CODE</c> canopies, no
/// <c>ckof</c>) is recognised and not used.
/// </para>
/// <para>
/// Every regular file's first bytes are sniffed before anything is read whole: an HFS image
/// (Apple partition map <c>"PM"</c> at 0x200, or <c>"BD"</c> at 0x400) is opened through a stream and
/// only its <c>CYAC</c> files' resource forks are read; a StuffIt archive is walked and its <c>CYAC</c>
/// forks expanded (stored or method 13; another method is reported, not read); a raw fork, AppleSingle or AppleDouble file is read whole only when
/// its header is consistent with the file's length.  macOS named forks are probed for empty data forks.
/// Files over 1 GB are skipped.  Absent is fine: the scan answers an empty set.
/// </para>
/// </remarks>
public static class MacEditionInputs
{
    /// <summary>Files larger than this are not sniffed.</summary>
    public const long MaxFileBytes = 1L << 30;

    /// <summary>Forks and archives larger than this are not read whole.</summary>
    public const long MaxForkBytes = 64L * 1024 * 1024;

    /// <summary>How many bytes of each file are read to decide what it is.</summary>
    public const int SniffBytes = 0x402;

    /// <summary>The panel, canopy and dial ids a graphics class must hold (aircraft index 0..5).</summary>
    public const int Aircraft = 6;

    /// <summary>The canonical Mac file name of a role.</summary>
    /// <param name="role">The role.</param>
    public static string NameOf(MacForkRole role) => role switch
    {
        MacForkRole.Graphics13 => "13\" Color Graphics",
        MacForkRole.Graphics12 => "12\" Color Graphics",
        MacForkRole.Sounds => "CYAC Sounds",
        _ => "Extra Color Graphics",
    };

    /// <summary>The data tree folder of a role.</summary>
    /// <param name="role">The role.</param>
    public static string FolderOf(MacForkRole role) => role switch
    {
        MacForkRole.Graphics13 => MacDisplayClass.Thirteen.Name,
        MacForkRole.Graphics12 => MacDisplayClass.Twelve.Name,
        MacForkRole.Sounds => "sounds",
        _ => "extra",
    };

    /// <summary>Searches locations (directories, searched recursively, or single files) for the Mac edition.</summary>
    /// <param name="locations">The drop zones; missing ones are skipped.</param>
    public static MacEditionSet Scan(IReadOnlyList<string> locations)
    {
        ArgumentNullException.ThrowIfNull(locations);
        Scanner scanner = new Scanner();
        foreach (string location in locations)
        {
            string full = Path.GetFullPath(location);
            if (File.Exists(full))
            {
                scanner.Sniff(full);
            }
            else if (Directory.Exists(full))
            {
                EnumerationOptions options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MaxRecursionDepth = InputSet.MaxDirectoryDepth,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
                };
                int seen = 0;
                foreach (string path in Directory.EnumerateFiles(full, "*", options).Order(StringComparer.Ordinal))
                {
                    if (++seen > InputSet.MaxEntries)
                    {
                        break;
                    }

                    scanner.Sniff(path);
                }
            }
        }

        return scanner.Finish();
    }

    /// <summary>What a parsed fork is to the port, or null for anything else (B&amp;W is noted by the caller).</summary>
    /// <param name="fork">The fork.</param>
    public static MacForkRole? Identify(ResourceFork fork)
    {
        ArgumentNullException.ThrowIfNull(fork);
        bool graphics = Enumerable.Range(0, Aircraft).All(i =>
            fork.Find("PICT", (short)(12000 + i)) is not null
            && fork.Find("ckof", (short)(20000 + i)) is not null
            && fork.Find("dial", (short)(1000 + i)) is not null);
        if (graphics)
        {
            return MacDisplayClass.FromPanelWidth(PanelWidth(fork)) switch
            {
                { } c when c == MacDisplayClass.Thirteen => MacForkRole.Graphics13,
                { } c when c == MacDisplayClass.Twelve => MacForkRole.Graphics12,
                _ => null,
            };
        }

        if (fork.Find("snd ", 8500) is not null && !fork.OfType("PICT").Any())
        {
            return MacForkRole.Sounds;
        }

        return fork.Find("clut", 256) is not null ? MacForkRole.Palette : null;
    }

    /// <summary>Whether a fork is the B&amp;W graphics file (compiled canopies, no <c>ckof</c>).</summary>
    /// <param name="fork">The fork.</param>
    public static bool IsBlackAndWhite(ResourceFork fork)
    {
        ArgumentNullException.ThrowIfNull(fork);
        return fork.Find("CODE", 20000) is not null && fork.Find("PICT", 12000) is not null && fork.Find("ckof", 20000) is null;
    }

    /// <summary>The build-independent identity of a fork's resources (see <see cref="MacInput.ResourceDigest"/>).</summary>
    /// <param name="fork">The fork.</param>
    public static string ResourceDigest(ResourceFork fork)
    {
        ArgumentNullException.ThrowIfNull(fork);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[10];
        foreach (ResourceEntry entry in fork.Entries.OrderBy(e => e.Type, StringComparer.Ordinal).ThenBy(e => e.Id))
        {
            byte[] type = MacRoman.Encode(entry.Type);
            if (type.Length != 4)
            {
                throw new InvalidDataException($"resource type '{entry.Type}' is not four characters");
            }

            type.CopyTo(header);
            BinaryPrimitives.WriteInt16BigEndian(header[4..], entry.Id);
            BinaryPrimitives.WriteUInt32BigEndian(header[6..], (uint)entry.Body.Length);
            hash.AppendData(header);
            hash.AppendData(entry.Body.Span);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>The width of a fork's <c>PICT 12000</c> frame, or 0.</summary>
    /// <param name="fork">The fork.</param>
    public static int PanelWidth(ResourceFork fork)
    {
        ArgumentNullException.ThrowIfNull(fork);
        ReadOnlySpan<byte> body = fork.Find("PICT", 12000) is { } panel ? panel.Body.Span : default;
        return body.Length >= 10
            ? BinaryPrimitives.ReadInt16BigEndian(body[8..]) - BinaryPrimitives.ReadInt16BigEndian(body[4..])
            : 0;
    }

    private sealed record Candidate(MacForkRole Role, int Depth, string Provenance, string Container, ResourceFork Fork);

    private sealed class Scanner
    {
        private readonly List<Candidate> _candidates = [];
        private readonly List<MacDiagnostic> _diagnostics = [];
        private readonly HashSet<string> _containers = new(StringComparer.Ordinal);

        public void Sniff(string path)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                if (info.Length > MaxFileBytes)
                {
                    return;
                }

                if (info.Length == 0)
                {
                    ProbeNamedFork(path);
                    return;
                }

                byte[] head = new byte[(int)Math.Min(SniffBytes, info.Length)];
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    stream.ReadExactly(head);
                }

                if (StuffItArchive.IsStuffIt(head))
                {
                    Archive(path, info.Length);
                }
                else if (IsDiskImage(head) && Image(path))
                {
                    // walked as a volume
                }
                else if (LooksLikeForkFile(head, info.Length))
                {
                    // Also reached by a file whose 'PM'/'BD' signature was a coincidence: a raw fork with
                    // those bytes at 0x200/0x400 inside a resource body is still a fork.
                    if (info.Length <= MaxForkBytes)
                    {
                        Consider(File.ReadAllBytes(path), path, path, depth: 0);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                           or NotSupportedException or ArgumentException or OverflowException)
            {
                // One damaged or hostile file never ends the search: the walk of an HFS
                // catalogue or a StuffIt directory can fail after it opened, not only while opening.
                _diagnostics.Add(new MacDiagnostic(MacDiagnosticKind.Unreadable, path, $"could not be read: {ex.Message}"));
            }
        }

        public MacEditionSet Finish()
        {
            List<MacInput> chosen = [];
            foreach (IGrouping<MacForkRole, Candidate> group in _candidates
                         .OrderBy(c => c.Depth)
                         .ThenBy(c => c.Provenance, StringComparer.Ordinal)
                         .GroupBy(c => c.Role))
            {
                Candidate first = group.First();
                string digest = ResourceDigest(first.Fork);
                chosen.Add(new MacInput(
                    group.Key, first.Provenance, first.Container, first.Fork,
                    Convert.ToHexStringLower(SHA256.HashData(first.Fork.Fork.Span)), digest));
                foreach (Candidate other in group.Skip(1))
                {
                    bool same = string.Equals(ResourceDigest(other.Fork), digest, StringComparison.Ordinal);
                    _diagnostics.Add(new MacDiagnostic(
                        same ? MacDiagnosticKind.Duplicate : MacDiagnosticKind.Differs,
                        other.Provenance,
                        same
                            ? $"another copy of {NameOf(group.Key)}; using {first.Provenance}"
                            : $"a copy of {NameOf(group.Key)} whose resources differ from {first.Provenance}, which is used"));
                }
            }

            // An archive this build cannot expand is only worth a word while a role is still missing.
            bool complete = Enum.GetValues<MacForkRole>().Where(role => role != MacForkRole.Sounds).All(role => chosen.Any(c => c.Role == role));
            List<MacDiagnostic> diagnostics = complete
                ? [.. _diagnostics.Where(d => d.Kind != MacDiagnosticKind.NeedsExtraction)]
                : _diagnostics;
            return new MacEditionSet(chosen, diagnostics, [.. _containers.Order(StringComparer.Ordinal)]);
        }

        private static bool IsDiskImage(ReadOnlySpan<byte> head) =>
            (head.Length >= 0x202 && head[0x200] == (byte)'P' && head[0x201] == (byte)'M')
            || (head.Length >= 0x402 && head[0x400] == (byte)'B' && head[0x401] == (byte)'D');

        // A raw fork's header is consistent with the file's length, or the file is AppleSingle/AppleDouble.
        private static bool LooksLikeForkFile(ReadOnlySpan<byte> head, long length)
        {
            if (head.Length < 16)
            {
                return false;
            }

            uint magic = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (magic is ResourceFork.AppleSingleMagic or ResourceFork.AppleDoubleMagic)
            {
                return true;
            }

            ulong dataOffset = BinaryPrimitives.ReadUInt32BigEndian(head);
            ulong mapOffset = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
            ulong dataLength = BinaryPrimitives.ReadUInt32BigEndian(head[8..]);
            ulong mapLength = BinaryPrimitives.ReadUInt32BigEndian(head[12..]);
            return dataOffset >= 16 && mapLength >= 30 && dataOffset + dataLength <= mapOffset
                   && mapOffset + mapLength <= (ulong)length;
        }

        private void ProbeNamedFork(string path)
        {
            string named = Path.Combine(path, "..namedfork", "rsrc");
            if (!File.Exists(named))
            {
                return;
            }

            long length = new FileInfo(named).Length;
            if (length is > 0 and <= MaxForkBytes)
            {
                Consider(File.ReadAllBytes(named), $"{path} (resource fork)", path, depth: 0);
            }
        }

        // False when the file is not an HFS volume after all, so the caller can still try it as a fork.
        private bool Image(string path)
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            HfsVolume volume;
            try
            {
                volume = HfsVolume.Open(stream);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or EndOfStreamException)
            {
                if (!LooksLikeForkFile(ReadHead(stream), stream.Length))
                {
                    _diagnostics.Add(new MacDiagnostic(MacDiagnosticKind.Unreadable, path, $"looks like a Mac disk image but could not be opened: {ex.Message}"));
                }

                return false;
            }

            foreach (HfsFile file in volume.EnumerateFiles())
            {
                if (file.ResourceForkLength is <= 0 or > MaxForkBytes
                    || !string.Equals(file.Creator, "CYAC", StringComparison.Ordinal))
                {
                    continue;
                }

                string at = path + InputSet.ProvenanceSeparator + (file.Path.Length > 0 ? file.Path : file.Name);
                try
                {
                    Consider(file.ReadResourceFork(), at, path, depth: 1);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or EndOfStreamException)
                {
                    _diagnostics.Add(new MacDiagnostic(MacDiagnosticKind.Unreadable, at, $"its resource fork could not be read: {ex.Message}"));
                }
            }

            return true;
        }

        private static byte[] ReadHead(Stream stream)
        {
            byte[] head = new byte[(int)Math.Min(SniffBytes, stream.Length)];
            stream.Position = 0;
            stream.ReadExactly(head);
            return head;
        }

        private void Archive(string path, long length)
        {
            if (length > MaxForkBytes)
            {
                return;
            }

            StuffItArchive archive;
            try
            {
                archive = StuffItArchive.Load(path);
            }
            catch (InvalidDataException ex)
            {
                _diagnostics.Add(new MacDiagnostic(MacDiagnosticKind.Unreadable, path, $"a StuffIt archive that could not be walked: {ex.Message}"));
                return;
            }

            List<StuffItEntry> packed = [];
            foreach (StuffItEntry entry in archive.Files)
            {
                if (entry.ResourceLength == 0 || !string.Equals(entry.Creator, "CYAC", StringComparison.Ordinal))
                {
                    continue;
                }

                string at = path + InputSet.ProvenanceSeparator + entry.Path;
                if (!StuffItMethods.IsSupported(entry.ResourceMethod))
                {
                    packed.Add(entry);
                    _containers.Add(path);
                    continue;
                }

                try
                {
                    Consider(archive.ReadResourceFork(entry), at, path, depth: 1);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                    _diagnostics.Add(new MacDiagnostic(MacDiagnosticKind.Unreadable, at, $"its resource fork could not be expanded: {ex.Message}"));
                }
            }

            // ONE line per archive, not one per fork (the shipped .sit has seven).
            if (packed.Count > 0)
            {
                string methods = string.Join("/", packed.Select(e => e.ResourceCompression).Distinct());
                string names = string.Join(", ", packed.Select(e => e.Path[(e.Path.LastIndexOf('/') + 1)..]));
                _diagnostics.Add(new MacDiagnostic(
                    MacDiagnosticKind.NeedsExtraction, path,
                    $"{packed.Count} resource fork(s) use StuffIt method {methods}, which this build cannot expand yet " +
                    $"({names}); extract the archive (e.g. `unar -k visible`) or use the CD image"));
            }
        }

        private void Consider(byte[] bytes, string provenance, string container, int depth)
        {
            if (!ResourceFork.TryParse(bytes, out ResourceFork? fork) || fork is null)
            {
                return;
            }

            if (IsBlackAndWhite(fork))
            {
                _containers.Add(container);
                _diagnostics.Add(new MacDiagnostic(
                    MacDiagnosticKind.NotUsed, provenance, "the B&W graphics (1-bit, compiled canopies) — recognised, not used"));
                return;
            }

            if (Identify(fork) is not { } role)
            {
                return;
            }

            _containers.Add(container);
            _candidates.Add(new Candidate(role, depth, provenance, container, fork));
        }
    }
}
