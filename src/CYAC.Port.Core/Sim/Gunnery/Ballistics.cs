namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — a bullet's flight: gravity and a quadratic drag law, flown in FEET and SECONDS.
/// </summary>
/// <remarks>
/// <para>
/// <c>dv/dt = g − k·σ(h)·|v|·v</c> with <c>g = (0, −32.174, 0)</c> ft/s² (<c>platform</c>: standard gravity,
/// 9.80665 m/s²), <c>k = ρ₀·Cd·A/(2m)</c> per foot at sea level (<see cref="GunSpec.SeaLevelDragPerFoot"/>) and
/// <c>σ(h)</c> the ISA density ratio at the bullet's altitude.  World Y is up and Y = 0 is the ground plane (the
/// terrain is a flat plane, runtime-proven).
/// </para>
/// <para>
/// Integrator: fixed sub-steps of at most <see cref="MaxSubStepSeconds"/>, each a midpoint (RK2) step — exact for the
/// gravity-only parabola, second order with drag.  Deterministic: the same inputs give the same doubles.
/// </para>
/// </remarks>
public static class Ballistics
{
    /// <summary>Standard gravity, ft/s² (9.80665 m/s² ÷ 0.3048).</summary>
    public const double GravityFps2 = 9.80665 / 0.3048;

    /// <summary>The longest sub-step the integrator takes, seconds (1/256 s — five per 5-tick sim step).</summary>
    public const double MaxSubStepSeconds = 1.0 / 256.0;

    /// <summary>The tropopause, feet (11,000 m).</summary>
    public const double TropopauseFeet = 11_000.0 / 0.3048;

    /// <summary>
    /// The ISA density ratio <c>ρ/ρ₀</c> at an altitude (<c>platform</c>: ICAO standard atmosphere — troposphere
    /// <c>(1 − 0.0065·h/288.15)^4.25588</c>, h in metres; above 11 km <c>0.29707·exp(−(h − 11000)/6341.6)</c>).
    /// </summary>
    /// <param name="altitudeFeet">The altitude, feet (below 0 reads as 0).</param>
    public static double DensityRatio(double altitudeFeet)
    {
        double metres = Math.Max(0.0, altitudeFeet) * 0.3048;
        if (metres <= 11_000.0)
        {
            return Math.Pow(1.0 - (0.0065 * metres / 288.15), 4.25588);
        }

        return 0.29707 * Math.Exp(-(metres - 11_000.0) / 6341.6);
    }

    /// <summary>The acceleration at a state, ft/s².</summary>
    /// <param name="position">The position, feet.</param>
    /// <param name="velocity">The velocity, ft/s.</param>
    /// <param name="dragPerFoot">The sea-level drag constant, per foot.</param>
    public static Vec3D Acceleration(Vec3D position, Vec3D velocity, double dragPerFoot)
    {
        double drag = dragPerFoot * DensityRatio(position.Y) * velocity.Length;
        return new Vec3D(-drag * velocity.X, -GravityFps2 - (drag * velocity.Y), -drag * velocity.Z);
    }

    /// <summary>Flies a bullet for <paramref name="seconds"/>.</summary>
    /// <param name="position">The position, feet (advanced in place).</param>
    /// <param name="velocity">The velocity, ft/s (advanced in place).</param>
    /// <param name="seconds">How long.</param>
    /// <param name="dragPerFoot">The sea-level drag constant, per foot; 0 = vacuum.</param>
    public static void Fly(ref Vec3D position, ref Vec3D velocity, double seconds, double dragPerFoot)
    {
        if (seconds <= 0.0)
        {
            return;
        }

        int steps = Math.Max(1, (int)Math.Ceiling(seconds / MaxSubStepSeconds));
        double h = seconds / steps;
        for (int i = 0; i < steps; i++)
        {
            Vec3D a1 = Acceleration(position, velocity, dragPerFoot);
            Vec3D vMid = velocity + (a1 * (h / 2.0));
            Vec3D pMid = position + (velocity * (h / 2.0));
            Vec3D a2 = Acceleration(pMid, vMid, dragPerFoot);
            position += vMid * h;
            velocity += a2 * h;
        }
    }
}
