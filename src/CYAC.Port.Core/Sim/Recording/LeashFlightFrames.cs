using CYAC.Port.Core.Sim.Flight.Trace;

namespace CYAC.Port.Core.Sim.Recording;

/// <summary>One complete flight frame of a <c>cyac-flight-trace</c>: its <c>S0</c> and <c>S7</c> records.</summary>
/// <param name="Step">The det step the frame ran in.</param>
/// <param name="Pre">The <c>S0</c> record (<c>image@0x2A6B7</c>) — the frame's inputs.</param>
/// <param name="Post">The <c>S7</c> record (the driver's <c>retf</c>) — the state after the frame.</param>
public readonly record struct LeashFlightFrame(uint Step, FlightTraceRecord Pre, FlightTraceRecord Post);

/// <summary>One sortie of a flight trace: a run of frames opened by a scene-start frame.</summary>
/// <param name="Number">1-based.</param>
/// <param name="FirstIndex">Index of its first frame in <see cref="LeashFlightFrames.Frames"/>.</param>
/// <param name="Count">How many frames.</param>
/// <param name="FirstStep">Its first frame's step.</param>
/// <param name="LastStep">Its last frame's step.</param>
/// <param name="AircraftIndex"><c>g_active_aircraft_idx [0xC31A]</c> on its first frame.</param>
public readonly record struct LeashSortie(int Number, int FirstIndex, int Count, uint FirstStep, uint LastStep, int AircraftIndex);

/// <summary>
/// The complete frames of a flight trace, held in memory and looked up by det step, for the LEASHED REPLAY
/// (<see cref="TraceLeash"/>).
/// </summary>
/// <remarks>
/// A frame is complete when all eight stage records <c>S0..S7</c> of one step are present; probe records are skipped.
/// Only <c>S0</c> and <c>S7</c> are kept (2 × 518 B a frame).  A sortie starts at every frame whose scene dt
/// <c>g_scene_frame_dt_scaled [0xF11C]</c> is 1 — every flight re-arm runs a dt-1 scene-start frame — and
/// at the trace's first frame.
/// </remarks>
public sealed class LeashFlightFrames
{
    private readonly List<LeashFlightFrame> _frames;
    private readonly Dictionary<uint, int> _byStep;

    private LeashFlightFrames(FlightTraceHeader header, List<LeashFlightFrame> frames, List<LeashSortie> sorties)
    {
        Header = header;
        _frames = frames;
        _byStep = new Dictionary<uint, int>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            _byStep[frames[i].Step] = i;
        }

        Sorties = sorties;
    }

    /// <summary>The trace's header.</summary>
    public FlightTraceHeader Header { get; }

    /// <summary>Every complete frame, in step order.</summary>
    public IReadOnlyList<LeashFlightFrame> Frames => _frames;

    /// <summary>The sorties.</summary>
    public IReadOnlyList<LeashSortie> Sorties { get; }

    /// <summary>The frame that ran in <paramref name="step"/>, if any.</summary>
    /// <param name="step">A det step.</param>
    /// <param name="frame">The frame.</param>
    public bool TryGet(uint step, out LeashFlightFrame frame)
    {
        if (_byStep.TryGetValue(step, out int index))
        {
            frame = _frames[index];
            return true;
        }

        frame = default;
        return false;
    }

    /// <summary>Reads a flight trace.</summary>
    /// <param name="path">The <c>.ftr</c> file.</param>
    /// <exception cref="InvalidDataException">It is not a readable trace, or it holds no complete frame.</exception>
    public static LeashFlightFrames Load(string path)
    {
        using FlightTraceReader reader = FlightTraceReader.Open(path);
        List<LeashFlightFrame> frames = [];
        FlightTraceRecord? pre = null;
        uint step = uint.MaxValue;
        int seen = 0;
        foreach (FlightTraceRecord record in reader.Records())
        {
            if (record.IsProbe)
            {
                continue;
            }

            if (record.Step != step)
            {
                step = record.Step;
                seen = 0;
                pre = null;
            }

            if (record.Id != seen)
            {
                seen = -1;   // out of order / duplicated stage: this step is not a clean frame
                continue;
            }

            seen++;
            if (record.Id == 0)
            {
                pre = record.Copy();
            }
            else if (record.Id == 7 && pre is { } s0)
            {
                frames.Add(new LeashFlightFrame(step, s0, record.Copy()));
            }
        }

        if (frames.Count == 0)
        {
            throw new InvalidDataException($"{path}: the flight trace holds no complete S0..S7 frame.");
        }

        List<LeashSortie> sorties = [];
        int start = 0;
        for (int i = 1; i <= frames.Count; i++)
        {
            if (i == frames.Count || frames[i].Pre.GlobalWord("g_scene_frame_dt_scaled") == 1)
            {
                sorties.Add(new LeashSortie(
                    sorties.Count + 1,
                    start,
                    i - start,
                    frames[start].Step,
                    frames[i - 1].Step,
                    frames[start].Pre.GlobalWord(FlightTraceSeed.ActiveAircraftGlobal)));
                start = i;
            }
        }

        return new LeashFlightFrames(reader.Header, frames, sorties);
    }
}
