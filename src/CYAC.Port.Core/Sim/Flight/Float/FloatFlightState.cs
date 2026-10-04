namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// The float half of the DUAL kinematic set (<see cref="FlightFieldRegistry.Dual"/>) — doubles, nothing
/// else.  Throttle, fuel, control blocks, timers and flags stay integer by design.
/// </summary>
/// <remarks>
/// <para>
/// <b>Units.</b>  Every field is the integer field divided by a power of two, so
/// <see cref="FlightStateTransform.ToFloat(IntegerDualState)"/> is exact:
/// attitude in DEGREES (accumulator / 256), position in FEET (Q8 / 256), velocities and vertical speed in
/// FT/S (Q8 / 256), the wind-drift accumulator in its own rate units (unscaled).
/// </para>
/// <para>
/// <b>Attitude convention — the ONE place it is stated.</b>  The three angles are the master's attitude
/// ACCUMULATORS (<c>+0x60/+0x70/+0x80</c>) read in degrees, wrapped to the same bounds the integer uses
/// (<see cref="AttitudeLimits"/>: roll and heading in <c>[-180, 180]</c>, pitch in <c>[-90, 90]</c>, the
/// bounds themselves inclusive), NOT unwrapped:
/// </para>
/// <list type="bullet">
///   <item><see cref="RollDegrees"/> and <see cref="PitchDegrees"/> have the world object's sign: its roll /
///     pitch word is <c>Wrap((A + 0x10) &gt;&gt; 5)</c> (<c>image@0x2BF0B</c>).</item>
///   <item><see cref="HeadingDegrees"/> keeps the ACCUMULATOR's sign, which is the NEGATIVE of the world
///     heading: the world object's heading word is <c>Wrap((0x10 − A_h) &gt;&gt; 5)</c>
///     (<c>image@0x2BECB</c>).  <see cref="WorldHeadingDegrees"/> is the world heading.</item>
///   <item>Wrapped rather than unwrapped because the pole-crossing law (<c>image@0x2BE06..0x2BE41</c>) is a
///     function of the wrapped pitch and flips roll and heading by exactly 180°; consumers that need a
///     continuous angle (the gauge, <see cref="FloatFlightKernel.Sample"/>'s callers) take wrap-aware
///     differences.</item>
/// </list>
/// </remarks>
public sealed class FloatFlightState
{
    /// <summary>Roll, degrees — <c>attitude_roll_q8_i32</c> / 256.</summary>
    public double RollDegrees { get; set; }

    /// <summary>Pitch, degrees — <c>attitude_pitch_q8_i32</c> / 256, in <c>[-90, 90]</c>.</summary>
    public double PitchDegrees { get; set; }

    /// <summary>Heading ACCUMULATOR, degrees — <c>attitude_heading_q8_i32</c> / 256; the world heading's negative.</summary>
    public double HeadingDegrees { get; set; }

    /// <summary>The world heading, degrees: <c>−</c><see cref="HeadingDegrees"/>.</summary>
    public double WorldHeadingDegrees => -HeadingDegrees;

    /// <summary>Forward body velocity, ft/s — <c>vel_forward_i32</c> / 256.</summary>
    public double ForwardVelocityFps { get; set; }

    /// <summary>Body-lateral velocity, ft/s — <c>state_10_i32</c> / 256 (projection slot 0).</summary>
    public double LateralVelocityFps { get; set; }

    /// <summary>
    /// Body-vertical velocity as STORED, ft/s — <c>state_20_i32</c> / 256.  The projection uses its
    /// negation (slot 1 = <c>−(+0x20)</c>, <c>image@0x2BB1B</c>).
    /// </summary>
    public double VerticalVelocityFps { get; set; }

    /// <summary>World X, feet — <c>pos_x_i32</c> / 256.</summary>
    public double XFeet { get; set; }

    /// <summary>World Y (up), feet — <c>pos_y_i32</c> / 256.</summary>
    public double YFeet { get; set; }

    /// <summary>World Z, feet — <c>pos_z_i32</c> / 256.</summary>
    public double ZFeet { get; set; }

    /// <summary>Vertical speed, ft/s — <c>g_vertical_speed_i32</c> / 256 (positive up).</summary>
    public double VerticalSpeedFps { get; set; }

    /// <summary>
    /// <c>g_wind_drift_accumulator [0x3606]</c> in its own rate units (added to the pitch rate while
    /// negative, <c>image@0x2BDB0</c>).
    /// </summary>
    public double WindDrift { get; set; }

    /// <summary>A deep copy (the state is all value fields).</summary>
    public FloatFlightState Clone() => (FloatFlightState)MemberwiseClone();
}
