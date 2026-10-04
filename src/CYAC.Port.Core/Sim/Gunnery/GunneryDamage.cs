namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the DAMAGE LAW of one bullet and the per-victim CARRY that pays it out in whole points:
/// precise inside, the byte outside.
/// </summary>
/// <remarks>
/// <para>
/// <c>bulletDamage = damageScale × damageMultiplier × (1 − armour/κ) / N × bulletPower</c> — no die.  The original's
/// mean base damage per tracer is <c>damageScale</c> itself (<c>(scale × (r + 0xC0)) &gt;&gt; 8</c> averages <c>scale
/// × 255.5/256</c>, <c>EngagementFireResolver.Body</c>, <c>image@0x0BE0B..0x0BE45</c>), and a tracer stood for <c>N =
/// ammoPerShot</c> rounds, so a round carries <c>1/N</c> of it.  Armour (prototype <c>+0x0A</c>, 0..7) is a FACTOR on
/// the final damage; κ ≤ 0 disables it and the factor is clamped to <c>[0, 1]</c>.
/// </para>
/// <para>
/// The module multiplies the result by one more factor, the victim's TOUGHNESS (<see cref="GunneryTable.Toughness"/>:
/// the gun table's per-prototype <c>toughness</c> × the <c>prop-toughness</c> knob for the WW2 propeller prototypes,
/// AI and player victims alike), skipped when it is exactly 1.  It is applied in <c>GunneryModule.PayDamage</c>, so
/// the carry, the subsystem meters and the arms all see the reduced damage.
/// </para>
/// <para>
/// The carry is Q8: each bullet adds <c>round(damage × 256)</c>; whole points (<c>carry &gt;&gt; 8</c>) are paid, the
/// remainder stays.  So the paid total after any number of bullets is <c>floor(Σ q8 / 256)</c>, and no point is ever
/// lost or skipped.
/// </para>
/// </remarks>
public static class GunneryDamage
{
    /// <summary>The armour factor <c>1 − armour/κ</c>, clamped to <c>[0, 1]</c>; 1 when κ ≤ 0.</summary>
    /// <param name="armour">The victim prototype's <c>+0x0A</c>.</param>
    /// <param name="kappa">κ.</param>
    public static double ArmourFactor(int armour, double kappa) =>
        kappa <= 0.0 ? 1.0 : Math.Clamp(1.0 - (armour / kappa), 0.0, 1.0);

    /// <summary>One bullet's damage, points (real).</summary>
    /// <param name="damageScale">The weapon class's <c>+0x22</c>.</param>
    /// <param name="damageMultiplier">Its <c>+0x23</c>.</param>
    /// <param name="ammoPerShot">Its <c>+0x2C</c> N (≤ 0 reads as 1).</param>
    /// <param name="armour">The victim's armour.</param>
    /// <param name="knobs">κ and the power hand.</param>
    public static double PerBullet(int damageScale, int damageMultiplier, int ammoPerShot, int armour, GunneryKnobs knobs) =>
        damageScale * damageMultiplier * ArmourFactor(armour, knobs.ArmourKappa) / Math.Max(1, ammoPerShot) * knobs.BulletPower;

    /// <summary>The Q8 quantum a bullet adds to the carry.</summary>
    /// <param name="damage">The real damage.</param>
    public static int ToQ8(double damage) => (int)Math.Round(Math.Max(0.0, damage) * 256.0, MidpointRounding.ToEven);

    /// <summary>Adds a bullet's quantum to a carry and returns the whole points to pay.</summary>
    /// <param name="carry">The victim's Q8 carry (in/out).</param>
    /// <param name="q8">The bullet's quantum.</param>
    public static int Pay(ref int carry, int q8)
    {
        carry += q8;
        int whole = carry >> 8;
        carry -= whole << 8;
        return whole;
    }
}

/// <summary>
/// Precise gunnery — the reinforcement-on-contact die, ADJUSTED for the number of rolls so the overall odds stay the
/// original's.
/// </summary>
/// <remarks>
/// <para>
/// The original rolls <c>engagement_player_contact_coalition_spawn</c>'s entry die ONCE per scoring tracer
/// (<c>image@0x0C092</c> → <c>image@0x0BA31</c>), and a tracer stood for a whole 64-tick burst of <c>N</c> rounds all
/// striking.  The module rolls it on EVERY scoring player bullet, so with <c>M</c> rolls where the original made one the
/// per-roll probability becomes <c>p' = 1 − (1 − p)^(1/M)</c> and the chance that at least one of the <c>M</c> passes
/// is <c>p</c> again.
/// </para>
/// <para>
/// <b>M</b> (<see cref="RollsPerOriginalBurst"/>) = the battery's real rounds in one 64-tick burst window:
/// <c>Σ count × rpm / 60 × 64 / ticksPerSecond</c> — the ratio of the real cadence to the game's
/// (<c>N</c> rounds per window) times the game's <c>N</c>.  It is the number of
/// scoring rounds a burst-equivalent delivers when it scores the way the original's tracer did (all of it on target),
/// so a fully scoring burst triggers the reaction with exactly the original's probability; a burst that only partly
/// scores — the mesh and the scatter — rolls fewer times and triggers it less, which is the geometry doing what the die
/// used to.  Floor 1 (a slow gun never rolls more often than the original).
/// </para>
/// </remarks>
public static class ReinforcementOdds
{
    /// <summary>M for a battery.</summary>
    /// <param name="roundsPerSecond">The battery's real rounds per second.</param>
    /// <param name="ticksPerSecond">The clock.</param>
    public static double RollsPerOriginalBurst(double roundsPerSecond, double ticksPerSecond) =>
        Math.Max(1.0, roundsPerSecond * Battery.WindowTicks / ticksPerSecond);

    /// <summary>The per-roll probability that keeps <paramref name="p"/> per <paramref name="m"/> rolls.</summary>
    /// <param name="p">The original's per-burst probability, 0..1.</param>
    /// <param name="m">The rolls per original burst (≥ 1).</param>
    public static double PerRoll(double p, double m) =>
        m <= 1.0 ? p : 1.0 - Math.Pow(1.0 - Math.Clamp(p, 0.0, 1.0), 1.0 / m);
}
