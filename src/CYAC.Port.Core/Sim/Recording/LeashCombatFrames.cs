using System.Buffers.Binary;
using System.Text;
using CYAC.Port.Core.Sim.Combat.Trace;

namespace CYAC.Port.Core.Sim.Recording;

/// <summary>
/// The <c>frame_end</c> (<c>CS10</c>, <c>image@0x017DF</c>) stage records of a <c>cyac-combat-trace</c> taken with
/// <c>--combat-trace-pool</c>, indexed by det step and read on demand — the combat half of the LEASHED REPLAY
/// (<see cref="TraceLeash"/>).
/// </summary>
/// <remarks>
/// <para>
/// <c>CS10</c> is the state after the whole gameplay frame (<c>hud_per_frame_draw</c> and the present done), i.e. the
/// state the next frame starts from and the one the port pins at the end of the mapped step.  A whole sortie is ≈ 30
/// KB a frame (an 18,227-frame sortie is 563 MB), so the file is NOT loaded: one pass records each <c>CS10</c>
/// record's file offset, and <see cref="TryRead"/> seeks.
/// </para>
/// <para>
/// The trace must carry the pool arena (<c>poolLen</c> &gt; 0): without the arena bytes the register file's near
/// pointers resolve to nothing.  Other stages and probe records may be present and are skipped.
/// </para>
/// </remarks>
public sealed class LeashCombatFrames : IDisposable
{
    /// <summary>The stage id pinned: <c>frame_end</c>.</summary>
    public const int FrameEndStage = 10;

    private readonly FileStream _stream;
    private readonly Dictionary<uint, long> _offsets;
    private readonly byte[] _buffer;

    private LeashCombatFrames(string path, FileStream stream, CombatTraceHeader header, Dictionary<uint, long> offsets)
    {
        Path = path;
        _stream = stream;
        Header = header;
        _offsets = offsets;
        _buffer = new byte[header.StageRecordLength];
        Steps = [.. offsets.Keys.Order()];
    }

    /// <summary>The file.</summary>
    public string Path { get; }

    /// <summary>The trace's header.</summary>
    public CombatTraceHeader Header { get; }

    /// <summary>Every step that has a <c>CS10</c> record, ascending.</summary>
    public IReadOnlyList<uint> Steps { get; }

    /// <summary>Whether <paramref name="step"/> has a <c>CS10</c> record.</summary>
    /// <param name="step">A det step.</param>
    public bool Has(uint step) => _offsets.ContainsKey(step);

    /// <summary>
    /// Reads the <c>CS10</c> record of <paramref name="step"/>.  The record's buffer is REUSED by the next call.
    /// </summary>
    /// <param name="step">A det step.</param>
    /// <param name="record">The record.</param>
    /// <returns>False when the step has none.</returns>
    public bool TryRead(uint step, out CombatTraceRecord record)
    {
        if (!_offsets.TryGetValue(step, out long offset))
        {
            record = default;
            return false;
        }

        _stream.Position = offset;
        _stream.ReadExactly(_buffer);
        record = new CombatTraceRecord(Header, _buffer, _buffer.Length);
        return true;
    }

    /// <summary>Opens and indexes a combat trace.</summary>
    /// <param name="path">The <c>.ctr</c> file.</param>
    /// <exception cref="InvalidDataException">It is not a v1 combat trace, carries no pool arena, or no <c>CS10</c>.</exception>
    public static LeashCombatFrames Open(string path)
    {
        FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            List<byte> line = new List<byte>(8192);
            while (true)
            {
                int next = stream.ReadByte();
                if (next < 0)
                {
                    throw new InvalidDataException($"{path}: the combat trace ended inside its header line.");
                }

                if (next == '\n')
                {
                    break;
                }

                line.Add((byte)next);
            }

            CombatTraceHeader header = CombatTraceHeader.Parse(Encoding.UTF8.GetString([.. line]));
            if (header.PoolLength <= 0)
            {
                throw new InvalidDataException(
                    $"{path}: the combat trace carries no pool arena (poolLen 0) - regenerate it with "
                        + "--combat-trace-pool 24576.");
            }

            Dictionary<uint, long> offsets = [];
            long position = stream.Position;
            long length = stream.Length;
            byte[] head = new byte[8];
            int stepField = header.Field("step");
            int idField = header.Field("id");
            while (position < length)
            {
                stream.Position = position;
                int read = stream.Read(head, 0, head.Length);
                if (read < head.Length)
                {
                    break;
                }

                int recordLength = header.RecordLength(head[0]);
                if (recordLength < 0 || position + recordLength > length)
                {
                    break;   // an unknown kind (a newer producer) or a truncated tail: stop, as the reader does
                }

                if (head[0] == CombatTraceHeader.KindStage && head[idField] == FrameEndStage)
                {
                    uint step = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(stepField, 4));
                    offsets.TryAdd(step, position);
                }

                position += recordLength;
            }

            if (offsets.Count == 0)
            {
                throw new InvalidDataException(
                    $"{path}: no frame_end (CS10) stage record - regenerate it with --combat-trace-stages CS10.");
            }

            return new LeashCombatFrames(path, stream, header, offsets);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _stream.Dispose();
}
