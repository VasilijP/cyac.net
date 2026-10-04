using CYAC.Port.Core.Model.Flight;
using CYAC.Port.Core.Primitives;

namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// Which flight kernel owns the player's pose.  The user-facing names are <c>classic</c> /
/// <c>classic.float</c> / <c>free-float</c>; <see cref="ClassicFloat"/> is the default engine (the settings
/// row and <c>--physics</c>).
/// </summary>
public enum ActiveKernel
{
    /// <summary>The integer kernel alone; no float state is kept.</summary>
    Classic = 0,

    /// <summary>
    /// The SAME aeroplane, presented continuously: the integer kernel runs as in Classic and its state is never
    /// written; the float kernel under <see cref="FloatKernelLabOptions.SameDynamics"/> reproduces each step's
    /// increment exactly (checked every step — <see cref="FlightKernelDriver.SameDynamicsMismatches"/>), holds the
    /// pose at 1/256° / 1/256 ft instead of the 1/8° word, and the renderer ramps it linearly through the step
    /// (<see cref="FloatFlightKernel.SampleSameDynamics"/>).  Boundary states are byte-identical to Classic; replay
    /// is platform-independent (table trig on every path).
    /// </summary>
    ClassicFloat = 1,

    /// <summary>
    /// The continuous laws with none of the integer's truncations (<see cref="FloatKernelLabOptions.Continuous"/>):
    /// the float kernel integrates pose and velocity in 1-tick sub-steps and its quantized
    /// projection overwrites the integer DUAL set at every step boundary.  A DIFFERENT aeroplane (it turns and sinks
    /// differently), kept for in-game comparison.  Replay exactness is per-platform (<c>System.Math</c> trig).
    /// </summary>
    FreeFloat = 2,
}

/// <summary>One applied engine switch.</summary>
/// <param name="Boundary">The driver's step ordinal the switch took effect at (before that step ran).</param>
/// <param name="To">The kernel switched to.</param>
/// <param name="DiscontinuityQuanta">
/// The largest per-field distance, in quanta, between what the outgoing kernel presented and what the
/// incoming one starts from: 0 out of Classic or ClassicFloat (their float state IS the integer state, and
/// <see cref="FlightStateTransform.ToFloat(IntegerDualState)"/> is exact); out of FreeFloat the float state
/// against its own projection, ≤ ½ quantum by <see cref="FlightStateTransform"/> law T2 (the integer state does not move — it already IS
/// the projection the AI saw).
/// </param>
public readonly record struct KernelSwitch(long Boundary, ActiveKernel To, double DiscontinuityQuanta);

/// <summary>
/// The per-session flight-kernel driver: the SWITCH model — one kernel active at a time, switchable at a
/// step boundary.  Every flight step of a session goes through <see cref="Step"/>; in
/// <see cref="ActiveKernel.Classic"/> that is exactly the plain
/// <see cref="FlightKernel.Step(FlightKernelState, FlightFrameInputs, int, IKernelRandom, IKernelWorld, IVelocityDynamics, IFlightStageObserver?)"/>
/// call with no observer.
/// </summary>
/// <remarks>
/// <para>
/// <b>ClassicFloat and FreeFloat, per step</b>:
/// </para>
/// <list type="number">
///   <item>capture the integer DUAL set; if it is not what this driver last left there, code outside the
///     kernel wrote it (a pose set, a flight re-arm, the fate slide stop) — re-seed the float state with the
///     exact <see cref="FlightStateTransform.ToFloat(IntegerDualState)"/>;</item>
///   <item>run the integer kernel WHOLE with this driver as its stage
///     observer: after S2 build <see cref="FloatKinematicInputs.FromStage"/> from the captures before and
///     after S2; across S4 record the impact bleed on <c>vel_forward</c> (<c>image@0x2C15E</c>) and the
///     wind re-arm (<c>image@0x2C154</c>); across S5 the pitch-word tilt (<c>image@0x2C213</c>);</item>
///   <item>step the float kernel <c>dt</c> ticks (<see cref="FloatFlightKernel.StepFrame"/>: one whole
///     step under SameDynamics, 1-tick sub-steps under Continuous) and apply S4's events as
///     field syncs;</item>
///   <item><b>ClassicFloat</b>: compare the float result with the integer kernel's own post-step DUAL set and pole
///     latch; they are equal by construction — a difference is COUNTED and the float state re-seeded from the
///     integer, which stays authoritative.  Nothing is written: the boundary is Classic's, byte for byte.</item>
///   <item><b>FreeFloat</b>: project — <see cref="FlightStateTransform.Quantize"/> → every DUAL field and the
///     three angle words, the pitch word as <c>Wrap(fold(A_p) + tilt)</c> (<c>ToInteger</c> writes the
///     pure fold, but the projection runs AFTER S5, so the tilt must be carried); the pole latch
///     (<c>status_flags</c> bit 7, toggled only by S3 at <c>image@0x2BE0E</c>) becomes its pre-step value XOR
///     the float crossing parity; the hold-altitude countdown is what the integer S3 left.  <b>Caveat:</b>
///     S4's crash verdict and S5's tilt judge the integer kernel's OWN S3 result
///     from the projection, not the float trajectory.</item>
/// </list>
/// <para>
/// The float kernel draws no random number and reads no host time: a switch request is latched by
/// <see cref="Request"/> and takes effect at the next step boundary; host time reaches only <see cref="View"/>.
/// </para>
/// </remarks>
public sealed class FlightKernelDriver : IFlightStageObserver
{
    /// <summary>The fixed float sub-step, PIT ticks (1 tick = 1/256.1 s ≤ 1/240 s).</summary>
    public const int SubStepTicks = 1;

    private readonly List<KernelSwitch> _switches = [];
    private FloatFlightState? _float;
    private FlightKernelState? _owner;
    private IntegerDualState _projected;

    // Per-step captures, filled by OnStage.
    private IntegerDualState _beforeS2;
    private FloatKinematicInputs _stepInputs;
    private bool _haveInputs;
    private int _forwardAfterS3;
    private short _windAfterS3;
    private int _impactForwardDelta;
    private bool _windSnapped;
    private short _windAfterImpact;
    private int _tiltUnits;

    /// <summary>Creates a driver in <paramref name="initial"/> mode.</summary>
    /// <param name="initial">The kernel the session starts in; the float half is seeded at the first step.</param>
    public FlightKernelDriver(ActiveKernel initial = ActiveKernel.Classic)
    {
        if (initial != ActiveKernel.Classic)
        {
            Pending = initial;
        }
    }

    /// <summary>The kernel stepping now.</summary>
    public ActiveKernel Active { get; private set; }

    /// <summary>A requested switch not yet applied (it applies at the next step boundary), or null.</summary>
    public ActiveKernel? Pending { get; private set; }

    /// <summary>The kernel the player asked for: <see cref="Pending"/> when set, else <see cref="Active"/>.</summary>
    public ActiveKernel Requested => Pending ?? Active;

    /// <summary>The float state (ClassicFloat / FreeFloat only; null in Classic).  Read-only use.</summary>
    public FloatFlightState? FloatState => Active == ActiveKernel.Classic ? null : _float;

    /// <summary>
    /// The last step's frozen parameters — what <see cref="View"/> samples with — or null when the last
    /// boundary ran no kernel step (<see cref="NoteIdleBoundary"/>) or no float step has run yet.
    /// </summary>
    public FloatKinematicInputs? LastInputs { get; private set; }

    /// <summary>The last step's S5 pitch tilt, 1/8° units.</summary>
    public int PitchTiltUnits => _tiltUnits;

    /// <summary>Step boundaries this driver has run.</summary>
    public long Boundaries { get; private set; }

    /// <summary>Float steps run (both float flavours).</summary>
    public long FloatSteps { get; private set; }

    /// <summary>Times the float state was re-seeded because code outside the kernel wrote a DUAL field.</summary>
    public long ExternalReseeds { get; private set; }

    /// <summary>
    /// ClassicFloat (same-dynamics) steps whose float result was NOT the integer's own.
    /// Expected 0 (a test pins it on the reference recordings); each is corrected from the integer, which stays authoritative.
    /// </summary>
    public long SameDynamicsMismatches { get; private set; }

    /// <summary>Pole crossings the float kernel reported.</summary>
    public long PoleCrossings { get; private set; }

    /// <summary>Every applied switch, in order.</summary>
    public IReadOnlyList<KernelSwitch> Switches => _switches;

    /// <summary>The last applied switch, or null.</summary>
    public KernelSwitch? LastSwitch => _switches.Count == 0 ? null : _switches[^1];

    /// <summary>The lab options the active float flavour steps with.</summary>
    public FloatKernelLabOptions ActiveOptions => Active == ActiveKernel.FreeFloat
        ? FloatKernelLabOptions.Continuous
        : FloatKernelLabOptions.SameDynamics;

    /// <summary>
    /// Asks for <paramref name="kernel"/>.  Latched; applied at the top of the next <see cref="Step"/>
    /// (a step boundary — never mid-frame).  Requesting the active kernel cancels a pending switch.
    /// </summary>
    /// <param name="kernel">The kernel wanted.</param>
    public void Request(ActiveKernel kernel) => Pending = kernel == Active ? null : kernel;

    /// <summary>
    /// A step boundary at which the session ran NO kernel step (the fate machine's hold,
    /// <c>MissionSession.FlightStepSuppressed</c>): the presentation must not advance a frozen state.
    /// </summary>
    public void NoteIdleBoundary()
    {
        LastInputs = null;
        PreviousBoundary = null;
        PreviousInputs = null;
    }

    /// <summary>
    /// The PREVIOUS boundary's float state <c>B_{k−1}</c> (a copy), or null when the last step did not follow a
    /// contiguous kernel step; with <see cref="PreviousInputs"/> it gives the previous ramp's increment the rate
    /// ramp's trend is measured against (<see cref="FloatFlightKernel.SampleSameDynamicsRateRamp"/>).  Read-only use.
    /// </summary>
    public FloatFlightState? PreviousBoundary { get; private set; }

    /// <summary>The parameters of the step that left <see cref="PreviousBoundary"/> (<c>in_{k−1}</c>), or
    /// null.</summary>
    public FloatKinematicInputs? PreviousInputs { get; private set; }

    /// <summary>
    /// The float presentation at <paramref name="alphaTicks"/> past the last boundary, or null in Classic.
    /// Pure: samples a copy, never writes back.  ClassicFloat ramps the integer law's step increment linearly
    /// (<see cref="FloatFlightKernel.SampleSameDynamics"/>); FreeFloat advances the continuous laws
    /// (<see cref="FloatFlightKernel.Sample"/>).
    /// </summary>
    /// <param name="alphaTicks">
    /// The presenter's remainder in PIT ticks (host time enters ONLY here); clamped to
    /// <c>[0, </c><see cref="FloatFlightKernel.MaxSampleTicks"/><c>]</c>, and treated as 0 when the last
    /// boundary ran no kernel step.
    /// </param>
    /// <param name="rateRamp">
    /// True ramps the ramp's SLOPE from the previous step's increment to this step's
    /// (<see cref="FloatFlightKernel.SampleSameDynamicsRateRamp"/> / <see cref="FloatFlightKernel.SampleRateRamp"/>,
    /// the <c>motion-ramp rate-ramp</c> row); false is the frozen-increment ramp (<c>motion-ramp frozen</c>).
    /// </param>
    public FloatFlightView? View(double alphaTicks, bool rateRamp = false)
    {
        if (Active == ActiveKernel.Classic || _float is null)
        {
            return null;
        }

        if (LastInputs is not { } inputs || !(alphaTicks > 0))
        {
            return FloatFlightView.From(_float, _tiltUnits);
        }

        double alpha = Math.Min(alphaTicks, FloatFlightKernel.MaxSampleTicks);
        FloatFlightState sampled = (Active, rateRamp) switch
        {
            (ActiveKernel.ClassicFloat, false) => FloatFlightKernel.SampleSameDynamics(_float, inputs, alpha),
            (ActiveKernel.ClassicFloat, true) => FloatFlightKernel.SampleSameDynamicsRateRamp(_float, inputs, PreviousBoundary, PreviousInputs, alpha),
            (_, false) => FloatFlightKernel.Sample(_float, inputs, alpha),
            (_, true) => FloatFlightKernel.SampleRateRamp(_float, inputs, PreviousBoundary, PreviousInputs, alpha),
        };
        return FloatFlightView.From(sampled, _tiltUnits);
    }

    /// <summary>
    /// One flight step through the active kernel.  Classic: exactly the plain integer-kernel call.  ClassicFloat / FreeFloat:
    /// see the class remarks.
    /// </summary>
    /// <param name="state">The integer kernel state (decision consumers read it after the step).</param>
    /// <param name="inputs">The frame's inputs.</param>
    /// <param name="dt">The step's dt.</param>
    /// <param name="random">The integer kernel's one draw.</param>
    /// <param name="world">The UI / landing-zone seam.</param>
    /// <param name="velocity">The velocity-dynamics seam.</param>
    /// <returns>The integer kernel's result.</returns>
    public FlightKernelStepResult Step(
        FlightKernelState state,
        FlightFrameInputs inputs,
        int dt,
        IKernelRandom random,
        IKernelWorld world,
        IVelocityDynamics velocity)
    {
        ArgumentNullException.ThrowIfNull(state);
        ApplyPending(state);
        Boundaries++;

        if (Active == ActiveKernel.Classic)
        {
            return FlightKernel.Step(state, inputs, dt, random, world, velocity);
        }

        Aircraft aircraft = state.Aircraft;
        IntegerDualState start = IntegerDualState.Capture(aircraft, state.Player, state.Window);
        bool reseeded = false;
        if (_float is null || !ReferenceEquals(state, _owner) || start != _projected)
        {
            _float = FlightStateTransform.ToFloat(start);
            _owner = state;
            ExternalReseeds++;
            reseeded = true;
        }

        // The boundary this step starts from and the parameters of the step that reached it: the previous ramp
        // (B_{k−1}, in_{k−1}) the rate ramp's trend is measured against.  Only across a CONTIGUOUS kernel step: after
        // an idle boundary, a switch (LastInputs null) or an external re-seed there is no previous ramp (trend 0).
        FloatFlightState? before = !reseeded && LastInputs is not null ? _float.Clone() : null;
        FloatKinematicInputs? beforeInputs = before is null ? null : LastInputs;

        bool latchBefore = aircraft.StatusFlags.HasFlag(AircraftStatusFlags.PoleCrossingLatch);
        _haveInputs = false;
        _impactForwardDelta = 0;
        _windSnapped = false;
        _tiltUnits = 0;

        FlightKernelStepResult result = FlightKernel.Step(state, inputs, dt, random, world, velocity, this);
        if (!_haveInputs)
        {
            throw new InvalidOperationException("the integer kernel did not report its S2 boundary");
        }

        FloatStepReport report = FloatFlightKernel.StepFrame(_float, _stepInputs, SubStepTicks, ActiveOptions);
        FloatSteps++;
        PoleCrossings += report.PoleCrossings;

        // S4's integer decisions reach the DUAL fields as events.
        _float.ForwardVelocityFps += _impactForwardDelta * FlightStateTransform.Quantum;
        if (_windSnapped)
        {
            _float.WindDrift = _windAfterImpact;
        }

        if (Active == ActiveKernel.ClassicFloat)
        {
            Verify(state, report.PoleCrossings, latchBefore);
        }
        else
        {
            Project(state, report.PoleCrossings, latchBefore);
        }

        LastInputs = _stepInputs;
        PreviousBoundary = before;
        PreviousInputs = beforeInputs;
        return result;
    }

    /// <inheritdoc/>
    void IFlightStageObserver.OnStage(FlightKernelStage stage, FlightKernelState state, int dt)
    {
        Aircraft aircraft = state.Aircraft;
        switch (stage)
        {
            case FlightKernelStage.BeforeControlIntegration:
                _beforeS2 = IntegerDualState.Capture(aircraft, state.Player, state.Window);
                break;

            case FlightKernelStage.AfterControlIntegration:
                // FromStage reads the after-S2 parameters NOW, before S3 overwrites the DUAL set.
                _stepInputs = FloatKinematicInputs.FromStage(
                    dt,
                    aircraft,
                    state.Window,
                    _beforeS2,
                    IntegerDualState.Capture(aircraft, state.Player, state.Window));
                _haveInputs = true;
                break;

            case FlightKernelStage.AfterApplyVelocity:
                _forwardAfterS3 = aircraft.ForwardVelocity.Value;
                _windAfterS3 = state.Window.WindDriftAccumulator;
                break;

            case FlightKernelStage.AfterCrashCheck:
                _impactForwardDelta = unchecked(aircraft.ForwardVelocity.Value - _forwardAfterS3);
                _windSnapped = state.Window.WindDriftAccumulator != _windAfterS3;
                _windAfterImpact = state.Window.WindDriftAccumulator;
                break;

            case FlightKernelStage.AfterGroundTilt:
                // The word S5 left minus the pure fold of the accumulator it folded (image@0x2C213).
                int fold = IntegerDualState.FoldAttitude(aircraft.AttitudePitch).Units;
                _tiltUnits = Mod(state.Player.Pitch.Units - fold);
                break;
        }
    }

    /// <summary>ClassicFloat (same dynamics): the float result must BE the integer's; nothing is written.</summary>
    private void Verify(FlightKernelState state, int crossings, bool latchBefore)
    {
        IntegerDualState integer = IntegerDualState.Capture(state.Aircraft, state.Player, state.Window);
        bool latchAfter = state.Aircraft.StatusFlags.HasFlag(AircraftStatusFlags.PoleCrossingLatch);
        bool parity = latchBefore ^ ((crossings & 1) != 0);
        if (FlightStateTransform.Quantize(_float!) != integer || parity != latchAfter)
        {
            SameDynamicsMismatches++;
        }

        // Always continue from the integer state exactly: identical when the check passed, authoritative
        // when it did not — and the float state stays a pure function of the integer one (no double drift
        // below the quantum), which is what makes ClassicFloat replay platform-independent.
        _float = FlightStateTransform.ToFloat(integer);
        _projected = integer;
    }

    /// <summary>FreeFloat: the float state's quantized projection overwrites the integer DUAL set.</summary>
    private void Project(FlightKernelState state, int crossings, bool latchBefore)
    {
        IntegerDualState q = FlightStateTransform.Quantize(_float!);
        q.ApplyTo(state.Aircraft, state.Player, state.Window);
        if (_tiltUnits != 0)
        {
            state.Player.Pitch = Angle.FromUnits(q.PitchWord.Units + _tiltUnits);
        }

        bool latch = latchBefore ^ ((crossings & 1) != 0);
        state.Aircraft.StatusFlags = latch
            ? state.Aircraft.StatusFlags | AircraftStatusFlags.PoleCrossingLatch
            : state.Aircraft.StatusFlags & ~AircraftStatusFlags.PoleCrossingLatch;
        _projected = q;
    }

    private void ApplyPending(FlightKernelState state)
    {
        if (Pending is not { } to)
        {
            return;
        }

        Pending = null;
        if (to == Active)
        {
            return;
        }

        double jump = 0.0;
        if (Active == ActiveKernel.FreeFloat && _float is not null)
        {
            // The integer state is already the projection of the float state; measure the jump the
            // presentation makes (|ToFloat(Quantize(f)) − f| per field, in quanta), never apply it.
            jump = ProjectionJumpQuanta(_float);
        }

        if (to == ActiveKernel.Classic)
        {
            _float = null;
            _owner = null;
        }
        else
        {
            // Into either float flavour: start from the integer state exactly (ClassicFloat requires it — its float
            // state must BE the integer's; FreeFloat from the projection is the same thing).
            IntegerDualState start = IntegerDualState.Capture(state.Aircraft, state.Player, state.Window);
            _float = FlightStateTransform.ToFloat(start);
            _owner = state;
            _projected = start;
        }

        LastInputs = null;
        PreviousBoundary = null;
        PreviousInputs = null;
        Active = to;
        _switches.Add(new KernelSwitch(Boundaries, to, jump));
    }

    private static double ProjectionJumpQuanta(FloatFlightState f)
    {
        FloatFlightState back = FlightStateTransform.ToFloat(FlightStateTransform.Quantize(f));
        double q = FlightStateTransform.Quantum;
        double[] d =
        [
            Math.Abs(back.RollDegrees - f.RollDegrees), Math.Abs(back.PitchDegrees - f.PitchDegrees),
            Math.Abs(back.HeadingDegrees - f.HeadingDegrees), Math.Abs(back.XFeet - f.XFeet),
            Math.Abs(back.YFeet - f.YFeet), Math.Abs(back.ZFeet - f.ZFeet),
            Math.Abs(back.ForwardVelocityFps - f.ForwardVelocityFps),
            Math.Abs(back.LateralVelocityFps - f.LateralVelocityFps),
            Math.Abs(back.VerticalVelocityFps - f.VerticalVelocityFps),
            Math.Abs(back.VerticalSpeedFps - f.VerticalSpeedFps),
        ];
        return d.Max() / q;
    }

    private static int Mod(int units)
    {
        int r = units % Angle.FullCircle;
        return r < 0 ? r + Angle.FullCircle : r;
    }
}
