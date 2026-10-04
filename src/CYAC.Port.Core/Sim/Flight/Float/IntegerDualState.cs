using CYAC.Port.Core.Model.Flight;
using CYAC.Port.Core.Model.World;
using CYAC.Port.Core.Primitives;

namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// The three per-axis toroidal wrap bounds of the attitude blocks, in whole DEGREES exactly as the master
/// stores them (<c>attitude_*_limit_upper/lower_i16</c> +0x68/+0x6A, +0x78/+0x7A, +0x88/+0x8A).
/// </summary>
/// <remarks>
/// <c>world_wrap_axis @image@0x2B8DE</c> scales each bound by 256 in-body, so the accumulator window is
/// <c>[lower·256, upper·256]</c> and equality does NOT wrap (<c>image@0x2B900..0x2B908</c>).  Shipped values:
/// ±180 / ±90 / ±180.
/// </remarks>
/// <param name="RollUpper">+0x68.</param>
/// <param name="RollLower">+0x6A.</param>
/// <param name="PitchUpper">+0x78.</param>
/// <param name="PitchLower">+0x7A.</param>
/// <param name="HeadingUpper">+0x88.</param>
/// <param name="HeadingLower">+0x8A.</param>
public readonly record struct AttitudeLimits(
    short RollUpper,
    short RollLower,
    short PitchUpper,
    short PitchLower,
    short HeadingUpper,
    short HeadingLower)
{
    /// <summary>The shipped bounds: ±180° roll, ±90° pitch, ±180° heading.</summary>
    public static AttitudeLimits Shipped { get; } = new(180, -180, 90, -90, 180, -180);

    /// <summary>Reads the six bounds from an aircraft.</summary>
    /// <param name="aircraft">The aircraft.</param>
    public static AttitudeLimits From(Aircraft aircraft)
    {
        ArgumentNullException.ThrowIfNull(aircraft);
        return new AttitudeLimits(
            aircraft.AttitudeRollLimitUpper,
            aircraft.AttitudeRollLimitLower,
            aircraft.AttitudePitchLimitUpper,
            aircraft.AttitudePitchLimitLower,
            aircraft.AttitudeHeadingLimitUpper,
            aircraft.AttitudeHeadingLimitLower);
    }
}

/// <summary>
/// The integer half of the DUAL kinematic set (<see cref="FlightFieldRegistry.Dual"/>), as raw integers
/// in the original's own units — the value <see cref="FlightStateTransform"/> converts to and from.
/// </summary>
/// <param name="RollAccumulator"><c>attitude_roll_q8_i32</c> +0x60, 1/256°.</param>
/// <param name="PitchAccumulator"><c>attitude_pitch_q8_i32</c> +0x70, 1/256°.</param>
/// <param name="HeadingAccumulator"><c>attitude_heading_q8_i32</c> +0x80, 1/256°, sign opposite to the world heading.</param>
/// <param name="ForwardVelocity"><c>vel_forward_i32</c> +0x00, 1/256 ft/s.</param>
/// <param name="LateralVelocity"><c>state_10_i32</c> +0x10, 1/256 ft/s (body-lateral).</param>
/// <param name="VerticalVelocity"><c>state_20_i32</c> +0x20, 1/256 ft/s (body-vertical, as stored — the projection negates it).</param>
/// <param name="X"><c>pos_x_i32</c> +0x06, 1/256 ft.</param>
/// <param name="Y"><c>pos_y_i32</c> +0x0A, 1/256 ft (up).</param>
/// <param name="Z"><c>pos_z_i32</c> +0x0E, 1/256 ft.</param>
/// <param name="VerticalSpeed"><c>g_vertical_speed_i32</c> [0xF1C0], 1/256 ft/s.</param>
/// <param name="WindDrift"><c>g_wind_drift_accumulator</c> [0x3606], rate units.</param>
public readonly record struct IntegerDualState(
    int RollAccumulator,
    int PitchAccumulator,
    int HeadingAccumulator,
    int ForwardVelocity,
    int LateralVelocity,
    int VerticalVelocity,
    int X,
    int Y,
    int Z,
    int VerticalSpeed,
    short WindDrift)
{
    /// <summary>The fold's rounding bias: <c>0x10</c> = half a BAM unit (<c>image@0x2BF0B</c>).</summary>
    public const int FoldBias = 0x10;

    /// <summary>The fold's shift: 1/256° → 1/8° is <c>&gt;&gt; 5</c> (<c>image@0x2BF0B</c>).</summary>
    public const int FoldShift = 5;

    /// <summary>The world object's ROLL word the phase-8 fold makes of this state.</summary>
    public Angle RollWord => FoldAttitude(RollAccumulator);

    /// <summary>The world object's PITCH word the phase-8 fold makes (before any S5 ground tilt).</summary>
    public Angle PitchWord => FoldAttitude(PitchAccumulator);

    /// <summary>The world object's HEADING word the phase-8 fold makes.</summary>
    public Angle HeadingWord => FoldHeading(HeadingAccumulator);

    /// <summary>
    /// <c>Wrap((short)((accumulator + 0x10) &gt;&gt; 5))</c> — apply-velocity phase 8 for roll and pitch
    /// (<c>image@0x2BF0B</c>, <c>image@0x2BF28</c>, <c>image@0x2BF56</c>).
    /// </summary>
    /// <param name="accumulator">An attitude accumulator, 1/256°.</param>
    public static Angle FoldAttitude(int accumulator) =>
        Angle.Wrap(unchecked((short)(unchecked(accumulator + FoldBias) >> FoldShift)));

    /// <summary>
    /// <c>Wrap((short)((0x10 − accumulator) &gt;&gt; 5))</c> — phase 8's heading fold, which negates
    /// (<c>image@0x2BECB</c>).
    /// </summary>
    /// <param name="accumulator">The heading accumulator, 1/256°.</param>
    public static Angle FoldHeading(int accumulator) =>
        Angle.Wrap(unchecked((short)(unchecked(FoldBias - accumulator) >> FoldShift)));

    /// <summary>Reads the DUAL set from the integer kernel's three pieces.</summary>
    /// <param name="aircraft">The master struct.</param>
    /// <param name="player">The player world object.</param>
    /// <param name="window">The DGROUP window.</param>
    public static IntegerDualState Capture(Aircraft aircraft, WorldObject player, FlightInputs window)
    {
        ArgumentNullException.ThrowIfNull(aircraft);
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(window);
        return new IntegerDualState(
            aircraft.AttitudeRoll,
            aircraft.AttitudePitch,
            aircraft.AttitudeHeading,
            aircraft.ForwardVelocity.Value,
            aircraft.AngularVelocityA.Value,
            aircraft.AngularVelocityB.Value,
            player.X,
            player.Y,
            player.Z,
            window.VerticalSpeed,
            window.WindDriftAccumulator);
    }

    /// <summary>
    /// Writes every integer representation of the DUAL set: the eleven fields plus the three angle words as
    /// the PURE phase-8 fold (<c>image@0x2BECB..0x2BF5A</c>).
    /// </summary>
    /// <param name="aircraft">The master struct.</param>
    /// <param name="player">The player world object.</param>
    /// <param name="window">The DGROUP window.</param>
    /// <remarks>
    /// The pitch word is written WITHOUT any S5 ground tilt: the tilt is integer decision state that
    /// <c>damage_recovery_or_tilt @image@0x2C184</c> re-applies every step it runs.  The unaligned aliases
    /// (+0x01, +0x11, +0x61, +0x62, +0x71, [0xF1C1]) are computed properties of these fields and need no write.
    /// </remarks>
    public void ApplyTo(Aircraft aircraft, WorldObject player, FlightInputs window)
    {
        ArgumentNullException.ThrowIfNull(aircraft);
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(window);
        aircraft.AttitudeRoll = RollAccumulator;
        aircraft.AttitudePitch = PitchAccumulator;
        aircraft.AttitudeHeading = HeadingAccumulator;
        aircraft.ForwardVelocity.Value = ForwardVelocity;
        aircraft.AngularVelocityA.Value = LateralVelocity;
        aircraft.AngularVelocityB.Value = VerticalVelocity;
        player.X = X;
        player.Y = Y;
        player.Z = Z;
        player.Heading = HeadingWord;
        player.Pitch = PitchWord;
        player.Roll = RollWord;
        window.VerticalSpeed = VerticalSpeed;
        window.WindDriftAccumulator = WindDrift;
    }
}
