using CYAC.Port.Core.Primitives;
using CYAC.Port.Core.Sim.Presentation;

namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>What one float advance did beyond the mutated state.</summary>
/// <param name="Ticks">The PIT ticks advanced.</param>
/// <param name="PoleCrossings">
/// How many times the pitch went over the ±90° pole (phase 5, <c>image@0x2BE06</c>).  The integer side owns
/// the <c>status_flags</c> bit-7 latch (<c>PoleCrossingLatch</c>) and XORs it once per crossing.
/// </param>
/// <param name="PitchZeroClamps">Sub-steps whose near-ground pitch floor fired (phase 6, <c>image@0x2BE42</c>).</param>
/// <param name="AltitudeFloorClamps">Sub-steps whose altitude floor fired (phase 12, <c>image@0x2C05A</c>).</param>
public readonly record struct FloatStepReport(
    int Ticks,
    int PoleCrossings,
    int PitchZeroClamps,
    int AltitudeFloorClamps)
{
    /// <summary>Sums two reports.</summary>
    /// <param name="left">The first.</param>
    /// <param name="right">The second.</param>
    public static FloatStepReport operator +(FloatStepReport left, FloatStepReport right) => new(
        left.Ticks + right.Ticks,
        left.PoleCrossings + right.PoleCrossings,
        left.PitchZeroClamps + right.PitchZeroClamps,
        left.AltitudeFloorClamps + right.AltitudeFloorClamps);
}

/// <summary>
/// The FLOAT flight kernel: a continuous transcription of <c>aircraft_physics_apply_velocity
/// @image@0x2BD26</c>'s twelve-phase attitude / position integrator, plus the time integration of the three
/// velocity blocks whose forces the integer S2 evaluates (a hybrid).
/// </summary>
/// <remarks>
/// <para>
/// <b>Same laws, real arithmetic.</b>  Each phase is the integer phase with its truncations removed:
/// ideal trig instead of the 16383-peak table, continuous angles instead of the 1/8° fold, doubles instead
/// of the <c>&gt;&gt; 8</c> / floor-to-whole-ft/s steps.  <see cref="FloatKernelLabOptions"/> can put each
/// truncation back, for attribution only.
/// </para>
/// <para>
/// <b>Integrator.</b>  Semi-implicit (symplectic) Euler per sub-step, in the integer's own phase order:
/// the S2 velocity/attitude deltas first, then the Euler rates from the attitude at the start of the
/// sub-step, the attitude, and finally the position from the NEW attitude and velocity — exactly the
/// order in which the integer kernel's one 5-tick step does it, but at one PIT tick.
/// </para>
/// <para>
/// <b>Time.</b> The public step API takes WHOLE PIT TICKS (the minimal sub-step is one tick,
/// 1/256.1 s ≤ 1/240 s).  Internally time is in ticks too, because the laws are written per tick: a
/// velocity of <c>v</c> ft/s moves the object <c>v/256</c> ft per tick (the original treats a tick as 1/256
/// s, <c>image@0x2BA52</c>).  Host-frame time enters only through <see cref="Sample"/>, which advances a
/// COPY and never writes back.
/// </para>
/// <para>
/// The kernel draws no random numbers and reads no ambient state.
/// </para>
/// </remarks>
public static class FloatFlightKernel
{
    /// <summary><c>0xB400</c> = 180 × 256: the pole crossing's half turn (<c>image@0x2BE1F</c>).</summary>
    public const double HalfTurnUnits = ApplyVelocityStage.HalfTurn;

    /// <summary>The −90° pitch floor of the nose-down term, 1/256° (<c>image@0x2BE7F</c>).</summary>
    public const double PitchFloorUnits = ApplyVelocityStage.PitchFloor;

    /// <summary>Phase 3's wind decay per tick (<c>image@0x2BDBE</c>).</summary>
    public const double WindDecayPerTick = ApplyVelocityStage.WindDecayPerTick;

    /// <summary>The Euler transform's pitch clamp, ±80° (<c>image@0x2BBA3..0x2BBBC</c>).</summary>
    public const double EulerPitchClampDegrees = 80.0;

    /// <summary>
    /// The largest <see cref="Sample"/> remainder: four nominal steps (<see cref="ForwardRamp.MaxStepsAhead"/>), in PIT
    /// ticks.
    /// </summary>
    public const double MaxSampleTicks = ForwardRamp.MaxStepsAhead * TickClock.StepTicks;

    /// <summary>
    /// The nose-down numerator: <c>0x100 × 156 = 39936</c> (<c>image@0x2BE8E</c> × <c>linear_interp_clamped</c>'s
    /// <c>0x9C</c>, <c>image@0x2BA9A</c>).
    /// </summary>
    public const double NoseDownNumerator = ApplyVelocityStage.NoseDownNumerator * (double)ControlAxisKernel.LinearInterpNumerator;

    /// <summary>
    /// Advances the state by whole PIT ticks under <see cref="FloatKernelLabOptions.Continuous"/> (all lab
    /// switches OFF — the <c>free-float</c> engine's law).
    /// </summary>
    /// <param name="state">The float state; mutated.</param>
    /// <param name="inputs">The current step's parameters.</param>
    /// <param name="ticks">Whole PIT ticks, <c>1 ≤ ticks ≤ inputs.StepTicks</c>.  The caller sub-steps.</param>
    /// <returns>What happened.</returns>
    public static FloatStepReport Step(FloatFlightState state, FloatKinematicInputs inputs, int ticks) =>
        Step(state, inputs, ticks, FloatKernelLabOptions.Continuous);

    /// <summary>Advances the state by whole PIT ticks under a set of lab switches.</summary>
    /// <param name="state">The float state; mutated.</param>
    /// <param name="inputs">The current step's parameters.</param>
    /// <param name="ticks">Whole PIT ticks, <c>1 ≤ ticks ≤ inputs.StepTicks</c>.</param>
    /// <param name="options">The lab switches.</param>
    /// <returns>What happened.</returns>
    public static FloatStepReport Step(
        FloatFlightState state,
        FloatKinematicInputs inputs,
        int ticks,
        FloatKernelLabOptions options)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);
        if (inputs.StepTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(inputs), inputs.StepTicks, "a step is at least one PIT tick");
        }

        if (ticks < 1 || ticks > inputs.StepTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ticks), ticks, $"a sub-step is 1..{inputs.StepTicks} whole PIT ticks");
        }

        return Advance(state, inputs, ticks, options);
    }

    /// <summary>
    /// Runs one whole integer step (<c>inputs.StepTicks</c> ticks) in sub-steps of <paramref name="subStepTicks"/>
    /// (the last one shorter if it does not divide) — or in one sub-step when
    /// <see cref="FloatKernelLabOptions.WholeStepIntegration"/> is ON.
    /// </summary>
    /// <param name="state">The float state; mutated.</param>
    /// <param name="inputs">The step's parameters.</param>
    /// <param name="subStepTicks">The sub-step, whole ticks (1 = the X1 default).</param>
    /// <param name="options">The lab switches.</param>
    /// <returns>The summed report.</returns>
    public static FloatStepReport StepFrame(
        FloatFlightState state,
        FloatKinematicInputs inputs,
        int subStepTicks,
        FloatKernelLabOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (subStepTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(subStepTicks), subStepTicks, "at least one tick");
        }

        int size = options.WholeStepIntegration ? inputs.StepTicks : subStepTicks;
        FloatStepReport total = default;
        int remaining = inputs.StepTicks;
        while (remaining > 0)
        {
            int ticks = Math.Min(size, remaining);
            total += Step(state, inputs, ticks, options);
            remaining -= ticks;
        }

        return total;
    }

    /// <summary>
    /// The <c>classic.float</c> (same-dynamics) presentation sample: a forward ramp from the boundary
    /// state along the increment the INTEGER law would make over one whole step with this step's frozen parameters,
    /// spread LINEARLY over the step's ticks and continued linearly past it.  Never writes back.
    /// </summary>
    /// <param name="state">The boundary state (equal to the integer's); not modified.</param>
    /// <param name="inputs">The step just run's parameters.</param>
    /// <param name="alphaTicks">The presenter's remainder, PIT ticks, <c>0 ≤ alpha ≤ </c><see cref="MaxSampleTicks"/>.</param>
    /// <returns>The ramped copy.</returns>
    /// <remarks>
    /// <para>
    /// Why a ramp: with <see cref="FloatKernelLabOptions.SameDynamics"/> the per-step increment is the
    /// integer's own, truncations included (<c>velocity_scale_by_dt</c>'s floor <c>image@0x2BA52</c>, the
    /// nose-down truncation <c>image@0x2BA9A</c>, the <c>(block&lt;&lt;8)&gt;&gt;16</c> projection floor
    /// <c>image@0x2BAE6</c>) — and those floors are applied per <c>dt</c>-tick step, so the increment exists
    /// only at step resolution (the integer aeroplane is dt-dependent).  <see cref="StepFrame"/>
    /// under <see cref="FloatKernelLabOptions.WholeStepIntegration"/> therefore applies the whole increment
    /// in ONE sub-step of <c>dt</c> ticks, and <see cref="Sample"/> refuses a fractional tick with the
    /// truncation switches on; neither can present the step's interior.  The linear spread is the step's
    /// interior: the boundary states are the integer's bit for bit, and between them the pose moves at the
    /// constant rate the integer law assigns to the step.
    /// </para>
    /// <para>
    /// It is a FORWARD advance from the newest boundary with the newest step's parameters — never a
    /// look-ahead to a boundary not yet computed: the newest simulated state always reaches the screen.
    /// When the next step's parameters differ (S2 moved the controls), the next boundary corrects the ramp by
    /// the difference between the predicted and the actual increment.  A predicted step that crosses the pole
    /// (<c>image@0x2BE06</c>: pitch negated, roll and heading +180°) holds the attitude at the boundary rather
    /// than sweeping it through a half turn.  Uses the fixed-point trig tables only (no <c>System.Math</c>
    /// trig on this path), so it is platform-independent.
    /// </para>
    /// </remarks>
    public static FloatFlightState SampleSameDynamics(FloatFlightState state, FloatKinematicInputs inputs, double alphaTicks)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!(alphaTicks >= 0) || alphaTicks > MaxSampleTicks)
        {
            throw new ArgumentOutOfRangeException(nameof(alphaTicks), alphaTicks, "a remainder inside the bound");
        }

        if (alphaTicks == 0 || inputs.StepTicks < 1)
        {
            return state.Clone();
        }

        FloatFlightState next = state.Clone();
        FloatStepReport report = Advance(next, inputs, inputs.StepTicks, FloatKernelLabOptions.SameDynamics);
        return Ramp(state, next, alphaTicks / inputs.StepTicks, holdAttitude: report.PoleCrossings > 0);
    }

    /// <summary>
    /// <paramref name="from"/> + <paramref name="fraction"/> × (<paramref name="to"/> −
    /// <paramref name="from"/>) on every field; roll and heading take the shorter way round the circle.
    /// </summary>
    /// <param name="from">The boundary state.</param>
    /// <param name="to">The predicted end of the step.</param>
    /// <param name="fraction">The fraction of the step (may exceed 1: the ramp continues).</param>
    /// <param name="holdAttitude">Keep the boundary attitude (a pole crossing in the step).</param>
    public static FloatFlightState Ramp(FloatFlightState from, FloatFlightState to, double fraction, bool holdAttitude = false)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        FloatFlightState r = from.Clone();
        r.XFeet += fraction * (to.XFeet - from.XFeet);
        r.YFeet += fraction * (to.YFeet - from.YFeet);
        r.ZFeet += fraction * (to.ZFeet - from.ZFeet);
        r.ForwardVelocityFps += fraction * (to.ForwardVelocityFps - from.ForwardVelocityFps);
        r.LateralVelocityFps += fraction * (to.LateralVelocityFps - from.LateralVelocityFps);
        r.VerticalVelocityFps += fraction * (to.VerticalVelocityFps - from.VerticalVelocityFps);
        r.VerticalSpeedFps += fraction * (to.VerticalSpeedFps - from.VerticalSpeedFps);
        r.WindDrift += fraction * (to.WindDrift - from.WindDrift);
        if (!holdAttitude)
        {
            r.RollDegrees += fraction * ShortArc(to.RollDegrees - from.RollDegrees);
            r.PitchDegrees += fraction * (to.PitchDegrees - from.PitchDegrees);
            r.HeadingDegrees += fraction * ShortArc(to.HeadingDegrees - from.HeadingDegrees);
        }

        return r;
    }

    private static double ShortArc(double degrees)
    {
        double d = ((degrees % 360.0) + 360.0) % 360.0;
        return d > 180.0 ? d - 360.0 : d;
    }

    /// <summary>
    /// The <c>classic.float</c> RATE RAMP (the <c>motion-ramp rate-ramp</c> row, opt-in; frozen is the
    /// default): the forward ramp of <see cref="SampleSameDynamics"/> with its slope itself ramped from the
    /// previous step's increment to this step's (<see cref="ForwardRamp"/>).  Never writes back.
    /// </summary>
    /// <param name="state">The boundary state <c>B_k</c> (the integer's); not modified.</param>
    /// <param name="inputs">The step just run's parameters <c>in_k</c>.</param>
    /// <param name="previous">The previous boundary <c>B_{k−1}</c>, or null when that boundary ran no contiguous kernel
    /// step (an idle boundary, a kernel switch, an external re-seed): then the trend is 0 and this IS the frozen ramp.</param>
    /// <param name="previousInputs">The previous step's parameters <c>in_{k−1}</c>, or null likewise.</param>
    /// <param name="alphaTicks">The presenter's remainder, PIT ticks, <c>0 ≤ alpha ≤ </c><see cref="MaxSampleTicks"/>.</param>
    /// <returns>The ramped copy.</returns>
    /// <remarks>
    /// <c>Δ₀ = Advance(B_k, in_k) − B_k</c> is the frozen ramp's increment and <c>Δ₋₁ = Advance(B_{k−1}, in_{k−1}) −
    /// B_{k−1}</c> the previous ramp's — both computed from states the simulation has already produced, so this is a
    /// forward advance from the newest boundary, never a look-ahead.  <c>p(0) = B_k</c>; <c>p(1)</c> is the frozen ramp's
    /// endpoint (the boundary gap is the frozen ramp's exactly).  A pole crossing in this step holds the attitude (as
    /// the frozen ramp does); one in the previous step drops the attitude trend.
    /// </remarks>
    public static FloatFlightState SampleSameDynamicsRateRamp(
        FloatFlightState state,
        FloatKinematicInputs inputs,
        FloatFlightState? previous,
        FloatKinematicInputs? previousInputs,
        double alphaTicks)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!(alphaTicks >= 0) || alphaTicks > MaxSampleTicks)
        {
            throw new ArgumentOutOfRangeException(nameof(alphaTicks), alphaTicks, "a remainder inside the bound");
        }

        if (alphaTicks == 0 || inputs.StepTicks < 1)
        {
            return state.Clone();
        }

        FloatFlightState next = state.Clone();
        FloatStepReport report = Advance(next, inputs, inputs.StepTicks, FloatKernelLabOptions.SameDynamics);
        double fraction = alphaTicks / inputs.StepTicks;
        if (previous is null || previousInputs is not { StepTicks: >= 1 } before)
        {
            return Ramp(state, next, fraction, holdAttitude: report.PoleCrossings > 0);
        }

        FloatFlightState previousNext = previous.Clone();
        FloatStepReport previousReport = Advance(previousNext, before, before.StepTicks, FloatKernelLabOptions.SameDynamics);
        return RateRamp(
            state,
            next,
            previous,
            previousNext,
            inputs.StepTicks / (double)before.StepTicks,
            fraction,
            holdAttitude: report.PoleCrossings > 0,
            previousCrossedPole: previousReport.PoleCrossings > 0);
    }

    /// <summary>
    /// <see cref="Ramp"/> with the trend: every field advances by <see cref="ForwardRamp.Offset"/><c>(Δ₀,
    /// ForwardRamp.Trend(Δ₀, Δ₋₁), fraction)</c>; roll and heading take the shorter way round the circle.
    /// </summary>
    /// <param name="from">The boundary state <c>B_k</c>.</param>
    /// <param name="to">The frozen prediction of the step's end, <c>B_k + Δ₀</c>.</param>
    /// <param name="previousFrom">The previous boundary <c>B_{k−1}</c>.</param>
    /// <param name="previousTo">The previous ramp's end, <c>B_{k−1} + Δ₋₁</c>.</param>
    /// <param name="previousScale">This step's length over the previous step's (Δ₋₁ is rescaled to this step).</param>
    /// <param name="fraction">The fraction of the step (may exceed 1: the end slope continues).</param>
    /// <param name="holdAttitude">Keep the boundary attitude (a pole crossing in this step).</param>
    /// <param name="previousCrossedPole">The previous step crossed the pole: no attitude trend.</param>
    /// <returns>The ramped copy.</returns>
    public static FloatFlightState RateRamp(
        FloatFlightState from,
        FloatFlightState to,
        FloatFlightState previousFrom,
        FloatFlightState previousTo,
        double previousScale,
        double fraction,
        bool holdAttitude = false,
        bool previousCrossedPole = false)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(previousFrom);
        ArgumentNullException.ThrowIfNull(previousTo);
        double Linear(double a0, double a1, double p0, double p1) =>
            ForwardRamp.Offset(a1 - a0, ForwardRamp.Trend(a1 - a0, (p1 - p0) * previousScale), fraction);
        double Angular(double d0, double dp) =>
            ForwardRamp.Offset(d0, previousCrossedPole ? 0.0 : ForwardRamp.Trend(d0, dp * previousScale), fraction);

        FloatFlightState r = from.Clone();
        r.XFeet += Linear(from.XFeet, to.XFeet, previousFrom.XFeet, previousTo.XFeet);
        r.YFeet += Linear(from.YFeet, to.YFeet, previousFrom.YFeet, previousTo.YFeet);
        r.ZFeet += Linear(from.ZFeet, to.ZFeet, previousFrom.ZFeet, previousTo.ZFeet);
        r.ForwardVelocityFps += Linear(from.ForwardVelocityFps, to.ForwardVelocityFps, previousFrom.ForwardVelocityFps, previousTo.ForwardVelocityFps);
        r.LateralVelocityFps += Linear(from.LateralVelocityFps, to.LateralVelocityFps, previousFrom.LateralVelocityFps, previousTo.LateralVelocityFps);
        r.VerticalVelocityFps += Linear(from.VerticalVelocityFps, to.VerticalVelocityFps, previousFrom.VerticalVelocityFps, previousTo.VerticalVelocityFps);
        r.VerticalSpeedFps += Linear(from.VerticalSpeedFps, to.VerticalSpeedFps, previousFrom.VerticalSpeedFps, previousTo.VerticalSpeedFps);
        r.WindDrift += Linear(from.WindDrift, to.WindDrift, previousFrom.WindDrift, previousTo.WindDrift);
        if (!holdAttitude)
        {
            r.RollDegrees += Angular(
                ShortArc(to.RollDegrees - from.RollDegrees), ShortArc(previousTo.RollDegrees - previousFrom.RollDegrees));
            r.PitchDegrees += Angular(
                to.PitchDegrees - from.PitchDegrees, previousTo.PitchDegrees - previousFrom.PitchDegrees);
            r.HeadingDegrees += Angular(
                ShortArc(to.HeadingDegrees - from.HeadingDegrees), ShortArc(previousTo.HeadingDegrees - previousFrom.HeadingDegrees));
        }

        return r;
    }

    /// <summary>
    /// The <c>free-float</c> rate ramp: <see cref="Sample"/> (the continuous laws with the step's frozen
    /// parameters) plus the trend's <see cref="ForwardRamp.Curvature"/>, with <c>Δ₀</c> and <c>Δ₋₁</c> the two
    /// whole-step samples from <c>B_k</c> and <c>B_{k−1}</c>.  Never writes back.
    /// </summary>
    /// <param name="state">The float state at the boundary; not modified.</param>
    /// <param name="inputs">The step just run's parameters.</param>
    /// <param name="previous">The previous boundary's float state, or null (no trend).</param>
    /// <param name="previousInputs">The previous step's parameters, or null.</param>
    /// <param name="alphaTicks">The remainder, PIT ticks, <c>0 ≤ alpha ≤ </c><see cref="MaxSampleTicks"/>.</param>
    /// <returns>The advanced copy.</returns>
    public static FloatFlightState SampleRateRamp(
        FloatFlightState state,
        FloatKinematicInputs inputs,
        FloatFlightState? previous,
        FloatKinematicInputs? previousInputs,
        double alphaTicks)
    {
        FloatFlightState sampled = Sample(state, inputs, alphaTicks);
        if (alphaTicks == 0 || inputs.StepTicks < 1 || previous is null || previousInputs is not { StepTicks: >= 1 } before)
        {
            return sampled;
        }

        FloatFlightState end = SampleCounting(state, inputs, inputs.StepTicks, out int crossings);
        FloatFlightState previousEnd = SampleCounting(previous, before, before.StepTicks, out int previousCrossings);
        double scale = inputs.StepTicks / (double)before.StepTicks;
        double fraction = alphaTicks / inputs.StepTicks;
        double Bend(double d0, double dp) => ForwardRamp.Curvature(ForwardRamp.Trend(d0, dp * scale), fraction);

        sampled.XFeet += Bend(end.XFeet - state.XFeet, previousEnd.XFeet - previous.XFeet);
        sampled.YFeet += Bend(end.YFeet - state.YFeet, previousEnd.YFeet - previous.YFeet);
        sampled.ZFeet += Bend(end.ZFeet - state.ZFeet, previousEnd.ZFeet - previous.ZFeet);
        sampled.ForwardVelocityFps += Bend(end.ForwardVelocityFps - state.ForwardVelocityFps, previousEnd.ForwardVelocityFps - previous.ForwardVelocityFps);
        sampled.LateralVelocityFps += Bend(end.LateralVelocityFps - state.LateralVelocityFps, previousEnd.LateralVelocityFps - previous.LateralVelocityFps);
        sampled.VerticalVelocityFps += Bend(end.VerticalVelocityFps - state.VerticalVelocityFps, previousEnd.VerticalVelocityFps - previous.VerticalVelocityFps);
        sampled.VerticalSpeedFps += Bend(end.VerticalSpeedFps - state.VerticalSpeedFps, previousEnd.VerticalSpeedFps - previous.VerticalSpeedFps);
        sampled.WindDrift += Bend(end.WindDrift - state.WindDrift, previousEnd.WindDrift - previous.WindDrift);
        if (crossings == 0 && previousCrossings == 0)
        {
            sampled.RollDegrees += Bend(
                ShortArc(end.RollDegrees - state.RollDegrees), ShortArc(previousEnd.RollDegrees - previous.RollDegrees));
            sampled.PitchDegrees += Bend(end.PitchDegrees - state.PitchDegrees, previousEnd.PitchDegrees - previous.PitchDegrees);
            sampled.HeadingDegrees += Bend(
                ShortArc(end.HeadingDegrees - state.HeadingDegrees), ShortArc(previousEnd.HeadingDegrees - previous.HeadingDegrees));
        }

        return sampled;
    }

    /// <summary><see cref="Sample"/>'s loop over whole ticks, counting the pole crossings on the way.</summary>
    private static FloatFlightState SampleCounting(FloatFlightState state, FloatKinematicInputs inputs, int ticks, out int crossings)
    {
        FloatFlightState copy = state.Clone();
        crossings = 0;
        for (int t = 0; t < ticks; t++)
        {
            crossings += Advance(copy, inputs, 1.0, FloatKernelLabOptions.Continuous).PoleCrossings;
        }

        return copy;
    }

    /// <summary>
    /// The <c>free-float</c> presentation sample: a COPY of <paramref name="state"/> advanced by a fraction of a tick with
    /// the current step's frozen parameters (<see cref="FloatKernelLabOptions.Continuous"/> — the
    /// <c>free-float</c> engine).  Never writes back.
    /// </summary>
    /// <param name="state">The float state (not modified).</param>
    /// <param name="inputs">The current step's parameters.</param>
    /// <param name="alphaTicks">
    /// The host-frame remainder in PIT ticks, <c>0 ≤ alpha ≤ </c><see cref="MaxSampleTicks"/>.  It may exceed the
    /// step: a scene-start step has <c>StepTicks</c> = 1 while the presenter's remainder runs to 5 ticks, and under
    /// time compression the simulated remainder is <c>PendingTicks × StepsPerPresentedFrame</c>; the bound is
    /// <see cref="ForwardRamp.MaxStepsAhead"/> = 4 steps.  Past the step's
    /// own length the frozen parameters simply keep their per-tick rates.
    /// </param>
    /// <returns>The advanced copy.</returns>
    public static FloatFlightState Sample(FloatFlightState state, FloatKinematicInputs inputs, double alphaTicks)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!(alphaTicks >= 0) || alphaTicks > MaxSampleTicks)
        {
            throw new ArgumentOutOfRangeException(nameof(alphaTicks), alphaTicks, "a remainder inside the step");
        }

        // Whole 1-tick sub-steps, then the fraction: the SAME integration StepFrame(1 tick) runs, so
        // a sample at the step's full length lands on the state the next boundary computes from the
        // same parameters (no seam jump from a coarser presentation integrator).
        FloatFlightState copy = state.Clone();
        double remaining = alphaTicks;
        while (remaining >= 1.0)
        {
            Advance(copy, inputs, 1.0, FloatKernelLabOptions.Continuous);
            remaining -= 1.0;
        }

        if (remaining > 0)
        {
            Advance(copy, inputs, remaining, FloatKernelLabOptions.Continuous);
        }

        return copy;
    }

    // ═════════════════════════════════════════════════════════════════════════════════════════════
    //  One sub-step of h ticks.  Attitude is carried in accumulator units (1/256°), position in Q8 feet
    //  and velocity in Q8 ft/s while the phases run — every conversion is a power of two, so exact.
    // ═════════════════════════════════════════════════════════════════════════════════════════════
    private static FloatStepReport Advance(
        FloatFlightState s, FloatKinematicInputs p, double h, FloatKernelLabOptions o)
    {
        int ticks = (int)h;
        bool integralTicks = ticks == h;
        if (!integralTicks && (o.AttitudeIntegrationTruncation || o.PositionIntegrationTruncation
                               || o.NoseDownTruncation || o.WindDecayResidue))
        {
            throw new InvalidOperationException("the truncation switches need a whole number of ticks");
        }

        AttitudeLimits lim = p.Limits;
        double rollHi = lim.RollUpper * 256.0;
        double rollLo = lim.RollLower * 256.0;
        double pitchHi = lim.PitchUpper * 256.0;
        double pitchLo = lim.PitchLower * 256.0;
        double headHi = lim.HeadingUpper * 256.0;
        double headLo = lim.HeadingLower * 256.0;

        double roll = s.RollDegrees * 256.0;
        double pitch = s.PitchDegrees * 256.0;
        double heading = s.HeadingDegrees * 256.0;
        double forward = s.ForwardVelocityFps * 256.0;
        double lateral = s.LateralVelocityFps * 256.0;
        double vertical = s.VerticalVelocityFps * 256.0;
        double x = s.XFeet * 256.0;
        double y = s.YFeet * 256.0;
        double z = s.ZFeet * 256.0;
        double wind = s.WindDrift;

        int poles = 0;
        int pitchZero = 0;
        int floorClamps = 0;

        // ── S2's net effect, spread as a constant rate over the step (never snapped).
        //    With one sub-step of the whole dt this IS the integer order: S2 completes before S3 runs.
        double share = h / p.StepTicks;
        roll += p.DeltaRoll * share;
        WrapAxis(ref roll, rollHi, rollLo);
        pitch += p.DeltaPitch * share;
        forward += p.DeltaForward * share;
        lateral += p.DeltaLateral * share;
        vertical += p.DeltaVertical * share;

        // ── PHASE 1 (image@0x2BD3D) — the ground line, Q8 ft.
        double groundLine = p.GroundLineQ8;

        // ── PHASE 2 (image@0x2BD55..0x2BDAF) — body rates → Euler rates, at the start-of-sub-step attitude.
        EulerRates(roll, pitch, p, o, out double rollRate, out double pitchRate, out double headingRate);

        // ── PHASE 3 (image@0x2BDB0..0x2BDCB) — wind drift biases the pitch rate while negative, and decays.
        if (wind < 0)
        {
            pitchRate += wind;
            if (o.WindDecayResidue)
            {
                wind = unchecked((short)((short)wind + (short)(WindDecayPerTick * ticks)));
            }
            else
            {
                wind = Math.Min(0.0, wind + (WindDecayPerTick * h));
            }
        }

        // ── PHASE 4 (image@0x2BDCC..0x2BE05) — integrate roll and pitch, wrap each.
        roll += AttitudeIncrement(rollRate, h, ticks, o);
        WrapAxis(ref roll, rollHi, rollLo);
        pitch += AttitudeIncrement(pitchRate, h, ticks, o);
        bool pitchWrapped = WrapAxis(ref pitch, pitchHi, pitchLo);

        // ── PHASE 5 (image@0x2BE06..0x2BE41) — the pole crossing: pitch negated, roll and heading +180°.
        if (pitchWrapped)
        {
            poles++;
            pitch = -pitch;
            roll += HalfTurnUnits;
            WrapAxis(ref roll, rollHi, rollLo);
            heading += HalfTurnUnits;
            WrapAxis(ref heading, headHi, headLo);
        }

        // ── PHASE 6 (image@0x2BE42..0x2BE5A) — near the ground line (flight_check_alive_or_active
        //    @image@0x2C22C, on this sub-step's own Y) a negative pitch is zeroed.
        if (groundLine >= y && pitch < 0)
        {
            pitch = 0;
            pitchZero++;
        }

        // ── PHASE 7a (image@0x2BE5B..0x2BE7A) — integrate heading, wrap.
        heading += AttitudeIncrement(headingRate, h, ticks, o);
        WrapAxis(ref heading, headHi, headLo);

        // ── PHASE 7b (image@0x2BE7B..0x2BECA) — the speed-scaled nose-down bias and its −90° floor.
        if (pitch > PitchFloorUnits)
        {
            pitch -= NoseDown(p.CachedAirspeedFps, h, ticks, o);
            if (pitch < PitchFloorUnits)
            {
                pitch = PitchFloorUnits;
            }
        }

        // ── PHASE 9a (image@0x2BF5B..0x2BFE3) — rotate the body velocity into world axes with the NEW attitude.
        Project(roll, pitch, heading, forward, lateral, vertical, o, out double wx, out double wySlot, out double wz);

        // ── PHASE 9b (image@0x2BFE4..0x2C01C) — integrate the position; Y SUBTRACTS its slot (image@0x2C003).
        x += PositionIncrement(wx, h, ticks, o);
        y -= PositionIncrement(wySlot, h, ticks, o);
        z += PositionIncrement(wz, h, ticks, o);

        // ── PHASE 10 (image@0x2C01D..0x2C045) — the hold-altitude pin (the countdown is integer).
        if (p.HoldAltitude)
        {
            y = groundLine;
        }

        // ── PHASE 11 (image@0x2C046..0x2C059) — vertical speed = the RAW Y slot, negated.
        double verticalSpeed = -wySlot;

        // ── PHASE 12 (image@0x2C05A..0x2C075) — the altitude floor.
        if (y < groundLine)
        {
            y = groundLine;
            floorClamps++;
        }

        s.RollDegrees = roll / 256.0;
        s.PitchDegrees = pitch / 256.0;
        s.HeadingDegrees = heading / 256.0;
        s.ForwardVelocityFps = forward / 256.0;
        s.LateralVelocityFps = lateral / 256.0;
        s.VerticalVelocityFps = vertical / 256.0;
        s.XFeet = x / 256.0;
        s.YFeet = y / 256.0;
        s.ZFeet = z / 256.0;
        s.VerticalSpeedFps = verticalSpeed / 256.0;
        s.WindDrift = wind;

        return new FloatStepReport(integralTicks ? ticks : 0, poles, pitchZero, floorClamps);
    }

    /// <summary>
    /// <c>world_wrap_axis @image@0x2B8DE</c> in continuous form: <c>x &gt; hi ⇒ lo + (x − hi)</c>,
    /// <c>x &lt; lo ⇒ hi + (x − lo)</c>, equality does not wrap.
    /// </summary>
    private static bool WrapAxis(ref double value, double hi, double lo)
    {
        double overshoot = value - hi;
        if (overshoot > 0)
        {
            value = lo + overshoot;
            return true;
        }

        double undershoot = value - lo;
        if (undershoot < 0)
        {
            value = hi + undershoot;
            return true;
        }

        return false;
    }

    /// <summary>
    /// <c>orientation_trig_helper @image@0x2BB98</c>: the Euler kinematic transform, in rate units
    /// (1/65536° per tick — the accumulator gains <c>rate/256</c> per tick).
    /// </summary>
    /// <remarks>
    /// With the original's navigation-named trig (<c>NavSin</c> = cos, <c>NavCos</c> = sin, <see cref="TrigTables"/>)
    /// the integer computes, for roll <c>r</c> and the ±80°-clamped pitch <c>p</c>:
    /// heading = <c>(RA·cos r + HA·sin r) / cos p</c> (<c>image@0x2BC49</c>);
    /// roll = <c>RD + (RA·cos r + HA·sin r)·tan p</c> (<c>image@0x2BCB9</c>);
    /// pitch = <c>HA·cos r − RA·sin r</c> (<c>image@0x2BCD0</c>).
    /// </remarks>
    private static void EulerRates(
        double roll,
        double pitch,
        FloatKinematicInputs p,
        FloatKernelLabOptions o,
        out double rollRate,
        out double pitchRate,
        out double headingRate)
    {
        if (o.FixedPointTrig)
        {
            EulerRatesFixed(
                FoldAttitude(roll), FoldAttitude(pitch), p.RollDeadRate, p.HeadingAoaRate, p.RollAliveRate,
                out int r, out int q, out int hd);
            rollRate = r;
            pitchRate = q;
            headingRate = hd;
            return;
        }

        double rollDeg;
        double pitchDeg;
        if (o.QuantizedTrigAngles)
        {
            rollDeg = SignedDegrees(FoldAttitude(roll));
            pitchDeg = SignedDegrees(FoldAttitude(pitch));
        }
        else
        {
            rollDeg = roll / 256.0;
            pitchDeg = pitch / 256.0;
        }

        double clamped = Math.Clamp(pitchDeg, -EulerPitchClampDegrees, EulerPitchClampDegrees);
        double r0 = rollDeg * (Math.PI / 180.0);
        double p0 = clamped * (Math.PI / 180.0);
        double cosR = Math.Cos(r0);
        double sinR = Math.Sin(r0);
        double cosP = Math.Cos(p0);
        double sinP = Math.Sin(p0);

        double common = (p.RollAliveRate * cosR) + (p.HeadingAoaRate * sinR);
        headingRate = common / cosP;
        rollRate = p.RollDeadRate + (common * sinP / cosP);
        pitchRate = (p.HeadingAoaRate * cosR) - (p.RollAliveRate * sinR);
    }

    /// <summary>The bit-exact integer transform (<see cref="EulerRateTransform.Run"/>'s body, <c>image@0x2BB98..0x2BD25</c>).</summary>
    private static void EulerRatesFixed(
        Angle rollAngle, Angle pitchAngle, int rollDead, int headingAoa, int rollAlive,
        out int rollRate, out int pitchRate, out int headingRate)
    {
        int raw = unchecked((short)pitchAngle.Units);
        int clamped;
        if (raw <= EulerRateTransform.PitchClampLow)
        {
            clamped = raw;
        }
        else if (raw < EulerRateTransform.PitchClampMid)
        {
            clamped = EulerRateTransform.PitchClampLow;
        }
        else if (raw >= EulerRateTransform.PitchClampHigh)
        {
            clamped = raw;
        }
        else
        {
            clamped = EulerRateTransform.PitchClampHigh;
        }

        Angle clampedPitch = new Angle(unchecked((ushort)clamped));
        int sinPitch = TrigTables.NavSinX4(clampedPitch);
        int cosPitch = TrigTables.NavCosX4(clampedPitch);
        int sinRoll = TrigTables.NavSinX4(rollAngle);
        int cosRoll = TrigTables.NavCosX4(rollAngle);

        int alive = EulerRateTransform.ShiftLeft8(rollAlive);
        int aoa = EulerRateTransform.ShiftLeft8(headingAoa);

        int quotient1 = Fixed.Div32SignedNormed(Fixed.Mul32Shr16(sinRoll, alive), sinPitch);
        int quotient2 = Fixed.Div32SignedNormed(Fixed.Mul32Shr16(cosRoll, aoa), sinPitch);
        headingRate = unchecked((quotient2 >> 8) + (quotient1 >> 8));
        int term1 = Fixed.Mul32Shr16(cosPitch, quotient1) >> 8;
        int term2 = unchecked((Fixed.Mul32Shr16(cosPitch, quotient2) >> 8) + rollDead);
        rollRate = unchecked(term1 + term2);
        pitchRate = unchecked(-(Fixed.Mul32Shr16(cosRoll, alive) >> 8) + (Fixed.Mul32Shr16(sinRoll, aoa) >> 8));
    }

    /// <summary>An attitude increment of <c>rate · h / 256</c> accumulator units (<c>image@0x2BDD8</c>).</summary>
    private static double AttitudeIncrement(double rate, double h, int ticks, FloatKernelLabOptions o) =>
        o.AttitudeIntegrationTruncation
            ? ApplyVelocityStage.VelocityScaleByDt(RoundToInt(rate), ticks)
            : rate * h / 256.0;

    /// <summary>A position increment of <c>w · h / 256</c> Q8 feet for a Q8 ft/s world velocity (<c>image@0x2BFE4</c>).</summary>
    private static double PositionIncrement(double worldQ8, double h, int ticks, FloatKernelLabOptions o) =>
        o.PositionIntegrationTruncation
            ? ApplyVelocityStage.VelocityScaleByDt(RoundToInt(worldQ8), ticks)
            : worldQ8 * h / 256.0;

    /// <summary>
    /// Phase 7b's step: <c>39936 / max(v, 125)</c> clamped to ±640, ×16, per tick ÷ 256
    /// (<c>image@0x2BE8E</c>, <c>linear_interp_clamped @image@0x2BA9A</c>).
    /// </summary>
    private static double NoseDown(short airspeed, double h, int ticks, FloatKernelLabOptions o)
    {
        if (o.NoseDownTruncation)
        {
            ushort scaled = ControlAxisKernel.LinearInterpClamped(ApplyVelocityStage.NoseDownNumerator, airspeed);
            return Fixed.MulDiv16SignedShr8(unchecked((short)scaled), unchecked((short)ticks));
        }

        double divisor = Math.Max((double)airspeed, ControlAxisKernel.LinearInterpDivisorFloor);
        double quotient = Math.Clamp(
            NoseDownNumerator / divisor,
            -ControlAxisKernel.LinearInterpClampMagnitude,
            ControlAxisKernel.LinearInterpClampMagnitude);
        return quotient * 16.0 * h / 256.0;
    }

    /// <summary>
    /// <c>aircraft_project_to_camera @image@0x2BAD8</c>: <c>M = R_z · R_y · R_x</c> applied to
    /// <c>(+0x10, −(+0x20), +0x00)</c>, returning the Q8 ft/s world velocity in the original's three slots.
    /// </summary>
    /// <remarks>
    /// The matrices, in the original's layouts (<c>gfx_rot_mat3_from_euler @image@0x14D9C</c>) with
    /// <c>NavSin</c> = cos and <c>NavCos</c> = sin:
    /// <c>R_x = [[cos r, sin r, 0], [−sin r, cos r, 0], [0, 0, 1]]</c>,
    /// <c>R_y = [[1, 0, 0], [0, cos p, sin p], [0, −sin p, cos p]]</c>,
    /// <c>R_z = [[cos h, 0, −sin h], [0, 1, 0], [sin h, 0, cos h]]</c>, with <c>h</c> the WORLD heading
    /// (<c>0x10 − A_h</c> fold, <c>image@0x2BECB</c>).  Slot X = row0·v, slot Y = −row1·v, slot Z = row2·v
    /// (<c>image@0x2BB4A..0x2BB8F</c>).
    /// </remarks>
    private static void Project(
        double roll, double pitch, double heading,
        double forward, double lateral, double vertical,
        FloatKernelLabOptions o,
        out double wx, out double wySlot, out double wz)
    {
        bool quantized = o.QuantizedTrigAngles || o.FixedPointTrig;
        Angle rollAngle = default;
        Angle pitchAngle = default;
        Angle headingAngle = default;
        if (quantized)
        {
            rollAngle = FoldAttitude(roll);
            pitchAngle = FoldAttitude(pitch);
            headingAngle = FoldHeading(heading);
        }

        if (o.FixedPointTrig && o.ProjectionVelocityFloor)
        {
            // The whole integer path, bit for bit (BodyVelocityProjection.Run, image@0x2BAD8..0x2BB97).
            short vx = FloorFps(lateral);
            short vy = unchecked((short)(unchecked(-EulerRateTransform.ShiftLeft8(FloorQ8(vertical))) >> 16));
            short vz = FloorFps(forward);
            Mat3Q14 exact = BodyVelocityProjection.RotationFromEuler(rollAngle, pitchAngle, headingAngle);
            (int row0, int row1, int row2) = BodyVelocityProjection.Transform(exact, vx, vy, vz);
            wx = row0 >> 8;
            wySlot = unchecked(-(row1 >> 8));
            wz = row2 >> 8;
            return;
        }

        double m00, m01, m02, m10, m11, m12, m20, m21, m22;
        if (o.FixedPointTrig)
        {
            Mat3Q14 table = BodyVelocityProjection.RotationFromEuler(rollAngle, pitchAngle, headingAngle);
            const double q14 = 1.0 / 0x4000;
            m00 = table.Signed(0) * q14; m01 = table.Signed(1) * q14; m02 = table.Signed(2) * q14;
            m10 = table.Signed(3) * q14; m11 = table.Signed(4) * q14; m12 = table.Signed(5) * q14;
            m20 = table.Signed(6) * q14; m21 = table.Signed(7) * q14; m22 = table.Signed(8) * q14;
        }
        else
        {
            double r0, p0, h0;
            if (quantized)
            {
                r0 = rollAngle.Units * (Math.PI / Angle.HalfCircle);
                p0 = pitchAngle.Units * (Math.PI / Angle.HalfCircle);
                h0 = headingAngle.Units * (Math.PI / Angle.HalfCircle);
            }
            else
            {
                r0 = roll / 256.0 * (Math.PI / 180.0);
                p0 = pitch / 256.0 * (Math.PI / 180.0);
                h0 = -heading / 256.0 * (Math.PI / 180.0);
            }

            double cr = Math.Cos(r0), sr = Math.Sin(r0);
            double cp = Math.Cos(p0), sp = Math.Sin(p0);
            double ch = Math.Cos(h0), sh = Math.Sin(h0);

            // Ry · Rx
            double a00 = cr, a01 = sr, a02 = 0;
            double a10 = -cp * sr, a11 = cp * cr, a12 = sp;
            double a20 = sp * sr, a21 = -sp * cr, a22 = cp;

            // Rz · (Ry · Rx)
            m00 = (ch * a00) - (sh * a20); m01 = (ch * a01) - (sh * a21); m02 = (ch * a02) - (sh * a22);
            m10 = a10; m11 = a11; m12 = a12;
            m20 = (sh * a00) + (ch * a20); m21 = (sh * a01) + (ch * a21); m22 = (sh * a02) + (ch * a22);
        }

        double vxf, vyf, vzf;
        if (o.ProjectionVelocityFloor)
        {
            vxf = FloorFps(lateral);
            vyf = unchecked((short)(unchecked(-EulerRateTransform.ShiftLeft8(FloorQ8(vertical))) >> 16));
            vzf = FloorFps(forward);
        }
        else
        {
            vxf = lateral / 256.0;
            vyf = -vertical / 256.0;
            vzf = forward / 256.0;
        }

        // Q8 ft/s: (M · v in ft/s) × 256.
        wx = ((m00 * vxf) + (m01 * vyf) + (m02 * vzf)) * 256.0;
        wySlot = -((m10 * vxf) + (m11 * vyf) + (m12 * vzf)) * 256.0;
        wz = ((m20 * vxf) + (m21 * vyf) + (m22 * vzf)) * 256.0;
    }

    /// <summary>The <c>(block &lt;&lt; 8) &gt;&gt; 16</c> extraction (<c>image@0x2BAE6</c>): whole ft/s, floored.</summary>
    private static short FloorFps(double q8) =>
        unchecked((short)(EulerRateTransform.ShiftLeft8(FloorQ8(q8)) >> 16));

    private static int FloorQ8(double q8) => unchecked((int)Math.Floor(q8));

    private static int RoundToInt(double value) => unchecked((int)Math.Floor(value + 0.5));

    /// <summary>The phase-8 fold of a (possibly fractional) accumulator: <c>floor((A + 16) / 32)</c>, wrapped.</summary>
    private static Angle FoldAttitude(double accumulator) =>
        Angle.Wrap(unchecked((short)(long)Math.Floor((accumulator + IntegerDualState.FoldBias) / 32.0)));

    /// <summary>The heading fold: <c>floor((16 − A) / 32)</c>, wrapped (<c>image@0x2BECB</c>).</summary>
    private static Angle FoldHeading(double accumulator) =>
        Angle.Wrap(unchecked((short)(long)Math.Floor((IntegerDualState.FoldBias - accumulator) / 32.0)));

    private static double SignedDegrees(Angle angle)
    {
        double degrees = angle.Units / (double)Angle.UnitsPerDegree;
        return degrees > 180.0 ? degrees - 360.0 : degrees;
    }
}
