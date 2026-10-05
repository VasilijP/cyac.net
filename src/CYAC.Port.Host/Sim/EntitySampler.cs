using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Presentation;
using CYAC.Port.Core.Sim.Session;
using CYAC.Port.Render;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// THE ENTITY SAMPLER: the one place a presented frame samples every moving entity at the presenter's remainder —
/// pool objects from the <see cref="PoolMotionLedger"/>, grey rounds from their own law — along the forward ramp
/// (<see cref="ForwardRamp"/>).  It needs no finite differences, rate smoothing or teleport guesses.
/// </summary>
/// <remarks>
/// <para>
/// <b>Pure.</b>  A sample is a function of (the ledger at the newest boundary, the sim pose, the steps-ahead handed to
/// <see cref="BeginFrame"/>) and nothing else: no host clock, no random number, no memory of earlier FRAMES, no write
/// into the simulation.  The ledger is recorded per simulation step, so a frame that lands on the same (step,
/// remainder) draws the same pose however many frames came before it (480 fps × 0.25 and 120 fps × 1 draw the same
/// frames).
/// </para>
/// <para>
/// <b>Pool objects.</b>  <see cref="PoolMotionKind.Ramped"/>: position <c>B + Offset(Δ₀, τ, f)</c> per axis in Q8 with
/// the clamped trend <c>τ = Δ₀ − Δ₋₁</c> (zero under <c>motion-ramp frozen</c>), attitude words advanced by the last
/// word delta with NO trend (a trend from 0/1-unit word steps would oscillate; the residual snap is ≤ 1 unit = 1/8°).
/// <see cref="PoolMotionKind.Law"/> (a spawn-table projectile): its own law increment, from birth.
/// <see cref="PoolMotionKind.Coarse"/> and <see cref="PoolMotionKind.Raw"/>: not sampled here — the caller draws the
/// pose smoother's output (coarse) or the raw boundary pose.  A ledger record whose boundary is not the pose the
/// caller holds (the object was moved after the step) is never ramped.
/// </para>
/// <para>
/// <b>Rounds.</b>  A grey round flies a straight line at its tracer's speed (<see cref="GunneryRounds"/>), so its
/// increment is its law, <c>AccumulateDistance3d(pos, StepDistance(speed, dt), elevation, heading) − pos</c>: exact,
/// constant and known from birth — it needs no ledger and no history.
/// </para>
/// </remarks>
public sealed class EntitySampler
{
    /// <summary>The upper bound on the steps ahead (<see cref="ForwardRamp.MaxStepsAhead"/>).</summary>
    public const double MaxStepsAhead = ForwardRamp.MaxStepsAhead;

    /// <summary>How many steps ahead this frame samples: the presenter's remainder × the time-compression step multiplier.</summary>
    public double StepsAhead { get; private set; }

    /// <summary>
    /// The <c>motion-ramp</c> row: true (<c>rate-ramp</c>, opt-in) ramps each ramp's slope from the previous step's
    /// increment to this step's; false (<c>frozen</c>, the default) is the frozen-increment ramp (trend 0)
    /// everywhere.
    /// </summary>
    public bool RateRamp { get; set; }

    /// <summary>Pool objects sampled along their ramp this frame.</summary>
    public int RampedLastFrame { get; private set; }

    /// <summary>Projectiles sampled along their law this frame.</summary>
    public int LawLastFrame { get; private set; }

    /// <summary>Coarse movers handed to the pose smoother this frame.</summary>
    public int SmoothedLastFrame { get; private set; }

    /// <summary>Pool objects drawn raw this frame (births, discontinuities, stationary, unknown).</summary>
    public int RawLastFrame { get; private set; }

    /// <summary>Grey rounds sampled along their law this frame.</summary>
    public int RoundsLastFrame { get; private set; }

    /// <summary>
    /// The signed shorter-arc difference <c>a − b</c> in degrees (<see cref="ForwardRamp.ShortestArc"/>).
    /// </summary>
    /// <param name="a">One angle.</param>
    /// <param name="b">The other.</param>
    /// <returns>The difference in <c>[−180, 180)</c>.</returns>
    public static double ShortestArc(double a, double b) => ForwardRamp.ShortestArc(a, b);

    /// <summary>Starts a presented frame.</summary>
    /// <param name="stepsAhead">How far ahead to sample, in steps; clamped to <c>[0, </c><see cref="MaxStepsAhead"/><c>)</c>
    /// (NaN is 0).  Zero draws every entity at its raw boundary pose.</param>
    public void BeginFrame(double stepsAhead)
    {
        StepsAhead = double.IsNaN(stepsAhead) ? 0.0 : Math.Clamp(stepsAhead, 0.0, Math.BitDecrement(MaxStepsAhead));
        RampedLastFrame = 0;
        LawLastFrame = 0;
        SmoothedLastFrame = 0;
        RawLastFrame = 0;
        RoundsLastFrame = 0;
    }

    /// <summary>
    /// Samples one pool object.  True with the drawn pose when the ledger ramps it (<see cref="PoolMotionKind.Ramped"/> or
    /// <see cref="PoolMotionKind.Law"/>); false otherwise, with <paramref name="kind"/> telling the caller whether to
    /// ask the pose smoother (<see cref="PoolMotionKind.Coarse"/>) or draw <paramref name="raw"/>.
    /// </summary>
    /// <param name="ledger">The session's ledger.</param>
    /// <param name="objectRef">The pool object.</param>
    /// <param name="raw">Its sim pose at the newest boundary (world units, degrees).</param>
    /// <param name="drawn">The pose to draw when sampled; <paramref name="raw"/> otherwise.</param>
    /// <param name="kind">What the ledger says about it.</param>
    /// <returns>Whether the pose was sampled here.</returns>
    public bool TrySamplePool(
        PoolMotionLedger ledger, ushort objectRef, in PoseSmoother.Pose raw, out PoseSmoother.Pose drawn, out PoolMotionKind kind)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        drawn = raw;
        if (!ledger.TryGet(objectRef, out PoolMotion m)
            || m.X / 256.0 != raw.X || m.Y / 256.0 != raw.Y || m.Z / 256.0 != raw.Z)
        {
            kind = PoolMotionKind.Raw;
            RawLastFrame++;
            return false;
        }

        kind = m.Kind;
        switch (m.Kind)
        {
            case PoolMotionKind.Ramped:
                RampedLastFrame++;
                break;
            case PoolMotionKind.Law:
                LawLastFrame++;
                break;
            case PoolMotionKind.Coarse:
                SmoothedLastFrame++;
                return false;
            default:
                RawLastFrame++;
                return false;
        }

        double f = StepsAhead;
        if (f <= 0.0)
        {
            return true;
        }

        bool trend = RateRamp && m.Kind == PoolMotionKind.Ramped;
        double Axis(long d0, long dp) => ForwardRamp.Offset(d0, trend ? ForwardRamp.Trend(d0, dp) : 0.0, f) / 256.0;
        const double unit = CombatSceneObjects.DegreesPerUnit;
        drawn = new PoseSmoother.Pose(
            raw.X + Axis(m.Dx, m.PreviousDx),
            raw.Y + Axis(m.Dy, m.PreviousDy),
            raw.Z + Axis(m.Dz, m.PreviousDz),
            m.DHeading == 0 ? raw.HeadingDegrees : ForwardRamp.WrapLike(raw.HeadingDegrees + (m.DHeading * unit * f), raw.HeadingDegrees),
            m.DElevation == 0 ? raw.PitchDegrees : ForwardRamp.WrapLike(raw.PitchDegrees + (m.DElevation * unit * f), raw.PitchDegrees),
            m.DRoll == 0 ? raw.RollDegrees : ForwardRamp.WrapLike(raw.RollDegrees + (m.DRoll * unit * f), raw.RollDegrees));
        return true;
    }

    /// <summary>Samples one grey round along its own law (see the class remarks), world units.</summary>
    /// <param name="round">The round.</param>
    /// <param name="dt">The step's dt, PIT ticks (<c>[0xF11C]</c>, <see cref="MissionSession.SceneFrameDt"/>).</param>
    /// <returns>The drawn position.</returns>
    public (double X, double Y, double Z) SampleRound(in GunneryRounds.Round round, int dt)
    {
        RoundsLastFrame++;
        double f = StepsAhead;
        if (f <= 0.0)
        {
            return (round.X, round.Y, round.Z);
        }

        CombatPosition from = round.Position;
        CombatPosition to = CombatGeometry.AccumulateDistance3d(
            from, GunneryRounds.StepDistance(round.SpeedQ8, dt), round.Elevation, round.Heading);
        return (
            (from.X + ((double)((long)to.X - from.X) * f)) / 256.0,
            (from.Y + ((double)((long)to.Y - from.Y) * f)) / 256.0,
            (from.Z + ((double)((long)to.Z - from.Z) * f)) / 256.0);
    }

    /// <summary>
    /// PRECISE GUNNERY — a module bullet sampled ahead of its step boundary along its own velocity (a ballistic
    /// bullet over one step is a straight line to well under a foot), on the same step fraction as every other
    /// entity.
    /// </summary>
    /// <param name="bullet">The bullet.</param>
    /// <param name="dt">The step's dt in ticks.</param>
    public (double X, double Y, double Z) SampleBullet(CYAC.Port.Core.Sim.Gunnery.Bullet bullet, int dt)
    {
        ArgumentNullException.ThrowIfNull(bullet);
        RoundsLastFrame++;
        double f = StepsAhead;
        CYAC.Port.Core.Sim.Gunnery.Vec3D p = bullet.Position;
        if (f <= 0.0)
        {
            return (p.X, p.Y, p.Z);
        }

        double seconds = f * dt / CYAC.Port.Core.Sim.TickClock.TicksPerSecond;
        CYAC.Port.Core.Sim.Gunnery.Vec3D v = bullet.Velocity;
        return (p.X + (v.X * seconds), p.Y + (v.Y * seconds), p.Z + (v.Z * seconds));
    }
}
