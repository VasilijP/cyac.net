using CYAC.Port.Core.Sim.Combat;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the <see cref="ICombatRandom"/> an ORIGINAL roulette arm draws its own internal law from
/// when the module dispatches it: an arm keeps its own random draw, routed through the <c>Gunnery</c> stream.  The draws are uniform like <c>prng_rand8</c>/<c>prng_rand_bounded</c> (<c>image@0x19F06</c>,
/// <c>image@0x19F0E</c>: <c>[0, bound)</c>, <c>bound 0 → 0</c>), so an arm's law is the original's; only the
/// generator is the module's, so a located hit never moves the kernel's shared LFSR word <c>[0x07A8]</c>.
/// </summary>
/// <param name="random">The module's <c>Gunnery</c> stream.</param>
public sealed class GunneryCombatRandom(GunneryRandom random) : ICombatRandom
{
    private readonly GunneryRandom _random = random ?? throw new ArgumentNullException(nameof(random));

    /// <inheritdoc/>
    public byte Rand8() => _random.NextByte();

    /// <inheritdoc/>
    public int RandBounded(int bound)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bound);
        return bound == 0 ? 0 : Math.Min(bound - 1, (int)(_random.NextDouble() * bound));
    }
}

/// <summary>
/// Precise gunnery — the PLAYER's per-subsystem damage meters (port state beside the accumulator) and the latch
/// of each ladder stage: a stage fires once, the first time its meter reaches the threshold.
/// </summary>
public sealed class PlayerSubsystemMeters
{
    private readonly int[] _meterQ8 = new int[HitRegionTable.SubsystemCount];
    private readonly int[] _stagesFired = new int[HitRegionTable.SubsystemCount];

    /// <summary>A meter, damage points.</summary>
    /// <param name="subsystem">The subsystem.</param>
    public double Points(HitSubsystem subsystem) => _meterQ8[(int)subsystem] / 256.0;

    /// <summary>How many of a ladder's stages have fired.</summary>
    /// <param name="subsystem">The subsystem.</param>
    public int StagesFired(HitSubsystem subsystem) => _stagesFired[(int)subsystem];

    /// <summary>Adds one located bullet and returns the stages it carried the meter across, in order.</summary>
    /// <param name="subsystem">Where it struck.</param>
    /// <param name="damage">The bullet's real damage (before the carry).</param>
    /// <param name="table">The region law.</param>
    /// <param name="knobs">The region knobs.</param>
    /// <param name="crossed">Filled with the stages crossed.</param>
    public void Add(HitSubsystem subsystem, double damage, HitRegionTable table, GunneryRegionKnobs knobs, List<HitStage> crossed)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(knobs);
        ArgumentNullException.ThrowIfNull(crossed);
        crossed.Clear();
        int i = (int)subsystem;
        SubsystemLaw law = table.Laws[i];
        _meterQ8[i] += GunneryDamage.ToQ8(damage * law.Factor * knobs.FactorScale(subsystem));
        while (_stagesFired[i] < law.Stages.Count
               && _meterQ8[i] >= GunneryDamage.ToQ8(law.Stages[_stagesFired[i]].Points * knobs.ThresholdScale(subsystem)))
        {
            crossed.Add(law.Stages[_stagesFired[i]]);
            _stagesFired[i]++;
        }
    }

    /// <summary>Folds the meters into a checkpoint hash.</summary>
    /// <param name="put">The module's hash writer.</param>
    public void AppendTo(Action<double> put)
    {
        ArgumentNullException.ThrowIfNull(put);
        for (int i = 0; i < HitRegionTable.SubsystemCount; i++)
        {
            put(_meterQ8[i]);
            put(_stagesFired[i]);
        }
    }
}

/// <summary>
/// Precise gunnery — one AI victim's located damage: per-subsystem meters, per-engine meters, and the three
/// latches the location law raises (pilot killed, an engine burning/out, the tanks burning).
/// </summary>
public sealed class AiVictimMeters
{
    /// <summary>Builds the meters for a victim with <paramref name="engines"/> engines.</summary>
    /// <param name="engines">The class's engine count (≥ 1).</param>
    public AiVictimMeters(int engines)
    {
        int n = Math.Max(1, engines);
        EngineQ8 = new int[n];
        EngineBurning = new bool[n];
        EngineOut = new bool[n];
    }

    /// <summary>The engagement block the meters belong to (a recycled pool slot gets fresh meters).</summary>
    public ushort BlockRef { get; init; }

    /// <summary>The engagement prototype the meters belong to.</summary>
    public ushort Prototype { get; init; }

    /// <summary>The per-subsystem meters, Q8 points.</summary>
    public int[] MeterQ8 { get; } = new int[HitRegionTable.SubsystemCount];

    /// <summary>The per-engine meters, Q8 points.</summary>
    public int[] EngineQ8 { get; }

    /// <summary>Which engines burn.</summary>
    public bool[] EngineBurning { get; }

    /// <summary>Which engines are out.</summary>
    public bool[] EngineOut { get; }

    /// <summary>The tanks burn.</summary>
    public bool FuelBurning { get; set; }

    /// <summary>The pilot is dead.</summary>
    public bool PilotKilled { get; set; }

    /// <summary>The last shooter whose bullet fed a burning source (the kill's attacker if the burn finishes it).</summary>
    public ushort LastAttacker { get; set; }

    /// <summary>That bullet's weapon class.</summary>
    public ushort LastWeaponClass { get; set; }

    /// <summary>That bullet's M.</summary>
    public double LastRolls { get; set; } = 1.0;

    /// <summary>How many sources burn (each burning engine, plus the tanks).</summary>
    public int BurningSources => EngineBurning.Count(b => b) + (FuelBurning ? 1 : 0);

    /// <summary>Whether every engine is out.</summary>
    public bool AllEnginesOut => EngineOut.All(o => o);

    /// <summary>Folds the meters into a checkpoint hash.</summary>
    /// <param name="put">The module's hash writer.</param>
    public void AppendTo(Action<double> put)
    {
        ArgumentNullException.ThrowIfNull(put);
        foreach (int m in MeterQ8)
        {
            put(m);
        }

        for (int e = 0; e < EngineQ8.Length; e++)
        {
            put(EngineQ8[e]);
            put(EngineBurning[e] ? 1 : 0);
            put(EngineOut[e] ? 1 : 0);
        }

        put(BlockRef);
        put(Prototype);
        put(FuelBurning ? 1 : 0);
        put(PilotKilled ? 1 : 0);
        put(LastAttacker);
        put(LastWeaponClass);
        put(LastRolls);
    }
}

/// <summary>What one located hit did to an AI victim.</summary>
/// <param name="PilotKilled">The cockpit meter reached the kill threshold on this bullet.</param>
/// <param name="StartedBurning">A source (an engine or the tanks) started burning on this bullet.</param>
/// <param name="AllEnginesOut">The last engine went out on this bullet.</param>
public readonly record struct AiLocationOutcome(bool PilotKilled, bool StartedBurning, bool AllEnginesOut);

/// <summary>Precise gunnery — the AI location law as a pure function over <see cref="AiVictimMeters"/>.</summary>
public static class AiLocationLaw
{
    /// <summary>Adds one located bullet to an AI victim's meters.</summary>
    /// <param name="meters">The victim's meters.</param>
    /// <param name="subsystem">Where it struck.</param>
    /// <param name="engine">Which engine, for <see cref="HitSubsystem.Engine"/>.</param>
    /// <param name="damage">The bullet's real damage.</param>
    /// <param name="table">The region law.</param>
    /// <param name="knobs">The region knobs.</param>
    public static AiLocationOutcome Add(
        AiVictimMeters meters, HitSubsystem subsystem, int engine, double damage, HitRegionTable table, GunneryRegionKnobs knobs)
    {
        ArgumentNullException.ThrowIfNull(meters);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(knobs);
        int i = (int)subsystem;
        int q8 = GunneryDamage.ToQ8(damage * table.Laws[i].Factor * knobs.FactorScale(subsystem));
        meters.MeterQ8[i] += q8;
        AiRegionLaw law = table.Ai;
        bool pilot = false, burning = false, allOut = false;
        switch (subsystem)
        {
            case HitSubsystem.Cockpit:
                if (!meters.PilotKilled && law.CockpitKillPoints > 0
                    && meters.MeterQ8[i] >= Threshold(law.CockpitKillPoints, knobs, subsystem))
                {
                    meters.PilotKilled = pilot = true;
                }

                break;

            case HitSubsystem.Engine:
                {
                    int e = Math.Clamp(engine, 0, meters.EngineQ8.Length - 1);
                    meters.EngineQ8[e] += q8;
                    if (!meters.EngineBurning[e] && law.EngineSmokePoints > 0
                        && meters.EngineQ8[e] >= Threshold(law.EngineSmokePoints, knobs, subsystem))
                    {
                        meters.EngineBurning[e] = burning = true;
                    }

                    if (!meters.EngineOut[e] && law.EngineOutPoints > 0
                        && meters.EngineQ8[e] >= Threshold(law.EngineOutPoints, knobs, subsystem))
                    {
                        meters.EngineOut[e] = true;
                        allOut = meters.AllEnginesOut;
                    }
                }

                break;

            case HitSubsystem.Fuel:
                if (!meters.FuelBurning && law.FuelFirePoints > 0
                    && meters.MeterQ8[i] >= Threshold(law.FuelFirePoints, knobs, subsystem))
                {
                    meters.FuelBurning = burning = true;
                }

                break;

            default:
                break;   // controls / wing / guns / fuselage: HP is the authority
        }

        return new AiLocationOutcome(pilot, burning, allOut);
    }

    /// <summary>The burn drain of one step, Q8 HP: <c>initialHP × burn% / 100 × seconds × sources</c>.</summary>
    /// <param name="initialHitPoints">The prototype's <c>+0x09</c>.</param>
    /// <param name="sources">Burning sources.</param>
    /// <param name="seconds">The step, seconds.</param>
    /// <param name="table">The region law.</param>
    public static int BurnQ8(int initialHitPoints, int sources, double seconds, HitRegionTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return GunneryDamage.ToQ8(initialHitPoints * table.Ai.BurnPercentPerSecond / 100.0 * seconds * sources);
    }

    private static int Threshold(double points, GunneryRegionKnobs knobs, HitSubsystem subsystem) =>
        GunneryDamage.ToQ8(points * knobs.ThresholdScale(subsystem));
}
