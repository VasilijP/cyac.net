using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Effects;
using CYAC.Port.Core.Sim.Combat.Player;

namespace CYAC.Port.Core.Sim.Session;

/// <summary>What the presentation may do with a pool object's motion this step (<see cref="PoolMotion.Kind"/>).</summary>
public enum PoolMotionKind
{
    /// <summary>Draw the boundary pose raw: a birth, a discontinuity, a stationary object, or too little history.</summary>
    Raw,

    /// <summary>An every-step mover: ramp position (with trend) and attitude words (last delta) through the step.</summary>
    Ramped,

    /// <summary>A projectile of the spawn table: ramp along its own law (<c>speed × dt &gt;&gt; 8</c>) from birth.</summary>
    Law,

    /// <summary>A COARSE mover (moved this step after an idle one, or the reverse): the render-side pose smoother's business.</summary>
    Coarse,
}

/// <summary>
/// One pool object's motion at the newest step boundary, in the simulation's own units: position in Q8 (world ×
/// 256) and attitude in 2,880-unit BAM words.
/// </summary>
/// <param name="Kind">What the presentation may do with it.</param>
/// <param name="X">Boundary X, Q8.</param>
/// <param name="Y">Boundary Y, Q8.</param>
/// <param name="Z">Boundary Z, Q8.</param>
/// <param name="Heading">Boundary heading word (<c>+0x12</c>).</param>
/// <param name="Elevation">Boundary elevation word (<c>+0x14</c>).</param>
/// <param name="Roll">Boundary roll word (<c>+0x16</c>).</param>
/// <param name="Dx">This step's X increment <c>Δ₀</c>, Q8 (the law's for <see cref="PoolMotionKind.Law"/>).</param>
/// <param name="Dy">Y increment.</param>
/// <param name="Dz">Z increment.</param>
/// <param name="PreviousDx">The previous step's X increment <c>Δ₋₁</c> (0 unless <see cref="PoolMotionKind.Ramped"/>).</param>
/// <param name="PreviousDy">Previous Y increment.</param>
/// <param name="PreviousDz">Previous Z increment.</param>
/// <param name="DHeading">This step's heading-word delta, shorter arc (0 unless ramped).</param>
/// <param name="DElevation">Elevation-word delta.</param>
/// <param name="DRoll">Roll-word delta.</param>
public readonly record struct PoolMotion(
    PoolMotionKind Kind,
    int X,
    int Y,
    int Z,
    short Heading,
    short Elevation,
    short Roll,
    long Dx,
    long Dy,
    long Dz,
    long PreviousDx,
    long PreviousDy,
    long PreviousDz,
    int DHeading,
    int DElevation,
    int DRoll);

/// <summary>
/// THE POOL MOTION LEDGER: every live pool object's boundary pose and exact per-step increments, recorded once per
/// simulation step for the presentation's forward ramp.  Presentation only, read-only by
/// construction.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it reads.</b>  The render list the renderer walks (<c>g_render_object_list_head [0x0096]</c>, sibling links
/// at <c>+0x04</c>, the Active flag bit 0 — <see cref="CombatSceneObjects.Live"/>'s own walk), and per ACTIVE object its
/// class record <c>+0x00</c>, its i32 Q8 position <c>+0x06/+0x0A/+0x0E</c> and its BAM words <c>+0x12/+0x14/+0x16</c>
/// (<see cref="CombatObjectView"/>); the spawn table (<c>[0xB16A]</c>, 30 × <c>0x1B</c>) for the projectiles; the
/// ten deferred-effect records' ages; the smoke slots.  It WRITES nothing: <see cref="Observe"/> runs after
/// <c>MissionSession.Step</c> beside <c>GunneryRounds.Step</c>, is never on a verifying path, and draws no random
/// number — every sim hash, replay and trace is untouched.
/// </para>
/// <para>
/// <b>Why per step.</b>  Recording at the simulation's boundaries (not per host frame) makes the ledger a function of
/// the simulation alone, so a 480 fps × 0.25 render and a 120 fps render see the same ledger at the same step and the
/// presentation stays a pure function of (state, alpha).
/// </para>
/// <para>
/// <b>Discontinuities</b> — the object is drawn raw at that boundary and its history restarts when: it was
/// not live at the previous step (a birth, or its Active bit toggled); its class record changed (a kill's crater
/// <c>image@0x0C3B9</c>, the ejection's <c>eject1 → eject4</c> walk); a projectile slot was re-fired (the spawn
/// record's owner or class changed, or — for an unguided gun class — the object is not where its own integrator
/// <c>image@0x028A5..0x028CC</c> put it: <c>GunneryRounds</c>' ghost test); a deferred effect or a smoke puff was
/// re-lit in the same object (its age went backwards); or the step's increment exceeds
/// <see cref="MaxFeetPerStep"/>, the PHYSICAL plausibility bound that closes the same-class respawn-in-place gap.  No
/// other distance test exists.
/// </para>
/// <para>
/// <b>Cadence</b>: an object is <see cref="PoolMotionKind.Ramped"/> only when it moved on both of the last
/// two steps; one that moves after an idle step (a far bandit on the deadline queue, <c>--ai-sleep-cap</c> −1) is
/// <see cref="PoolMotionKind.Coarse"/> and stays with the render-side pose smoother.
/// </para>
/// </remarks>
public sealed class PoolMotionLedger
{
    /// <summary>
    /// The plausibility bound on one step's displacement, feet per step.  A physical bound, not a tuned
    /// one: the fastest aircraft at Mach 2 covers ≈ 2,200 ft/s ÷ 51.22 steps/s ≈ 43 ft per step, and the fastest
    /// thing in the pool, a gun round, 22,000 Q8 units per step (<c>(1,126,400 × 5) &gt;&gt; 8</c>) ≈ 85.9 ft per
    /// step.  Anything beyond 512 ft in one step did not fly there.
    /// </summary>
    public const double MaxFeetPerStep = 512.0;

    /// <summary><see cref="MaxFeetPerStep"/> in Q8 units, squared (the test is on the squared length).</summary>
    private const double MaxQ8PerStepSquared = MaxFeetPerStep * 256.0 * MaxFeetPerStep * 256.0;

    /// <summary>The render list head, <c>g_render_object_list_head [0x0096]</c>.</summary>
    private const int RenderListHead = 0x0096;

    /// <summary>The Active flag bit.</summary>
    private const ushort ActiveFlag = 0x0001;

    /// <summary>A sanity cap on the list walk (the renderer's).</summary>
    private const int WalkLimit = 512;

    private readonly Dictionary<ushort, Entry> _entries = [];
    private readonly Dictionary<ushort, (ushort Owner, ushort WeaponClass, int SpeedQ8, bool Ghosted)> _shots = [];
    private readonly Dictionary<ushort, int> _effectAges = [];
    private readonly List<ushort> _stale = [];

    /// <summary>Steps observed since the last <see cref="Reset"/>.</summary>
    public long Steps { get; private set; }

    /// <summary>Objects recorded at the newest boundary.</summary>
    public int Count => _entries.Count;

    /// <summary>Discontinuities (births excluded) detected at the newest boundary.</summary>
    public int DiscontinuitiesLastStep { get; private set; }

    /// <summary>Run total of <see cref="DiscontinuitiesLastStep"/>.</summary>
    public long Discontinuities { get; private set; }

    /// <summary>Of those, the plausibility-bound ones (<see cref="MaxFeetPerStep"/>).</summary>
    public long BoundDiscontinuities { get; private set; }

    /// <summary>Forgets everything — a new session.</summary>
    public void Reset()
    {
        _entries.Clear();
        _shots.Clear();
        _effectAges.Clear();
        Steps = 0;
        DiscontinuitiesLastStep = 0;
    }

    /// <summary>Records the boundary a mission step just reached.  Call AFTER <c>MissionSession.Step</c>.</summary>
    /// <param name="mission">The mission whose combat state is read (never written).</param>
    public void Observe(MissionSession mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        Observe(mission.Combat.Registers, mission.Combat.Arena, mission.Combat.StaticData);
    }

    /// <summary>Records the boundary a step just reached from the combat state itself (read-only).</summary>
    /// <param name="registers">The register file.</param>
    /// <param name="arena">The pool arena.</param>
    /// <param name="statics">The class-record surface (weapon classes).</param>
    public void Observe(CombatRegisters registers, PoolArena arena, ICombatStaticData statics)
    {
        ArgumentNullException.ThrowIfNull(registers);
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(statics);
        Steps++;
        DiscontinuitiesLastStep = 0;
        int dt = unchecked((short)registers.Word(MissionSession.SceneFrameDt));
        ReadShots(registers, statics);
        ReadEffectAges(registers);

        ushort player = registers.PlayerObjectRef;
        ushort cursor = registers.Word(RenderListHead);
        for (int visited = 0; cursor != 0 && visited < WalkLimit; visited++)
        {
            if (!arena.Covers(cursor, 0x18))
            {
                break;
            }

            CombatObjectView view = new CombatObjectView(arena, cursor);
            ushort next = arena.Word((ushort)(cursor + 0x04));
            if ((view.Flags & ActiveFlag) != 0 && view.ClassRef != 0 && cursor != player)
            {
                Record(registers, arena, view, dt);
            }

            cursor = next;
        }

        _stale.Clear();
        foreach ((ushort key, Entry entry) in _entries)
        {
            if (entry.SeenAt != Steps)
            {
                _stale.Add(key);
            }
        }

        foreach (ushort key in _stale)
        {
            _entries.Remove(key);
        }
    }

    /// <summary>The object's motion at the newest boundary; false when the ledger did not see it there.</summary>
    /// <param name="objectRef">The pool object.</param>
    /// <param name="motion">Its motion.</param>
    public bool TryGet(ushort objectRef, out PoolMotion motion)
    {
        if (!_entries.TryGetValue(objectRef, out Entry e))
        {
            motion = default;
            return false;
        }

        motion = e.Motion;
        return true;
    }

    private void Record(CombatRegisters registers, PoolArena arena, CombatObjectView view, int dt)
    {
        ushort objectRef = view.Offset;
        CombatPosition position = view.Position;
        short heading = view.Heading;
        short elevation = view.Elevation;
        short roll = unchecked((short)arena.Word((ushort)(objectRef + 0x16)));
        bool isShot = _shots.TryGetValue(objectRef, out (ushort Owner, ushort WeaponClass, int SpeedQ8, bool Ghosted) shot);
        int effectAge = EffectAge(registers, objectRef, view.ClassRef);

        bool known = _entries.TryGetValue(objectRef, out Entry e);
        bool continuous = known && e.SeenAt == Steps - 1;
        long dx = 0, dy = 0, dz = 0;
        bool discontinuity = false;
        if (continuous)
        {
            dx = (long)position.X - e.X;
            dy = (long)position.Y - e.Y;
            dz = (long)position.Z - e.Z;
            bool bound = ((double)dx * dx) + ((double)dy * dy) + ((double)dz * dz) > MaxQ8PerStepSquared;
            discontinuity = e.ClassRef != view.ClassRef
                || e.IsShot != isShot
                || (isShot && (e.ShotOwner != shot.Owner || e.ShotClass != shot.WeaponClass))
                || (isShot && shot.Ghosted && GhostMissed(e, position, shot.SpeedQ8, dt, elevation, heading))
                || (effectAge >= 0 && e.EffectAge >= 0 && effectAge < e.EffectAge)
                || bound;
            if (discontinuity)
            {
                DiscontinuitiesLastStep++;
                Discontinuities++;
                BoundDiscontinuities += bound ? 1 : 0;
            }
        }

        Entry fresh = new Entry
        {
            ClassRef = view.ClassRef,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Heading = heading,
            Elevation = elevation,
            Roll = roll,
            SeenAt = Steps,
            IsShot = isShot,
            ShotOwner = shot.Owner,
            ShotClass = shot.WeaponClass,
            EffectAge = effectAge,
        };

        if (!continuous || discontinuity)
        {
            // A birth or a discontinuity: raw at this boundary, history restarts.  A projectile ramps along its
            // own law from birth.
            fresh.Age = 0;
            fresh.Motion = isShot
                ? LawMotion(position, heading, elevation, roll, shot.SpeedQ8, dt)
                : new PoolMotion(PoolMotionKind.Raw, position.X, position.Y, position.Z, heading, elevation, roll, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            _entries[objectRef] = fresh;
            return;
        }

        fresh.Age = e.Age + 1;
        fresh.Dx = dx;
        fresh.Dy = dy;
        fresh.Dz = dz;
        bool movedNow = dx != 0 || dy != 0 || dz != 0;
        bool movedBefore = e.Dx != 0 || e.Dy != 0 || e.Dz != 0;
        if (isShot)
        {
            fresh.Motion = LawMotion(position, heading, elevation, roll, shot.SpeedQ8, dt);
        }
        else if (movedNow && movedBefore && e.Age >= 1)
        {
            fresh.Motion = new PoolMotion(
                PoolMotionKind.Ramped, position.X, position.Y, position.Z, heading, elevation, roll,
                dx, dy, dz, e.Dx, e.Dy, e.Dz,
                WordArc(heading - e.Heading), WordArc(elevation - e.Elevation), WordArc(roll - e.Roll));
        }
        else
        {
            PoolMotionKind kind = movedNow != movedBefore && e.Age >= 1 ? PoolMotionKind.Coarse : PoolMotionKind.Raw;
            fresh.Motion = new PoolMotion(kind, position.X, position.Y, position.Z, heading, elevation, roll, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        _entries[objectRef] = fresh;
    }

    /// <summary>
    /// A projectile's law increment: <c>AccumulateDistance3d(pos, (speed × dt) &gt;&gt; 8, elevation, heading) − pos</c>
    /// (<c>image@0x028A5..0x028CC</c>, <c>CombatObjectTick.AcquisitionPhase</c>) — what its next step will add while its
    /// words and speed hold.
    /// </summary>
    private static PoolMotion LawMotion(CombatPosition position, short heading, short elevation, short roll, int speedQ8, int dt)
    {
        CombatPosition next = CombatGeometry.AccumulateDistance3d(
            position, GunneryRounds.StepDistance(speedQ8, dt), elevation, heading);
        return new PoolMotion(
            PoolMotionKind.Law, position.X, position.Y, position.Z, heading, elevation, roll,
            (long)next.X - position.X, (long)next.Y - position.Y, (long)next.Z - position.Z, 0, 0, 0, 0, 0, 0);
    }

    /// <summary>
    /// <c>GunneryRounds</c>' ghost test: the shot's own integrator from its previous position must land exactly where it
    /// is; a shot that is anywhere else is a new one fired from the same slot.
    /// </summary>
    private static bool GhostMissed(in Entry e, CombatPosition position, int speedQ8, int dt, short elevation, short heading) =>
        CombatGeometry.AccumulateDistance3d(
            new CombatPosition(e.X, e.Y, e.Z), GunneryRounds.StepDistance(speedQ8, dt), elevation, heading) != position;

    private void ReadShots(CombatRegisters registers, ICombatStaticData statics)
    {
        _shots.Clear();
        for (int i = 0; i < CombatSpawnTable.SlotCount; i++)
        {
            ushort offset = unchecked((ushort)(CombatSpawnTable.TableDgroupOffset + (i * CombatSpawnTable.SlotBytes)));
            SpawnRecordRef record = new SpawnRecordRef(registers, offset);
            if (!record.IsActive || record.PoolObjectRef == 0)
            {
                continue;
            }

            // The ghost is exact only for an unguided class without a boost envelope (GunneryRounds.DetectBursts).
            WeaponClassView weapon = new WeaponClassView(statics, record.WeaponClassRef);
            bool ghosted = (weapon.ClassFlags & WeaponFireScheduler.GuidedBit) == 0 && weapon.BoostFrames == 0;
            _shots[record.PoolObjectRef] = (record.OwnerId, record.WeaponClassRef, record.SpeedQ8, ghosted);
        }
    }

    private void ReadEffectAges(CombatRegisters registers)
    {
        _effectAges.Clear();
        int now = registers.Word(DeferredEffectPool.FrameTimeAccumulator);
        foreach (int record in DeferredEffectPool.Records())
        {
            ushort obj = registers.Word(record);
            if (obj != 0)
            {
                _effectAges[obj] = unchecked((ushort)(now - registers.Word(record + 2)));   // image@0x03C62
            }
        }
    }

    /// <summary>The object's effect or smoke age (frame-time units), or −1 when it is neither.</summary>
    private int EffectAge(CombatRegisters registers, ushort objectRef, ushort classRef)
    {
        if (_effectAges.TryGetValue(objectRef, out int age))
        {
            return age;
        }

        return classRef == SmokePuffTable.SmokeClassRecord && SmokePuffState.Read(registers, objectRef) is { } puff
            ? puff.AgeFrameTime
            : -1;
    }

    /// <summary>A BAM word difference on the shorter arc of the 2,880-unit circle.</summary>
    private static int WordArc(int units)
    {
        int r = ((units % 2880) + 2880) % 2880;
        return r >= 1440 ? r - 2880 : r;
    }

    private struct Entry
    {
        public ushort ClassRef;
        public int X, Y, Z;
        public short Heading, Elevation, Roll;
        public long Dx, Dy, Dz;
        public long SeenAt;
        public int Age;
        public bool IsShot;
        public ushort ShotOwner, ShotClass;
        public int EffectAge;
        public PoolMotion Motion;
    }
}
