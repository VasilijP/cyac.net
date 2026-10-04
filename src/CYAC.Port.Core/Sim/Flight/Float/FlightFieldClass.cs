namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// Which half of the dual-kernel pair owns a flight field.
/// </summary>
public enum FlightFieldClass
{
    /// <summary>
    /// Integer spine only: decisions, timers, flags, control blocks, constants.  The float kernel may read
    /// one as a piecewise-constant per-step parameter (<see cref="FloatKinematicInputs"/>), never own it.
    /// </summary>
    IntegerOnly,

    /// <summary>
    /// Held by both halves: the integer kernel's own representation plus a continuous double in
    /// <see cref="FloatFlightState"/>, converted by <see cref="FlightStateTransform"/>.
    /// </summary>
    Dual,

    /// <summary>Presentation only (camera pose, interpolated transforms); never read by any decision.</summary>
    FloatOnly,
}

/// <summary>Where a registered flight field lives in the integer half.</summary>
public enum FlightFieldHome
{
    /// <summary><c>s_aircraft_master</c> — the offset is a master offset (<see cref="AircraftMasterCodec"/>).</summary>
    AircraftMaster,

    /// <summary>The player world object <c>s_pool_arena_entry</c> (master <c>+0x11A</c>).</summary>
    PlayerObject,

    /// <summary>A DGROUP global — the offset is the <c>[0xNNNN]</c> address.</summary>
    Dgroup,

    /// <summary>No integer home (presentation).</summary>
    None,
}

/// <summary>One registered field.</summary>
/// <param name="CodecName">
/// The name the integer side uses: <see cref="AircraftMasterCodec"/>'s entry name for a master field, the
/// <c>[OriginalField]</c> name otherwise.
/// </param>
/// <param name="Home">Which structure holds it.</param>
/// <param name="Offset">Byte offset inside <see cref="Home"/> (a DGROUP address for <see cref="FlightFieldHome.Dgroup"/>).</param>
/// <param name="IntegerType">The integer width/type as the original stores it.</param>
/// <param name="Class">Its class.</param>
/// <param name="Unit">The integer unit (one quantum), in words.</param>
/// <param name="Note">Why it is in this class, with its citation.</param>
public readonly record struct FlightFieldInfo(
    string CodecName,
    FlightFieldHome Home,
    int Offset,
    string IntegerType,
    FlightFieldClass Class,
    string Unit,
    string Note);

/// <summary>
/// The flight field-class table: every DUAL field by codec name, plus the INT-only fields the float kernel
/// reads as parameters — several of which look kinematic by name but are not.
/// </summary>
/// <remarks>
/// The DUAL set is exactly what <see cref="FlightStateTransform.ToInteger"/> writes (plus the three derived
/// angle words, which are outputs of the phase-8 fold and are listed separately in
/// <see cref="DerivedWords"/>).  A migration between classes is a registered event: edit this table and the
/// tests that pin it.
/// </remarks>
public static class FlightFieldRegistry
{
    /// <summary>The DUAL fields — the kinematic set the float kernel time-integrates.</summary>
    public static IReadOnlyList<FlightFieldInfo> Dual { get; } =
    [
        new("attitude_roll_q8_i32", FlightFieldHome.AircraftMaster, 0x60, "i32", FlightFieldClass.Dual,
            "1/256 degree", "roll accumulator; integrated by apply-velocity phase 4 (image@0x2BDCC)"),
        new("attitude_pitch_q8_i32", FlightFieldHome.AircraftMaster, 0x70, "i32", FlightFieldClass.Dual,
            "1/256 degree", "pitch accumulator; phase 4/5/6/7b (image@0x2BDCC..0x2BECA)"),
        new("attitude_heading_q8_i32", FlightFieldHome.AircraftMaster, 0x80, "i32", FlightFieldClass.Dual,
            "1/256 degree (sign opposite to the world heading)", "heading accumulator; phase 7a (image@0x2BE5B)"),
        new("vel_forward_i32", FlightFieldHome.AircraftMaster, 0x00, "i32", FlightFieldClass.Dual,
            "1/256 ft/s", "forward body velocity; the projection's slot 2 (image@0x2BAE6..0x2BB25)"),
        new("state_10_i32", FlightFieldHome.AircraftMaster, 0x10, "i32", FlightFieldClass.Dual,
            "1/256 ft/s", "BODY-LINEAR lateral velocity (projection slot 0), despite the 'angular' name"),
        new("state_20_i32", FlightFieldHome.AircraftMaster, 0x20, "i32", FlightFieldClass.Dual,
            "1/256 ft/s", "BODY-LINEAR vertical velocity (projection slot 1, negated), despite the 'angular' name"),
        new("pos_x_i32", FlightFieldHome.PlayerObject, 0x06, "i32", FlightFieldClass.Dual,
            "1/256 ft", "world X; phase 9b (image@0x2BFF0)"),
        new("pos_y_i32", FlightFieldHome.PlayerObject, 0x0A, "i32", FlightFieldClass.Dual,
            "1/256 ft", "world Y (up); phase 9b SUBTRACTS the Y slot (image@0x2C003), phases 10/12 clamp"),
        new("pos_z_i32", FlightFieldHome.PlayerObject, 0x0E, "i32", FlightFieldClass.Dual,
            "1/256 ft", "world Z; phase 9b (image@0x2C016)"),
        new("g_vertical_speed_i32", FlightFieldHome.Dgroup, 0xF1C0, "i32", FlightFieldClass.Dual,
            "1/256 ft/s", "phase 11 writes the RAW projection slot (image@0x2C046..0x2C059)"),
        new("g_wind_drift_accumulator", FlightFieldHome.Dgroup, 0x3606, "i16", FlightFieldClass.Dual,
            "rate unit (1/65536 degree per tick)", "phase 3 decays it (image@0x2BDB0); S4 arms it (image@0x2C154)"),
    ];

    /// <summary>The derived integer duplicates <see cref="FlightStateTransform.ToInteger"/> rewrites (pure fold).</summary>
    public static IReadOnlyList<FlightFieldInfo> DerivedWords { get; } =
    [
        new("heading_bam_i16", FlightFieldHome.PlayerObject, 0x12, "u16", FlightFieldClass.Dual,
            "1/8 degree", "Wrap((0x10 - A_h) >> 5) — phase 8 (image@0x2BECB)"),
        new("pitch_bam_i16", FlightFieldHome.PlayerObject, 0x14, "u16", FlightFieldClass.Dual,
            "1/8 degree", "Wrap((A_p + 0x10) >> 5) — phase 8 (image@0x2BF0B); S5 may add a ground tilt (image@0x2C213)"),
        new("roll_bam_i16", FlightFieldHome.PlayerObject, 0x16, "u16", FlightFieldClass.Dual,
            "1/8 degree", "Wrap((A_r + 0x10) >> 5) — phase 8 (image@0x2BF56)"),
    ];

    /// <summary>
    /// INT-only fields the float kernel reads as parameters, including those whose names suggest a
    /// kinematic quantity they are not.
    /// </summary>
    public static IReadOnlyList<FlightFieldInfo> IntegerParameters { get; } =
    [
        new("state_30_current_i32", FlightFieldHome.AircraftMaster, 0x30, "i32", FlightFieldClass.IntegerOnly,
            "rate unit", "body rate RD — Euler transform input (image@0x2BB98); S2 output"),
        new("state_40_current_i32", FlightFieldHome.AircraftMaster, 0x40, "i32", FlightFieldClass.IntegerOnly,
            "rate unit", "body rate HA — Euler transform input; S2 output (image@0x2B553)"),
        new("state_50_current_i32", FlightFieldHome.AircraftMaster, 0x50, "i32", FlightFieldClass.IntegerOnly,
            "rate unit", "body rate RA — Euler transform input; S2 output"),
        new("attitude_roll_working_i32", FlightFieldHome.AircraftMaster, 0x64, "i32", FlightFieldClass.IntegerOnly,
            "1/256 degree", "a STEP TARGET (target << 8, image@0x2B7BA), not a duplicate of +0x60"),
        new("attitude_pitch_working_i32", FlightFieldHome.AircraftMaster, 0x74, "i32", FlightFieldClass.IntegerOnly,
            "1/256 degree", "a STEP TARGET (image@0x2A5DA / image@0x2B367), not a duplicate of +0x70"),
        new("roll_rate_i16", FlightFieldHome.AircraftMaster, 0xD0, "i16", FlightFieldClass.IntegerOnly,
            ".fmd constant", "the performance limit (no runtime writer) — NOT a roll rate"),
        new("heading_angular_rate_i16", FlightFieldHome.AircraftMaster, 0xD2, "i16", FlightFieldClass.IntegerOnly,
            ".fmd constant", "a thrust multiplier in the yaw drive (image@0x2AC8D) — NOT a heading rate"),
        new("airspeed_a_i32", FlightFieldHome.AircraftMaster, 0x10E, "i32", FlightFieldClass.IntegerOnly,
            "1/256 ft", "ground-line term (image@0x2C239) — a constant, NOT a speed"),
        new("class_ground_clearance_i32", FlightFieldHome.AircraftMaster, 0x116, "i32", FlightFieldClass.IntegerOnly,
            "1/256 ft", "the class's ground clearance (image@0x2A165..0x2A16F) — a constant, NOT a speed"),
        new("hold_altitude_timer_u16", FlightFieldHome.AircraftMaster, 0x106, "u16", FlightFieldClass.IntegerOnly,
            "PIT tick", "phase 10's pin decision (image@0x2C01D); the countdown stays integer"),
        new("g_airspeed_hi_cached_i16", FlightFieldHome.Dgroup, 0xF1BE, "i16", FlightFieldClass.IntegerOnly,
            "ft/s", "S2 output (image@0x2B530) read by the nose-down term (image@0x2BE7B)"),
        new("g_ground_proximity_margin_flag", FlightFieldHome.Dgroup, 0xF1C4, "u8", FlightFieldClass.IntegerOnly,
            "flag", "S2's decision; the float kernel re-evaluates the same predicate on its own Y"),
        new("throttle_current_lo_i32", FlightFieldHome.AircraftMaster, 0x9C, "i32", FlightFieldClass.IntegerOnly,
            "Q8", "throttle stays integer"),
        new("fuel_remaining_i32", FlightFieldHome.AircraftMaster, 0xC0, "i32", FlightFieldClass.IntegerOnly,
            "Q8 lb", "fuel stays integer"),
    ];

    /// <summary>The FLOAT-only fields (presentation).</summary>
    public static IReadOnlyList<FlightFieldInfo> FloatOnly { get; } =
    [
        new("camera_pose", FlightFieldHome.None, 0, "-", FlightFieldClass.FloatOnly,
            "-", "FloatFlightKernel.Sample(alpha) — presentation only"),
    ];

    /// <summary>The class of a registered field, or <see langword="null"/> when it is not registered.</summary>
    /// <param name="codecName">The codec name.</param>
    public static FlightFieldClass? ClassOf(string codecName)
    {
        foreach (FlightFieldInfo info in Dual.Concat(DerivedWords).Concat(IntegerParameters).Concat(FloatOnly))
        {
            if (string.Equals(info.CodecName, codecName, StringComparison.Ordinal))
            {
                return info.Class;
            }
        }

        return null;
    }
}
