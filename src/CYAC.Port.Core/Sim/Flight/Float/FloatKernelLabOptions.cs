namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// LAB-ONLY attribution switches: each re-enables ONE of the integer kernel's truncations inside the float
/// kernel, so a divergence between the two can be attributed to the law that causes it.
/// </summary>
/// <remarks>
/// <para>
/// The integer's truncations are part of the original's tuned handling, not noise to remove, so there are TWO
/// named flavours, both shipped behind the three-way physics mode:
/// <see cref="SameDynamics"/> (every switch ON, the <c>classic.float</c> engine) and <see cref="Continuous"/> (every
/// switch OFF, the <c>free-float</c> engine); a test pins both.  With every switch ON (<see cref="AllOn"/>) and
/// whole-step integration, the float kernel reproduces the integer apply-velocity stage to within half a quantum on
/// every DUAL field; that is the proof the continuous transcription is the same law.  Switches are
/// never a tuning knob: a drift the gauge shows with them OFF is reported with its sign and rate.
/// </para>
/// </remarks>
public sealed record FloatKernelLabOptions
{
    /// <summary>
    /// The lab harness advances each step in ONE sub-step of <c>dt</c> ticks (the integer's granularity)
    /// instead of <c>dt</c> sub-steps of one tick.  Read by the harness (<see cref="FloatFlightKernel.StepFrame"/>),
    /// not by <see cref="FloatFlightKernel.Step(FloatFlightState, FloatKinematicInputs, int, FloatKernelLabOptions)"/>.
    /// </summary>
    public bool WholeStepIntegration { get; init; }

    /// <summary>
    /// Trig arguments are the 1/8° phase-8 fold of the accumulator (<c>image@0x2BF0B</c>) instead of the
    /// continuous angle — for the Euler transform (<c>image@0x2BD7D</c>/<c>image@0x2BDA7</c>) and the
    /// projection (<c>image@0x2BF5B</c>).
    /// </summary>
    public bool QuantizedTrigAngles { get; init; }

    /// <summary>
    /// The 721-entry sine table (peak 16383) and the integer fixed-point arithmetic of the Euler transform
    /// (<c>orientation_trig_helper @image@0x2BB98</c>) and the Q14 rotation matrix
    /// (<c>gfx_rot_mat3_from_euler @image@0x14D9C</c>, <c>mat3_mat3_multiply_to_dest @image@0x1BD6A</c>),
    /// with the projection's <c>&gt;&gt; 8</c> when the velocity is also floored.  Implies
    /// <see cref="QuantizedTrigAngles"/> (a table cannot be read at a continuous angle).
    /// </summary>
    public bool FixedPointTrig { get; init; }

    /// <summary>
    /// The body velocity is floored to whole ft/s before the rotation — the <c>(block &lt;&lt; 8) &gt;&gt; 16</c>
    /// extraction at <c>image@0x2BAE6..0x2BB25</c>.
    /// </summary>
    public bool ProjectionVelocityFloor { get; init; }

    /// <summary>
    /// Attitude increments go through <c>velocity_scale_by_dt @image@0x2BA52</c> (fast fork floors, slow
    /// fork truncates toward zero) on the rate rounded to an integer.
    /// </summary>
    public bool AttitudeIntegrationTruncation { get; init; }

    /// <summary>Position increments go through <c>velocity_scale_by_dt</c> on the Q8 world velocity (<c>image@0x2BFE4..0x2C01C</c>).</summary>
    public bool PositionIntegrationTruncation { get; init; }

    /// <summary>
    /// The nose-down step is <c>muldiv16_signed_shr8(linear_interp_clamped(0x100, v), dt)</c>
    /// (<c>image@0x2BE8E</c>, <c>image@0x2BA9A</c>) — truncating divide, then floor.
    /// </summary>
    public bool NoseDownTruncation { get; init; }

    /// <summary>
    /// The wind-drift decay keeps the integer's 16-bit semantics (<c>image@0x2BDBE..0x2BDC8</c>): it decays past
    /// zero and leaves an inert positive remainder, instead of stopping at zero.
    /// </summary>
    public bool WindDecayResidue { get; init; }

    /// <summary>
    /// Every switch OFF: the continuous laws with none of the integer's truncations — the <c>free-float</c>
    /// physics engine, a DIFFERENT aeroplane (it turns and sinks differently).  It is one of two shipped flavours, not "the" default.
    /// </summary>
    public static FloatKernelLabOptions Continuous { get; } = new();

    /// <summary>
    /// Every switch ON (<see cref="AllOn"/>): the integer's per-step increments computed exactly
    /// as the integer computes them (0 quanta of difference on 469,903 steps) — the <c>classic.float</c> physics
    /// engine, the SAME aeroplane, whose pose is ramped linearly within the step for presentation
    /// (<see cref="FloatFlightKernel.SampleSameDynamics"/>).
    /// </summary>
    public static FloatKernelLabOptions SameDynamics => AllOn;

    /// <summary>Every switch ON — the reproduction gate (= <see cref="SameDynamics"/>).</summary>
    public static FloatKernelLabOptions AllOn { get; } = new()
    {
        WholeStepIntegration = true,
        QuantizedTrigAngles = true,
        FixedPointTrig = true,
        ProjectionVelocityFloor = true,
        AttitudeIntegrationTruncation = true,
        PositionIntegrationTruncation = true,
        NoseDownTruncation = true,
        WindDecayResidue = true,
    };

    /// <summary>Whether any switch is ON.</summary>
    public bool AnyOn =>
        WholeStepIntegration || QuantizedTrigAngles || FixedPointTrig || ProjectionVelocityFloor
        || AttitudeIntegrationTruncation || PositionIntegrationTruncation || NoseDownTruncation
        || WindDecayResidue;

    /// <summary>The switch names, in declaration order.</summary>
    public static IReadOnlyList<string> SwitchNames { get; } =
    [
        nameof(WholeStepIntegration),
        nameof(QuantizedTrigAngles),
        nameof(FixedPointTrig),
        nameof(ProjectionVelocityFloor),
        nameof(AttitudeIntegrationTruncation),
        nameof(PositionIntegrationTruncation),
        nameof(NoseDownTruncation),
        nameof(WindDecayResidue),
    ];

    /// <summary>
    /// <see cref="AllOn"/> with exactly one named switch OFF — the leave-one-out attribution: how far the float
    /// kernel moves from the exact reproduction when only that one truncation is removed.
    /// </summary>
    /// <param name="name">One of <see cref="SwitchNames"/>.</param>
    public static FloatKernelLabOptions AllExcept(string name) => name switch
    {
        nameof(WholeStepIntegration) => AllOn with { WholeStepIntegration = false },
        nameof(QuantizedTrigAngles) => AllOn with { QuantizedTrigAngles = false, FixedPointTrig = false },
        nameof(FixedPointTrig) => AllOn with { FixedPointTrig = false },
        nameof(ProjectionVelocityFloor) => AllOn with { ProjectionVelocityFloor = false },
        nameof(AttitudeIntegrationTruncation) => AllOn with { AttitudeIntegrationTruncation = false },
        nameof(PositionIntegrationTruncation) => AllOn with { PositionIntegrationTruncation = false },
        nameof(NoseDownTruncation) => AllOn with { NoseDownTruncation = false },
        nameof(WindDecayResidue) => AllOn with { WindDecayResidue = false },
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "not a lab switch"),
    };

    /// <summary>An options value with exactly one named switch ON.</summary>
    /// <param name="name">One of <see cref="SwitchNames"/>.</param>
    public static FloatKernelLabOptions Only(string name) => name switch
    {
        nameof(WholeStepIntegration) => new() { WholeStepIntegration = true },
        nameof(QuantizedTrigAngles) => new() { QuantizedTrigAngles = true },
        nameof(FixedPointTrig) => new() { FixedPointTrig = true },
        nameof(ProjectionVelocityFloor) => new() { ProjectionVelocityFloor = true },
        nameof(AttitudeIntegrationTruncation) => new() { AttitudeIntegrationTruncation = true },
        nameof(PositionIntegrationTruncation) => new() { PositionIntegrationTruncation = true },
        nameof(NoseDownTruncation) => new() { NoseDownTruncation = true },
        nameof(WindDecayResidue) => new() { WindDecayResidue = true },
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "not a lab switch"),
    };
}
