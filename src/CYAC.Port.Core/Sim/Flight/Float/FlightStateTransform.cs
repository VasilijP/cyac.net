using CYAC.Port.Core.Model.Flight;
using CYAC.Port.Core.Model.World;

namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// The seam of the switch model: two pure, total functions over the DUAL set.
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="ToFloat(IntegerDualState)"/> is exact.</b>  Every DUAL field's float unit is its integer
/// unit times a power of two (1/256), so the double holds the integer value with no rounding.
/// </para>
/// <para>
/// <b><see cref="Quantize"/> / <see cref="ToInteger"/> round to nearest</b> — <c>floor(x·256 + ½)</c> on every
/// scaled field, and NOTHING else: no wrap, no clamp.  The integer's own attitude window is LAZY —
/// <c>world_wrap_axis @image@0x2B8DE</c> runs a single pass only when an axis is integrated, so a pose set can
/// leave an accumulator outside its bounds (observed: heading <c>−80640</c> = −315° on a reference recording),
/// and the float kernel keeps exactly that semantics.  Forcing a wrap here would break T1.  (A value inside
/// the bounds rounds to a value inside them, because the bounds are whole units.) The wind-drift accumulator
/// saturates to <c>i16</c>.  Every integer representation is then written by
/// <see cref="IntegerDualState.ApplyTo"/>, including the three derived angle words as the PURE phase-8 fold
/// (<c>image@0x2BECB..0x2BF5A</c>).
/// </para>
/// <para>
/// Laws (tests): T1 <c>Quantize(ToFloat(s)) == s</c> bit for bit; T2 <c>|ToFloat(Quantize(f)) − f| ≤ ½</c>
/// quantum per field, wrap-aware; T3 the integer kernel stepped from <c>ToInteger(ToFloat(s))</c> equals it
/// stepped from <c>s</c> — which also proves the angle words are outputs only.
/// </para>
/// </remarks>
public static class FlightStateTransform
{
    /// <summary>One integer quantum of every scaled DUAL field, in its float unit: 1/256.</summary>
    public const double Quantum = 1.0 / 256.0;

    /// <summary>Exact integer → float.</summary>
    /// <param name="state">The integer DUAL set.</param>
    public static FloatFlightState ToFloat(IntegerDualState state) => new()
    {
        RollDegrees = state.RollAccumulator * Quantum,
        PitchDegrees = state.PitchAccumulator * Quantum,
        HeadingDegrees = state.HeadingAccumulator * Quantum,
        ForwardVelocityFps = state.ForwardVelocity * Quantum,
        LateralVelocityFps = state.LateralVelocity * Quantum,
        VerticalVelocityFps = state.VerticalVelocity * Quantum,
        XFeet = state.X * Quantum,
        YFeet = state.Y * Quantum,
        ZFeet = state.Z * Quantum,
        VerticalSpeedFps = state.VerticalSpeed * Quantum,
        WindDrift = state.WindDrift,
    };

    /// <summary>Exact integer → float, read from the integer kernel's three pieces.</summary>
    /// <param name="aircraft">The master struct.</param>
    /// <param name="player">The player world object.</param>
    /// <param name="window">The DGROUP window.</param>
    public static FloatFlightState ToFloat(Aircraft aircraft, WorldObject player, FlightInputs window) =>
        ToFloat(IntegerDualState.Capture(aircraft, player, window));

    /// <summary>Quantizing float → integer, as values.</summary>
    /// <param name="state">The float state.</param>
    public static IntegerDualState Quantize(FloatFlightState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        int roll = Round(state.RollDegrees);
        int pitch = Round(state.PitchDegrees);
        int heading = Round(state.HeadingDegrees);
        double wind = Math.Floor(state.WindDrift + 0.5);
        return new IntegerDualState(
            roll,
            pitch,
            heading,
            Round(state.ForwardVelocityFps),
            Round(state.LateralVelocityFps),
            Round(state.VerticalVelocityFps),
            Round(state.XFeet),
            Round(state.YFeet),
            Round(state.ZFeet),
            Round(state.VerticalSpeedFps),
            (short)Math.Clamp(wind, short.MinValue, short.MaxValue));
    }

    /// <summary>
    /// Quantizing float → integer, written into the integer kernel's three pieces — every DUAL field and the
    /// three derived angle words (pure fold; S5's ground tilt is integer state S5 re-applies).
    /// </summary>
    /// <param name="state">The float state.</param>
    /// <param name="aircraft">The master struct (its DUAL fields are written).</param>
    /// <param name="player">The player world object.</param>
    /// <param name="window">The DGROUP window.</param>
    public static void ToInteger(FloatFlightState state, Aircraft aircraft, WorldObject player, FlightInputs window)
    {
        Quantize(state).ApplyTo(aircraft, player, window);
    }

    /// <summary><c>floor(value·256 + ½)</c> — round half up, in the integer's Q8 unit.</summary>
    private static int Round(double value) =>
        (int)Math.Clamp(Math.Floor((value * 256.0) + 0.5), int.MinValue, int.MaxValue);
}
