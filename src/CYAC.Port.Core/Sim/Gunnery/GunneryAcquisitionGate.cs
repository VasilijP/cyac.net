using CYAC.Port.Core.Model.World;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Player;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the ACQUISITION DECORATOR: in precise mode a GUN-class shot's box acquisition is vetoed,
/// so the original's tracer never scores; the module's bullets do.
/// </summary>
/// <remarks>
/// <para>
/// It wraps the session's world-grid query for the kernel context.  Unarmed (classic, and every session before a
/// module is attached) it is a pure pass-through: same answer, same selection point, nothing else read or written.
/// Armed, a query is vetoed when ALL of: it is the projectile row's (routing mask <c>0x0100</c>,
/// <see cref="CombatObjectTick.AcquisitionRoutingMask"/>, <c>image@0x02942</c> — the AI line-of-sight query at
/// <c>image@0x08339</c> uses <c>0x1000</c> and passes untouched), the shot whose pool object is the query's exclude
/// reference belongs to a GUN class (weapon <c>+0x24</c> bit 4 clear — the guided AIM-7/AIM-9/K-13 stay on the original
/// path), and the grid selected an object.  The vetoed answer is 0 — "nothing" — so the shot flies its lifetime and
/// expires; the ground sentinel <c>0xFFFF</c> passes, which reaches only the resolver's near-miss arm
/// (<c>image@0x0BD88</c>: no die, no damage) and retires the hidden token at the ground.
/// </para>
/// <para>
/// <b>Where the fire-authority bypass lives.</b>  <c>engagement_fire_authority_compute @image@0x02A70</c>'s score is
/// rolled into the record's <c>+0x1A</c> bit 1 at <c>image@0x02A40</c> and READ at exactly two places: the tracking
/// phase (<c>image@0x027A5</c>, which only decides whether the shot keeps its target) and the acquisition phase
/// (<c>image@0x029CF</c>), which passes it as <c>firingThisFrame</c> into <c>EngagementFireResolver.Resolve</c>.  The
/// resolver has ONE caller (<c>image@0x02A14</c>, <c>CombatObjectTick.Fire</c>), reached only after a non-zero grid
/// answer — so the bypass IS this veto: for a gun shot the bit is still computed (its <c>Sim.Fire</c> draws keep the
/// kernel's RNG order) and still steers the tracking phase, but nothing that deals damage ever reads it, and the
/// module's bullets damage by geometry alone.
/// </para>
/// </remarks>
/// <param name="inner">The session's real query.</param>
/// <param name="registers">The register file (the spawn table).</param>
/// <param name="staticData">The weapon class records.</param>
public sealed class GunneryAcquisitionGate(
    ITargetAcquisition inner, CombatRegisters registers, ICombatStaticData staticData) : ITargetAcquisition
{
    private readonly ITargetAcquisition _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly CombatRegisters _registers = registers ?? throw new ArgumentNullException(nameof(registers));
    private readonly ICombatStaticData _statics = staticData ?? throw new ArgumentNullException(nameof(staticData));

    /// <summary>Whether the veto is in force (a precise module is attached).</summary>
    public bool Armed { get; set; }

    /// <summary>Gun-class selections answered 0.</summary>
    public long Vetoed { get; private set; }

    /// <summary>Gun-class ground sentinels let through.</summary>
    public long SentinelsPassed { get; private set; }

    /// <inheritdoc/>
    public ushort Query(in GridQueryRequest request, out CombatPosition selectionPoint)
    {
        ushort answer = _inner.Query(in request, out selectionPoint);
        if (!Armed || answer == 0 || request.RoutingMask != CombatObjectTick.AcquisitionRoutingMask
            || !IsGunShot(request.ExcludeRef))
        {
            return answer;
        }

        if (answer == 0xFFFF)
        {
            SentinelsPassed++;
            return answer;
        }

        Vetoed++;
        return 0;
    }

    /// <summary>Whether the pool object <paramref name="shotRef"/> is a live spawn slot's shot of a gun class.</summary>
    /// <param name="shotRef">The pool object.</param>
    public bool IsGunShot(ushort shotRef)
    {
        for (int i = 0; i < CombatSpawn.SlotCount; i++)
        {
            SpawnRecordRef record = new SpawnRecordRef(
                _registers, unchecked((ushort)(CombatSpawnTable.TableDgroupOffset + (i * CombatSpawn.SlotBytes))));
            if (record.IsActive && record.PoolObjectRef == shotRef)
            {
                return IsGunClass(_statics, record.WeaponClassRef);
            }
        }

        return false;
    }

    /// <summary>Whether a weapon class is a GUN (not guided: <c>+0x24</c> bit 4 clear, no boost envelope).</summary>
    /// <param name="statics">The class records.</param>
    /// <param name="weaponClassRef">The class.</param>
    public static bool IsGunClass(ICombatStaticData statics, ushort weaponClassRef)
    {
        ArgumentNullException.ThrowIfNull(statics);
        WeaponClassView weapon = new WeaponClassView(statics, weaponClassRef);
        return (weapon.ClassFlags & WeaponFireScheduler.GuidedBit) == 0 && weapon.BoostFrames == 0;
    }
}
