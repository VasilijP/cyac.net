using CYAC.Port.Core.Model.World;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// The SLOT-GHOST burst detector — which spawn-table slots received a NEW shot this frame.  Moved here from
/// <c>GunneryRounds.DetectBursts</c> so the classic grey-round trail and the precise gunnery module read the
/// kernel's burst tokens through ONE implementation.
/// </summary>
/// <remarks>
/// <para>
/// The projectile row (CS0 → CS1, <c>image@0x00CC9</c>) ticks live shots BEFORE the fire stage (CS3 → CS4,
/// <c>image@0x00D98</c>) spawns new ones, so on the frame a shot is spawned its pool object still sits at the muzzle.
/// Each spawn-table slot is shadowed by a "ghost" that the same integrator advances once per frame
/// (<c>image@0x028A5..0x028CC</c>); a slot whose pool object is not where the ghost says — or that went idle → active,
/// or changed owner or class — has a NEW shot in it.  The ghost is exact for every gun class because their envelope is
/// off (<c>+0x1E = 0</c>).
/// </para>
/// <para>Read-only over the register file and the arena.</para>
/// </remarks>
public sealed class BurstTokenDetector
{
    private readonly SlotShadow[] _slots = new SlotShadow[CombatSpawn.SlotCount];
    private readonly List<BurstToken> _fresh = [];

    /// <summary>One new shot: the spawn record, its pool object and where it sat when first seen.</summary>
    /// <param name="Record">The spawn record (live for this frame only — its slot may be reused later).</param>
    /// <param name="Owner">The record's <c>+0x06</c> owner id.</param>
    /// <param name="WeaponClassRef">The record's weapon class.</param>
    /// <param name="ShotRef">The shot's pool object.</param>
    /// <param name="Position">The shot's position (the muzzle) on this frame.</param>
    /// <param name="Heading">The shot's heading word.</param>
    /// <param name="Elevation">The shot's elevation word.</param>
    /// <param name="SpeedQ8">The record's Q8 speed.</param>
    public readonly record struct BurstToken(
        SpawnRecordRef Record,
        ushort Owner,
        ushort WeaponClassRef,
        ushort ShotRef,
        CombatPosition Position,
        short Heading,
        short Elevation,
        int SpeedQ8);

    /// <summary>What a spawn slot looked like last frame.</summary>
    private struct SlotShadow
    {
        public bool Active;
        public ushort Owner;
        public ushort WeaponClassRef;
        public ushort PoolObject;
        public CombatPosition Ghost;
    }

    /// <summary>Forgets every slot (a reopened session, a switched-off trail).</summary>
    public void Reset() => Array.Clear(_slots);

    /// <summary>
    /// Walks the 30 spawn slots in table order and returns the ones that hold a NEW shot this frame.  The returned list
    /// is reused by the next call.
    /// </summary>
    /// <param name="registers">The combat register file.</param>
    /// <param name="arena">The pool.</param>
    public IReadOnlyList<BurstToken> Detect(CombatRegisters registers, PoolArena arena)
    {
        ArgumentNullException.ThrowIfNull(registers);
        ArgumentNullException.ThrowIfNull(arena);
        _fresh.Clear();
        int dt = unchecked((short)registers.Word(MissionSession.SceneFrameDt));
        for (int i = 0; i < CombatSpawn.SlotCount; i++)
        {
            ushort offset = unchecked((ushort)(CombatSpawnTable.TableDgroupOffset + (i * CombatSpawn.SlotBytes)));
            SpawnRecordRef record = new SpawnRecordRef(registers, offset);
            ref SlotShadow shadow = ref _slots[i];

            if (!record.IsActive || !arena.Covers(record.PoolObjectRef, 0x18))
            {
                shadow.Active = false;
                continue;
            }

            CombatObjectView shot = new CombatObjectView(arena, record.PoolObjectRef);
            CombatPosition position = shot.Position;

            bool fresh;
            if (!shadow.Active
                || shadow.Owner != record.OwnerId
                || shadow.WeaponClassRef != record.WeaponClassRef
                || shadow.PoolObject != record.PoolObjectRef)
            {
                fresh = true;
            }
            else
            {
                // The ghost flies the same integrator the projectile row ran this frame
                // (image@0x028A5..0x028CC): a live shot lands exactly on it, a new one does not.
                CombatPosition expected = CombatGeometry.AccumulateDistance3d(
                    shadow.Ghost, GunneryRounds.StepDistance(record.SpeedQ8, dt), shot.Elevation, shot.Heading);
                fresh = expected != position;
            }

            shadow.Active = true;
            shadow.Owner = record.OwnerId;
            shadow.WeaponClassRef = record.WeaponClassRef;
            shadow.PoolObject = record.PoolObjectRef;
            shadow.Ghost = position;

            if (fresh)
            {
                _fresh.Add(new BurstToken(
                    record, record.OwnerId, record.WeaponClassRef, record.PoolObjectRef, position,
                    shot.Heading, shot.Elevation, record.SpeedQ8));
            }
        }

        return _fresh;
    }
}
