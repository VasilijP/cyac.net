using CYAC.Port.Core.Primitives;

namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// The float kernel's PRESENTATION view of the player: position and attitude as doubles, in the same units and
/// conventions the renderer's <c>FlightSnapshot</c> presents the integer state in, so the two are interchangeable in
/// <c>PresentPlayer</c>.
/// </summary>
/// <remarks>
/// <para>
/// Built only from <see cref="FloatFlightKernel.Sample"/>'s copy (never written back) plus the integer
/// step's S5 pitch tilt, which is integer decision state (<c>damage_recovery_or_tilt @image@0x2C184</c>,
/// the 16-bit add at <c>image@0x2C213</c>) and is presented exactly as the integer pitch word carries it.
/// </para>
/// <para>
/// At <c>alpha = 0</c> each angle differs from the integer word's own reading by at most half a BAM unit
/// (1/16°): the word is the round-half-up fold <c>(A + 0x10) &gt;&gt; 5</c> of the same accumulator
/// (<c>image@0x2BF0B</c>; heading <c>(0x10 − A) &gt;&gt; 5</c>, <c>image@0x2BECB</c>) — which is why a
/// switch never shows a jump larger than one quantum.
/// </para>
/// </remarks>
/// <param name="XFeet">World X, feet (the integer's <c>pos_x / 256</c>).</param>
/// <param name="YFeet">Altitude, feet.</param>
/// <param name="ZFeet">World Z, feet.</param>
/// <param name="HeadingDegrees">Compass heading, <c>[0, 360)</c> — the world heading (the accumulator's negative).</param>
/// <param name="PitchDegrees">Pitch, signed <c>[−180, 180)</c>, nose-up positive, S5 tilt included.</param>
/// <param name="RollDegrees">Roll, signed <c>[−180, 180)</c>, right wing down positive.</param>
public readonly record struct FloatFlightView(
    double XFeet,
    double YFeet,
    double ZFeet,
    double HeadingDegrees,
    double PitchDegrees,
    double RollDegrees)
{
    /// <summary>Builds the view of a float state.</summary>
    /// <param name="state">The (sampled) float state.</param>
    /// <param name="pitchTiltUnits">The integer step's S5 pitch tilt, 1/8° units (0 when none).</param>
    /// <returns>The view.</returns>
    public static FloatFlightView From(FloatFlightState state, int pitchTiltUnits)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new FloatFlightView(
            state.XFeet,
            state.YFeet,
            state.ZFeet,
            Compass(state.WorldHeadingDegrees),
            Signed(state.PitchDegrees + (pitchTiltUnits / (double)Angle.UnitsPerDegree)),
            Signed(state.RollDegrees));
    }

    /// <summary>An angle in degrees folded into <c>[0, 360)</c>.</summary>
    /// <param name="degrees">The angle.</param>
    public static double Compass(double degrees)
    {
        double r = degrees % 360.0;
        return r < 0 ? r + 360.0 : r;
    }

    /// <summary>An angle in degrees folded into <c>[−180, 180)</c>.</summary>
    /// <param name="degrees">The angle.</param>
    public static double Signed(double degrees)
    {
        double r = Compass(degrees);
        return r >= 180.0 ? r - 360.0 : r;
    }
}
