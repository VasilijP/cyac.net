using CYAC.Port.Core.Model.Flight;

namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// The piecewise-constant per-step parameters the float kernel reads from the INTEGER state after the
/// integer kernel's S2 (control integration) — constant for the whole 5-tick step.
/// </summary>
/// <remarks>
/// <para>
/// The float kernel owns only the time integration of pose and velocity.  Everything that DECIDES —
/// the control blocks, the envelope, the three-state machine, the aerodynamic force evaluation inside
/// <c>aoa_physics_tick @image@0x2B092</c> — stays in the integer S2, and its net effect on the DUAL fields is handed
/// over as the five <c>Delta*</c> values, which the kernel spreads as a constant extra rate over the step (never
/// snapped).
/// </para>
/// </remarks>
/// <param name="StepTicks">
/// <c>g_scene_frame_dt_scaled [0xF11C]</c> for this step: 5 normally, 1 on a flight's first frame, 10/20
/// under a recorded time compression.  The S2 deltas are spread over exactly this many ticks.
/// </param>
/// <param name="RollDeadRate"><c>state_30_current_i32</c> +0x30 — body rate RD (Euler transform, <c>image@0x2BB98</c>).</param>
/// <param name="HeadingAoaRate"><c>state_40_current_i32</c> +0x40 — body rate HA.</param>
/// <param name="RollAliveRate"><c>state_50_current_i32</c> +0x50 — body rate RA.</param>
/// <param name="CachedAirspeedFps">
/// <c>g_airspeed_hi_cached_i16 [0xF1BE]</c> — written by S2 at <c>image@0x2B530</c>, read by the nose-down
/// term (<c>image@0x2BE8E</c>).
/// </param>
/// <param name="GroundLineQ8">
/// <c>airspeed_a_i32</c> +0x10E + <c>class_ground_clearance_i32</c> +0x116 (32-bit wrapping add,
/// <c>image@0x2BD3D</c>), Q8 feet — the altitude floor and the ground-proximity line.
/// </param>
/// <param name="Limits">The six attitude wrap bounds.</param>
/// <param name="HoldAltitude">
/// <c>hold_altitude_timer_u16</c> +0x106 &gt; 0 (signed) at the start of S3 — phase 10's pin
/// (<c>image@0x2C01D</c>).  The countdown itself stays integer.
/// </param>
/// <param name="DeltaRoll">S2's net write to +0x60 (wrap-aware), 1/256° — relax / pull-up / ground roll-level arms.</param>
/// <param name="DeltaPitch">S2's net write to +0x70, 1/256° — relax (<c>image@0x2A5DA</c>) / pull-up (<c>image@0x2B367</c>).</param>
/// <param name="DeltaForward">S2's net write to +0x00, 1/256 ft/s — the velocity tick plus the relax step and the epilogue clamp.</param>
/// <param name="DeltaLateral">S2's net write to +0x10, 1/256 ft/s.</param>
/// <param name="DeltaVertical">S2's net write to +0x20, 1/256 ft/s.</param>
public readonly record struct FloatKinematicInputs(
    int StepTicks,
    int RollDeadRate,
    int HeadingAoaRate,
    int RollAliveRate,
    short CachedAirspeedFps,
    int GroundLineQ8,
    AttitudeLimits Limits,
    bool HoldAltitude,
    int DeltaRoll,
    int DeltaPitch,
    int DeltaForward,
    int DeltaLateral,
    int DeltaVertical)
{
    /// <summary>
    /// Builds the step's parameters from the integer kernel's state after S2 and the DUAL projection
    /// captured before and after it.
    /// </summary>
    /// <param name="stepTicks">The step's <c>dt</c>.</param>
    /// <param name="aircraftAfterS2">The master after control integration.</param>
    /// <param name="windowAfterS2">The DGROUP window after control integration.</param>
    /// <param name="beforeS2">The DUAL set captured before S2.</param>
    /// <param name="afterS2">The DUAL set captured after S2.</param>
    public static FloatKinematicInputs FromStage(
        int stepTicks,
        Aircraft aircraftAfterS2,
        FlightInputs windowAfterS2,
        IntegerDualState beforeS2,
        IntegerDualState afterS2)
    {
        ArgumentNullException.ThrowIfNull(aircraftAfterS2);
        ArgumentNullException.ThrowIfNull(windowAfterS2);
        AttitudeLimits limits = AttitudeLimits.From(aircraftAfterS2);
        return new FloatKinematicInputs(
            stepTicks,
            aircraftAfterS2.RollDeadAxis.Current,
            aircraftAfterS2.HeadingAoaAxis.Current,
            aircraftAfterS2.RollAliveAxis.Current,
            windowAfterS2.CachedAirspeedHi,
            unchecked(aircraftAfterS2.AirspeedA + aircraftAfterS2.AirspeedB),
            limits,
            unchecked((short)aircraftAfterS2.HoldAltitudeTimer) > 0,
            WrapAwareDelta(beforeS2.RollAccumulator, afterS2.RollAccumulator, limits.RollUpper, limits.RollLower),
            unchecked(afterS2.PitchAccumulator - beforeS2.PitchAccumulator),
            unchecked(afterS2.ForwardVelocity - beforeS2.ForwardVelocity),
            unchecked(afterS2.LateralVelocity - beforeS2.LateralVelocity),
            unchecked(afterS2.VerticalVelocity - beforeS2.VerticalVelocity));
    }

    /// <summary>
    /// The change from <paramref name="before"/> to <paramref name="after"/> on a toroidal axis
    /// <c>[lower·256, upper·256]</c>, taken the short way round — so a wrapped S2 write (the pull-up arm's
    /// <c>world_wrap_axis</c> on roll, <c>image@0x2B3CC</c>) is a small delta, not a full turn.
    /// </summary>
    /// <param name="before">The accumulator before.</param>
    /// <param name="after">The accumulator after.</param>
    /// <param name="upper">The upper bound, degrees.</param>
    /// <param name="lower">The lower bound, degrees.</param>
    public static int WrapAwareDelta(int before, int after, short upper, short lower)
    {
        long span = ((long)upper - lower) * 256;
        long delta = (long)after - before;
        if (span <= 0)
        {
            return unchecked((int)delta);
        }

        if (delta > span / 2)
        {
            delta -= span;
        }
        else if (delta < -span / 2)
        {
            delta += span;
        }

        return unchecked((int)delta);
    }
}
