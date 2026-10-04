using System.Buffers.Binary;
using System.Globalization;
using CYAC.Port.Core.Primitives;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Trace;
using CYAC.Port.Core.Sim.Flight;
using CYAC.Port.Core.Sim.Flight.Trace;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Core.Sim.Recording;

/// <summary>What one <see cref="TraceLeash.Pin"/> did.</summary>
/// <param name="EmulatorStep">The det step pinned.</param>
/// <param name="FlightPinned">A flight frame ran in that step and the player was pinned to its <c>S7</c>.</param>
/// <param name="CombatPinned">A <c>CS10</c> record exists for that step and the register file and arena were pinned to it.</param>
public readonly record struct LeashPin(uint EmulatorStep, bool FlightPinned, bool CombatPinned);

/// <summary>A pin that could not be made exact: the leashed replay stops rather than continue past it.</summary>
public sealed class LeashPinningException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="step">The det step.</param>
    /// <param name="message">What failed.</param>
    public LeashPinningException(uint step, string message)
        : base(string.Create(CultureInfo.InvariantCulture, $"leash: pinning failed at emulator step {step:N0}: {message}"))
    {
        Step = step;
    }

    /// <summary>The det step whose pin failed.</summary>
    public uint Step { get; }
}

/// <summary>
/// The LEASHED REPLAY's engine: pins a running port session to the genuine machine's recorded state, one det step at
/// a time, so the port renders the emulator's own sortie exact by construction.
/// </summary>
/// <remarks>
/// <para>
/// <b>The mapping.</b>  Port step <c>k</c> ↔ det step <c>FirstStep + k</c>: one port step per emulator step, gaps
/// included (a step in which the flight chain did not run — the ESC menu, a scene load — HOLDS the pinned state), so
/// the port's simulated clock and the emulator's det clock stay in lockstep and a side-by-side video lines up.  The
/// session's state BEFORE its first step is the first frame's pin (<see cref="PinInitial"/>).
/// </para>
/// <para>
/// <b>The flight half</b> (always): the aircraft master block is replaced through the codec
/// (<see cref="AircraftMasterCodec.ApplyMasterBytes"/>) from the frame's <c>S7</c>, the player world object from its
/// 64-byte window, and the flight window (axes, calibration, the kernel's outputs) from its globals.  Every pin is
/// then CHECKED: the codec writes the port's aircraft back over a copy of <c>S7</c> and the two must be identical, and
/// the player's six pose fields must read back — anything else throws <see cref="LeashPinningException"/>.
/// </para>
/// <para>
/// <b>The combat half</b> (with a pool-carrying <c>.ctr</c>): every DGROUP window of the <c>CS10</c> record is
/// written into the session's register file and the pool arena is replaced by the record's own arena image at its own
/// base (<see cref="PoolArena.LoadImage"/>), so everything the renderer, the HUD and the sound path read is the
/// genuine machine's.  The <c>g_prng_state [0x07A8]</c> word travels with the register file, i.e. the random word is
/// re-seeded every frame.
/// </para>
/// </remarks>
public sealed class TraceLeash : IDisposable
{
    private readonly byte[] _check = new byte[AircraftMasterCodec.MasterBytes];

    /// <summary>Creates a leash over one span of a recording.</summary>
    /// <param name="flight">The flight trace's frames.</param>
    /// <param name="combat">The combat trace's <c>CS10</c> records, or null (the pool then re-simulates).</param>
    /// <param name="firstStep">The det step of port step 0 — a step with a flight frame.</param>
    /// <param name="lastStep">The last det step to replay.</param>
    /// <param name="aircraftIndex">The Hangar slot the session was opened for; a frame flying another is a pinning failure.</param>
    /// <exception cref="ArgumentException">The span is empty or its first step has no flight frame.</exception>
    public TraceLeash(LeashFlightFrames flight, LeashCombatFrames? combat, uint firstStep, uint lastStep, int aircraftIndex)
    {
        ArgumentNullException.ThrowIfNull(flight);
        if (lastStep < firstStep || !flight.TryGet(firstStep, out _))
        {
            throw new ArgumentException(
                $"the leash span {firstStep}..{lastStep} must start on a flight frame", nameof(firstStep));
        }

        Flight = flight;
        Combat = combat;
        FirstStep = firstStep;
        LastStep = lastStep;
        AircraftIndex = aircraftIndex;
    }

    /// <summary>The Hangar slot the session flies.</summary>
    public int AircraftIndex { get; }

    /// <summary>The flight trace's frames.</summary>
    public LeashFlightFrames Flight { get; }

    /// <summary>The combat trace's records, or null.</summary>
    public LeashCombatFrames? Combat { get; }

    /// <summary>The det step of port step 0.</summary>
    public uint FirstStep { get; }

    /// <summary>The last det step.</summary>
    public uint LastStep { get; }

    /// <summary>How many port steps the span holds.</summary>
    public uint StepCount => LastStep - FirstStep;

    /// <summary>Steps whose flight half was pinned.</summary>
    public long FlightPins { get; private set; }

    /// <summary>Steps whose combat half was pinned.</summary>
    public long CombatPins { get; private set; }

    /// <summary>Steps with no flight frame (the flight half held).</summary>
    public long FlightHolds { get; private set; }

    /// <summary>Register-file bytes a trace window carried that the session's register file does not cover (never written).</summary>
    public long UncoveredRegisterBytes { get; private set; }

    /// <summary>The det step of a port step.</summary>
    /// <param name="portStep">The port step (the session's steps run).</param>
    public uint EmulatorStepOf(long portStep) => (uint)(FirstStep + portStep);

    /// <summary>Pins the state the session starts from: port step 0 = the first frame's.</summary>
    /// <param name="flight">The session's flight state.</param>
    /// <param name="combat">The session's combat state, or null.</param>
    public LeashPin PinInitial(FlightKernelState flight, CombatSessionState? combat) => Pin(0, flight, combat);

    /// <summary>
    /// Pins the state after port step <paramref name="portStep"/> (<c>FirstStep + portStep</c>): the flight half from that
    /// step's frame when one ran (else held), the combat half from that step's <c>CS10</c> when the leash has a combat
    /// trace and the step has one (else held).
    /// </summary>
    /// <param name="portStep">The port step, 0..<see cref="StepCount"/>.</param>
    /// <param name="flight">The session's flight state (mutated).</param>
    /// <param name="combat">The session's combat state (mutated), or null.</param>
    /// <exception cref="LeashPinningException">A pin did not read back exactly, or a frame names another aircraft.</exception>
    public LeashPin Pin(long portStep, FlightKernelState flight, CombatSessionState? combat) =>
        Pin(portStep, flight, combat?.Registers, combat?.Arena);

    /// <summary>
    /// <see cref="Pin(long, FlightKernelState, CombatSessionState?)"/> over a bare register file and arena (the
    /// tests' shape).
    /// </summary>
    /// <param name="portStep">The port step.</param>
    /// <param name="flight">The flight state (mutated).</param>
    /// <param name="registers">The register file (mutated), or null.</param>
    /// <param name="arena">The pool arena (mutated), or null.</param>
    /// <exception cref="LeashPinningException">A pin did not read back exactly, or a frame names another aircraft.</exception>
    public LeashPin Pin(long portStep, FlightKernelState flight, CombatRegisters? registers, PoolArena? arena)
    {
        ArgumentNullException.ThrowIfNull(flight);
        uint step = EmulatorStepOf(portStep);
        bool flown = false;
        if (Flight.TryGet(step, out LeashFlightFrame frame))
        {
            PinFlight(step, frame.Post, flight);
            FlightPins++;
            flown = true;
        }
        else
        {
            FlightHolds++;
        }

        bool fought = false;
        if (Combat is not null && registers is not null && arena is not null && Combat.TryRead(step, out CombatTraceRecord record))
        {
            PinCombat(step, record, registers, arena);
            CombatPins++;
            fought = true;
        }

        return new LeashPin(step, flown, fought);
    }

    /// <summary>
    /// The player's pose from an <c>S7</c> record into the session's own pool arena — the no-<c>.ctr</c> mode, where the
    /// pool re-simulates around a pinned player and must see him where the genuine machine had him.
    /// </summary>
    /// <param name="post">The frame's <c>S7</c>.</param>
    /// <param name="combat">The session's combat state.</param>
    public static void PinPlayerObject(in FlightTraceRecord post, CombatSessionState combat)
    {
        ArgumentNullException.ThrowIfNull(combat);
        ushort player = combat.Registers.PlayerObjectRef;
        if (player != 0 && combat.Arena.Covers((ushort)(player + 0x06), 0x12))
        {
            post.PlayerObject.Slice(0x06, 0x12).CopyTo(combat.Arena.Span((ushort)(player + 0x06), 0x12));
        }
    }

    private void PinFlight(uint step, in FlightTraceRecord post, FlightKernelState state)
    {
        int aircraft = post.GlobalWord(FlightTraceSeed.ActiveAircraftGlobal);
        if (aircraft != AircraftIndex)
        {
            throw new LeashPinningException(step, string.Create(
                CultureInfo.InvariantCulture,
                $"the frame flies aircraft {aircraft}, the session was opened for {AircraftIndex}"));
        }

        ReadOnlySpan<byte> master = post.Master;
        AircraftMasterCodec.ApplyMasterBytes(master, state.Aircraft);

        ReadOnlySpan<byte> window = post.PlayerObject;
        WorldObjectPose(window, out int x, out int y, out int z, out ushort heading, out ushort pitch, out ushort roll);
        state.Player.X = x;
        state.Player.Y = y;
        state.Player.Z = z;
        state.Player.Heading = new Angle(heading);
        state.Player.Pitch = new Angle(pitch);
        state.Player.Roll = new Angle(roll);

        FlightInputs inputs = state.Window;
        inputs.Calibration = FlightTraceSeed.ReadCalibration(post);
        ReadOnlySpan<byte> outputs = post.Global(FlightTraceSeed.KernelOutputsGlobal);
        inputs.JoystickX = BinaryPrimitives.ReadInt16LittleEndian(outputs);
        inputs.JoystickY = BinaryPrimitives.ReadInt16LittleEndian(outputs[0x02..]);
        inputs.CachedAirspeedHi = BinaryPrimitives.ReadInt16LittleEndian(outputs[0x06..]);
        inputs.VerticalSpeed = BinaryPrimitives.ReadInt32LittleEndian(outputs[0x08..]);
        inputs.GroundProximityFlag = outputs[0x0C];
        inputs.WindDriftAccumulator = unchecked((short)post.GlobalWord("g_wind_drift_accumulator"));

        // The CHECK: the codec writes the port's aircraft back over a copy of S7 — identical, or the
        // pin is not exact (a field the codec models did not take, or took differently).
        master.CopyTo(_check);
        AircraftMasterCodec.WriteMasterBytes(state.Aircraft, _check);
        for (int i = 0; i < _check.Length; i++)
        {
            if (_check[i] != master[i])
            {
                throw new LeashPinningException(step, string.Create(
                    CultureInfo.InvariantCulture,
                    $"S7 master +0x{i:X3} reads back 0x{_check[i]:X2}, the record holds 0x{master[i]:X2}"));
            }
        }

        if (state.Player.X != x || state.Player.Y != y || state.Player.Z != z
            || state.Player.Heading.Units != heading || state.Player.Pitch.Units != pitch || state.Player.Roll.Units != roll)
        {
            throw new LeashPinningException(step, "the player world object's pose did not read back");
        }
    }

    private void PinCombat(uint step, in CombatTraceRecord record, CombatRegisters registers, PoolArena arena)
    {
        ReadOnlySpan<byte> bytes = record.Bytes;
        foreach (CombatTraceGlobal window in record.Header.Globals.Values)
        {
            if (!registers.Covers(window.DgroupOffset, window.Length))
            {
                UncoveredRegisterBytes += window.Length;
                continue;
            }

            registers.Write(window.DgroupOffset, bytes.Slice(window.RecordOffset, window.Length));
        }

        ushort baseOffset = PoolArenaCodec.BaseOffset(record.Global("g_mesh_pool_arena_descriptor"));
        arena.LoadImage(record.Pool, baseOffset);

        // The CHECK: the list head and the player's object must resolve inside the pinned arena.
        ushort player = registers.PlayerObjectRef;
        if (player != 0 && !arena.Covers(player, 0x18))
        {
            throw new LeashPinningException(step, string.Create(
                CultureInfo.InvariantCulture,
                $"the player object 0x{player:X4} is outside the pinned arena [0x{baseOffset:X4}, +{record.Pool.Length})"));
        }
    }

    private static void WorldObjectPose(
        ReadOnlySpan<byte> window, out int x, out int y, out int z, out ushort heading, out ushort pitch, out ushort roll)
    {
        x = BinaryPrimitives.ReadInt32LittleEndian(window[0x06..]);
        y = BinaryPrimitives.ReadInt32LittleEndian(window[0x0A..]);
        z = BinaryPrimitives.ReadInt32LittleEndian(window[0x0E..]);
        heading = BinaryPrimitives.ReadUInt16LittleEndian(window[0x12..]);
        pitch = BinaryPrimitives.ReadUInt16LittleEndian(window[0x14..]);
        roll = BinaryPrimitives.ReadUInt16LittleEndian(window[0x16..]);
    }

    /// <inheritdoc/>
    public void Dispose() => Combat?.Dispose();
}
