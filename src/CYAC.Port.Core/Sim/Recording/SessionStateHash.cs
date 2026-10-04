using System.Security.Cryptography;
using CYAC.Port.Core.Sim.Flight;
using CYAC.Port.Core.Sim.Flight.Float;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Core.Sim.Recording;

/// <summary>
/// The checkpoint hash of a mission session: everything the simulation carries from one step to the next
/// that a replay must reproduce.
/// </summary>
/// <remarks>
/// <para>
/// The fold covers the whole master block, the player object's position and three angle words, the
/// DGROUP window's vertical speed and wind accumulator, the status flags and the combat register file,
/// which carries every RNG stream's effect, PLUS:
/// </para>
/// <list type="bullet">
///   <item>the POOL ARENA bytes — every world object, i.e. every bandit, round and puff;</item>
///   <item>in a float segment, the float kernel's eleven state doubles.  A <c>classic.float</c> state is
///   platform-exact (table trig); a <c>free-float</c> one uses <c>System.Math</c> and is exact per
///   platform only, which is why the replay door treats a divergence there as a warning.</item>
///   <item>PRECISE GUNNERY — the precise gunnery module's whole state
///   (<c>Gunnery.GunneryModule.AppendTo</c>), only when the module exists.</item>
///   <item>the AI's sub-unit remainders (<c>Combat.Geometry.NodeDtCarry</c>, quirk
///   <c>ai-dt-carry</c>), in key order; empty — and so absent from the fold — when the quirk is off.</item>
/// </list>
/// <para>The step count is folded first, so two different moments can never collide by construction.</para>
/// </remarks>
public static class SessionStateHash
{
    /// <summary>Computes the hash (the first 16 bytes of the SHA-256, upper-case hex).</summary>
    /// <param name="session">The mission session, between two steps.</param>
    /// <param name="step">The session's step count at this moment.</param>
    public static string Compute(MissionSession session, long step)
    {
        ArgumentNullException.ThrowIfNull(session);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8];
        BitConverter.TryWriteBytes(buffer, step);
        hash.AppendData(buffer);

        FlightKernelState state = session.Flight;
        byte[] master = new byte[state.Aircraft.Definition.RawFlightModel.Length];
        AircraftMasterCodec.WriteMasterBytes(state.Aircraft, master);
        hash.AppendData(master);

        Span<byte> tail = stackalloc byte[(4 * 5) + (2 * 4)];
        BitConverter.TryWriteBytes(tail[0..], state.Player.X);
        BitConverter.TryWriteBytes(tail[4..], state.Player.Y);
        BitConverter.TryWriteBytes(tail[8..], state.Player.Z);
        BitConverter.TryWriteBytes(tail[12..], state.Window.VerticalSpeed);
        BitConverter.TryWriteBytes(tail[16..], (int)state.Window.WindDriftAccumulator);
        BitConverter.TryWriteBytes(tail[20..], state.Player.Heading.Units);
        BitConverter.TryWriteBytes(tail[22..], state.Player.Pitch.Units);
        BitConverter.TryWriteBytes(tail[24..], state.Player.Roll.Units);
        BitConverter.TryWriteBytes(tail[26..], (ushort)state.Aircraft.StatusFlags);
        hash.AppendData(tail);
        hash.AppendData(session.Combat.Registers.Bytes);
        hash.AppendData(session.Combat.Arena.Bytes);

        // The AI's sub-unit carry (NodeDtCarry) is simulation state when it is on; off it holds nothing and adds
        // nothing, so every hash recorded before it existed is unchanged.
        session.Context.Node.Geometry.DtCarry.AppendTo(hash);

        // PRECISE GUNNERY — the module's bullets, batteries, carries and stream, when it exists; in classic there
        // is no module and nothing is folded, so every hash recorded before it existed is unchanged.
        session.PreciseGunnery?.AppendTo(hash);

        FlightKernelDriver driver = session.FlightKernelDriver;
        BitConverter.TryWriteBytes(buffer, (long)driver.Active);
        hash.AppendData(buffer);
        if (driver.FloatState is { } f)
        {
            foreach (double v in (ReadOnlySpan<double>)
                [
                    f.RollDegrees, f.PitchDegrees, f.HeadingDegrees, f.ForwardVelocityFps,
                    f.LateralVelocityFps, f.VerticalVelocityFps, f.XFeet, f.YFeet, f.ZFeet,
                    f.VerticalSpeedFps, f.WindDrift,
                ])
            {
                BitConverter.TryWriteBytes(buffer, v);
                hash.AppendData(buffer);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset(), 0, 16);
    }
}
