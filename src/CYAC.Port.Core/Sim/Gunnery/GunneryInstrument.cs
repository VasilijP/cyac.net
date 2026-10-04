using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — a HEADLESS CALIBRATION INSTRUMENT that bears rounds of its own inside the module's step (the
/// census gunner).  It is never installed on a live or a recorded sortie: its rounds are not inputs, so a log could
/// not replay them (the host refuses <c>--record</c> with <c>--gunner</c>).
/// </summary>
public interface IGunneryInstrument
{
    /// <summary>
    /// Called once per module step, after the batteries' births and before the bullets fly: append the rounds born in
    /// <c>(prevTick, nowTick]</c>.  They then fly this same step from their own birth tick, exactly as a battery's rounds.
    /// </summary>
    /// <param name="mission">The session.</param>
    /// <param name="module">The module.</param>
    /// <param name="prevTick">The step's start, ticks.</param>
    /// <param name="nowTick">The step's end, ticks.</param>
    /// <param name="rounds">Where to append.</param>
    void Bear(MissionSession mission, GunneryModule module, double prevTick, long nowTick, List<InstrumentRound> rounds);
}

/// <summary>
/// Precise gunnery — a read-only census observer of the module's bullets
/// (<see cref="GunneryModule.BulletObserver"/>): the AI-on-player census measures each AI round's closest approach to
/// the player with it.  Never installed on a live or recorded sortie.
/// </summary>
public interface IGunneryBulletObserver
{
    /// <summary>One bullet's flight over one step.</summary>
    /// <param name="bullet">The bullet (its position is still the step's start).</param>
    /// <param name="from">Where it flew from this step, feet.</param>
    /// <param name="to">Where it flew to (the crossing point when it struck), feet.</param>
    /// <param name="victim">The object it struck this step, or 0.</param>
    /// <param name="ended">True when this was its last step (struck, expired or into the ground).</param>
    void Flew(Bullet bullet, Vec3D from, Vec3D to, ushort victim, bool ended);
}

/// <summary>One instrument round, as born.</summary>
/// <param name="Owner">Whose round it is (the census gunner fires as the PLAYER, so the player's damage law applies).</param>
/// <param name="WeaponClassRef">The weapon class (its damage scale, multiplier, rounds per burst, lifetime).</param>
/// <param name="Muzzle">The birth point, feet.</param>
/// <param name="Velocity">The launch velocity (muzzle velocity along the scattered direction + the shooter's), ft/s.</param>
/// <param name="Tick">The birth tick (fractional, inside the step).</param>
/// <param name="DragPerFoot">The gun's sea-level drag constant.</param>
/// <param name="IsTracer">Whether it is a tracer (presentation only).</param>
/// <param name="RollsPerBurst">M for the reinforcement odds (<see cref="ReinforcementOdds"/>).</param>
public readonly record struct InstrumentRound(
    ushort Owner, ushort WeaponClassRef, Vec3D Muzzle, Vec3D Velocity, double Tick, double DragPerFoot, bool IsTracer, double RollsPerBurst);

/// <summary>A ballistic lead solution (<see cref="LeadSolver.Solve"/>).</summary>
/// <param name="Direction">The unit aim direction to fire along (before scatter).</param>
/// <param name="TimeOfFlight">Seconds to the closest approach to the predicted target.</param>
/// <param name="MissFeet">The predicted miss distance at that closest approach, flying <see cref="Direction"/> unscattered.</param>
/// <param name="PredictedTarget">The target's predicted point at <see cref="TimeOfFlight"/>.</param>
/// <param name="Reaches">False when the round's life ends before it reaches the target's range.</param>
/// <param name="AimPoint">The corrected aim point the <see cref="Direction"/> points at from the muzzle (feet):
/// another muzzle a few feet away fires at it too (the AI's wing guns converge on it).</param>
public readonly record struct LeadSolution(
    Vec3D Direction, double TimeOfFlight, double MissFeet, Vec3D PredictedTarget, bool Reaches, Vec3D AimPoint = default);

/// <summary>
/// Precise gunnery — the census gunner's fire-control computer: where to point a gun so its round meets a moving
/// target, flying the module's OWN ballistics (<see cref="Ballistics.Fly"/>: muzzle velocity + shooter velocity,
/// gravity, ISA-density drag), the target predicted on a constant-acceleration path.
/// </summary>
/// <remarks>
/// Iteration: aim at the target; fly the round; take its closest approach to the moving predicted target point; move
/// the aim point by the miss vector; repeat (<c>iterations</c> corrections, default 2);
/// a last fly reports the residual miss.  Sub-step 1/256 s (the module's own), closest approach interpolated linearly
/// within a sub-step.  Deterministic.  One solver, two callers: the census mount, and <see cref="GunneryModule"/>'s
/// AI rounds under <see cref="AiAimLaw.Lead"/>.
/// </remarks>
public static class LeadSolver
{
    /// <summary>The sub-step, seconds (the integrator's own maximum, <see cref="Ballistics.MaxSubStepSeconds"/>).</summary>
    public const double StepSeconds = Ballistics.MaxSubStepSeconds;

    /// <summary>Solves.</summary>
    /// <param name="muzzle">The muzzle, feet.</param>
    /// <param name="shooterVelocity">The shooter's velocity, ft/s.</param>
    /// <param name="target">The target's position now, feet.</param>
    /// <param name="targetVelocity">Its velocity, ft/s.</param>
    /// <param name="targetAcceleration">Its acceleration, ft/s² (zero = straight-line prediction).</param>
    /// <param name="gun">The gun (muzzle velocity, drag).</param>
    /// <param name="lifeSeconds">The round's life, seconds.</param>
    /// <param name="iterations">How many corrections.</param>
    public static LeadSolution Solve(
        Vec3D muzzle, Vec3D shooterVelocity, Vec3D target, Vec3D targetVelocity, Vec3D targetAcceleration, GunSpec gun,
        double lifeSeconds, int iterations = 2)
    {
        ArgumentNullException.ThrowIfNull(gun);
        Vec3D aimPoint = target;
        Approach approach = default;
        for (int i = 0; i <= iterations; i++)
        {
            Vec3D direction = Unit(aimPoint - muzzle);
            approach = Fly(muzzle, shooterVelocity, direction, target, targetVelocity, targetAcceleration, gun, lifeSeconds);
            if (i < iterations)
            {
                aimPoint += approach.Miss;
            }
            else
            {
                return new LeadSolution(direction, approach.Seconds, approach.Miss.Length, approach.TargetAt, approach.Reaches, aimPoint);
            }
        }

        return default;   // unreachable
    }

    /// <summary>
    /// The predicted miss of a round fired along <paramref name="direction"/> (unscattered) against the predicted target:
    /// the distance at closest approach, and when.  The flying bot's trigger test (its guns point along the nose).
    /// </summary>
    /// <param name="muzzle">The muzzle, feet.</param>
    /// <param name="shooterVelocity">The shooter's velocity, ft/s.</param>
    /// <param name="direction">The unit direction fired along.</param>
    /// <param name="target">The target's position now, feet.</param>
    /// <param name="targetVelocity">Its velocity, ft/s.</param>
    /// <param name="targetAcceleration">Its acceleration, ft/s².</param>
    /// <param name="gun">The gun.</param>
    /// <param name="lifeSeconds">The round's life, seconds.</param>
    public static (double MissFeet, double Seconds, bool Reaches) Miss(
        Vec3D muzzle, Vec3D shooterVelocity, Vec3D direction, Vec3D target, Vec3D targetVelocity, Vec3D targetAcceleration,
        GunSpec gun, double lifeSeconds)
    {
        ArgumentNullException.ThrowIfNull(gun);
        Approach a = Fly(muzzle, shooterVelocity, Unit(direction), target, targetVelocity, targetAcceleration, gun, lifeSeconds);
        return (a.Miss.Length, a.Seconds, a.Reaches);
    }

    private readonly record struct Approach(Vec3D Miss, double Seconds, Vec3D TargetAt, bool Reaches);

    private static Approach Fly(
        Vec3D muzzle, Vec3D shooterVelocity, Vec3D direction, Vec3D target, Vec3D targetVelocity, Vec3D targetAcceleration,
        GunSpec gun, double lifeSeconds)
    {
        Vec3D p = muzzle;
        Vec3D v = (direction * gun.MuzzleVelocityFps) + shooterVelocity;
        Vec3D r0 = p - target;
        double bestDistance = r0.Length;
        double bestSeconds = 0.0;
        Vec3D bestMiss = target - p;
        int steps = Math.Max(1, (int)Math.Ceiling(lifeSeconds / StepSeconds));
        bool closing = true;
        for (int i = 1; i <= steps && closing; i++)
        {
            double t = i * StepSeconds;
            Ballistics.Fly(ref p, ref v, StepSeconds, gun.SeaLevelDragPerFoot);
            Vec3D at = TargetAt(target, targetVelocity, targetAcceleration, t);
            Vec3D r1 = p - at;

            // The relative path over the sub-step as a straight segment r0 → r1: its closest point to the origin.
            Vec3D dr = r1 - r0;
            double len2 = dr.LengthSquared;
            double u = len2 > 0.0 ? Math.Clamp(-r0.Dot(dr) / len2, 0.0, 1.0) : 0.0;
            Vec3D closest = r0 + (dr * u);
            double distance = closest.Length;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestSeconds = t - StepSeconds + (u * StepSeconds);
                bestMiss = -closest;
            }

            closing = r1.Length <= r0.Length;   // stop once the round is past its closest approach and opening
            r0 = r1;
        }

        bool reaches = !closing;   // its life ended while still closing = it never reached the target's range
        return new Approach(bestMiss, bestSeconds, TargetAt(target, targetVelocity, targetAcceleration, bestSeconds), reaches);
    }

    private static Vec3D TargetAt(Vec3D target, Vec3D velocity, Vec3D acceleration, double t) =>
        target + (velocity * t) + (acceleration * (0.5 * t * t));

    private static Vec3D Unit(Vec3D v)
    {
        double length = v.Length;
        return length > 0.0 ? v / length : new Vec3D(0, 0, 1);
    }
}
