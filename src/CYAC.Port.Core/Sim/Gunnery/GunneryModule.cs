using System.Security.Cryptography;
using CYAC.Port.Core.Model.World;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Effects;
using CYAC.Port.Core.Sim.Combat.Lifecycle;
using CYAC.Port.Core.Sim.Combat.Player;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — a self-contained gunnery module of fully independent bullets.  It owns everything a fired GUN round does: fire control at the
/// real cadence from the real magazines, birth with scatter, ballistic flight, the crossing of the shipped model,
/// deterministic carried damage, and the hand-off of kills and reactions to the combat kernel.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where it runs.</b>  <see cref="MissionSession.Step"/> calls <see cref="Step"/> once per step, right after the
/// combat frame (<c>CombatKernel.StepFrame</c>) — a fixed point, so a det recording replays it without recording it.
/// It exists only in <see cref="GunneryMode.Precise"/>; in classic nothing of it is constructed.
/// </para>
/// <para>
/// <b>The boundary with the kernel.</b>  The kernel keeps the decision to fire (the player's trigger word, the
/// AI's acquisition state machine), the spawn record as the burst TOKEN, the engagement VM, kill finalisation and
/// missiles.  In precise mode: the token's box acquisition is vetoed (<see cref="GunneryAcquisitionGate"/>); the
/// kernel's <c>bullet</c> pool object is a bookkeeping token the renderer skips; the slot's ammunition word is
/// overwritten every step from the real magazines, so every reader (HUD, debrief, the kernel's own "no ammo" gate)
/// sees real rounds; damage, smoke, kills and the two reactions come from here.
/// </para>
/// </remarks>
public sealed class GunneryModule
{
    /// <summary>The largest number of live bullets kept; the oldest go first.</summary>
    public const int MaxLiveBullets = 8192;

    /// <summary>How many hit records are kept for the census and the location table.</summary>
    public const int MaxHitRecords = 4096;

    /// <summary>A spark's life, frame-time ticks (the deferred-effect flash's <c>0x100</c>).</summary>
    public const int SparkTicks = GunneryRounds.TicksPerMasterFrame;

    /// <summary>
    /// The kernel's <c>bullet</c> class record <c>[0x4FC0]</c> (<c>image@0x40D20</c>, <c>ClassRegistry.Bullet</c>) — the
    /// projectile class of every gun weapon class (<c>data/exe/weapons.json</c> <c>projectileClassPointer</c>).  In precise
    /// mode its pool objects are bookkeeping tokens the renderer skips.
    /// </summary>
    public const ushort BulletClassRecord = 0x4FC0;

    /// <summary>The player's trigger word <c>g_weapon_fire_event_active [0x32ED]</c>.</summary>
    public const int TriggerWord = 0x32ED;

    /// <summary>The engagement block byte of an AI's per-slot SHOT count: <c>[0xED66 + slot]</c> in the node scratch.</summary>
    public const int AiSlotAmmoBlockOffset = EnemyTargetAcquisition.SlotAmmoTable - CombatRegisters.ScratchDgroupOffset;

    /// <summary>The engagement block's acquisition target <c>[0xED6F]</c> (<c>EngagementStateCodec</c>
    /// <c>+0x1B</c>).</summary>
    public const int AcquisitionTargetBlockOffset = 0xED6F - CombatRegisters.ScratchDgroupOffset;

    /// <summary>The engagement block's flags byte <c>[0xED59]</c>; bits 0–1 index the spray gain table.</summary>
    public const int SlotFlagsBlockOffset = 0xED59 - CombatRegisters.ScratchDgroupOffset;

    /// <summary>The engagement block's type-slot index <c>[0xED64]</c>.</summary>
    public const int TypeSlotBlockOffset = 0xED64 - CombatRegisters.ScratchDgroupOffset;

    /// <summary>The engagement block's burst counter <c>[0xED6A]</c> (seeded from the class's
    /// <c>+0x0B</c>).</summary>
    public const int BurstLeftBlockOffset = 0xED6A - CombatRegisters.ScratchDgroupOffset;

    /// <summary>The constant DGROUP spray PHASE table <c>[0x0F77]</c>, signed bytes indexed by the burst
    /// counter.</summary>
    public const int SprayPhaseTable = 0x0F77;

    /// <summary>The constant DGROUP spray GAIN table <c>[0x0F7C]</c>, signed bytes indexed by the block's flags &amp;
    /// 3.</summary>
    public const int SprayGainTable = 0x0F7C;

    /// <summary>
    /// The lead law's convergence test: a solution whose predicted residual miss is above this (feet) is no solution,
    /// and the round goes along the kernel's aim.  Two corrections leave a residual of a few feet at most on any
    /// geometry the kernel fires at (mean residual well under a foot); 50 ft is "the solver did not
    /// converge".
    /// </summary>
    public const double LeadConvergenceFeet = 50.0;

    /// <summary>
    /// The lead law's sanity bound: a solution more than this many degrees off the kernel's own aim is not used (a
    /// stale target, a target behind a turret's arc).  The kernel fires only near its own line of sight, so a lead
    /// this far off it is not a lead.
    /// </summary>
    public const double LeadMaxDeviationDegrees = 20.0;

    private readonly GunneryWorld _world;
    private readonly string? _playerKey;
    private readonly IGunneryKillSink _sink;
    private readonly GunneryRandom _random;
    private readonly BurstTokenDetector _detector = new();
    private readonly List<GunneryCandidates.Candidate> _candidates = [];
    private readonly Dictionary<ushort, Vec3D> _lastPositions = [];
    private readonly Dictionary<ushort, Vec3D> _nowPositions = [];
    private readonly Dictionary<ushort, double> _groundDown = [];   // The step's world-space ground shift per scaled object
    private readonly List<BatteryEntry> _batteries = [];
    private readonly List<Bullet> _bullets = [];
    private readonly List<Spark> _sparks = [];
    private readonly List<Birth> _births = [];
    private readonly List<GunneryHitRecord> _hits = [];
    private readonly Dictionary<ushort, int> _carry = [];
    private readonly Dictionary<ushort, long> _soundStamp = [];
    private readonly Dictionary<ushort, long> _advisoryStamp = [];
    private readonly HashSet<ushort> _seenOwners = [];
    private readonly Dictionary<ushort, (ushort Block, ushort Prototype)> _aiInstalledAs = [];
    private int _nextBulletId;
    private byte _sparkSequence;
    private bool _attachedAtStart = true;
    private bool _structuralFailed;
    private int _playerRealFired;
    private int _playerRealHits;
    private ushort _baseFired;
    private ushort _baseHits;

    // Hit location → subsystems.
    private readonly PlayerSubsystemMeters _playerMeters = new();
    private readonly Dictionary<ushort, AiVictimMeters> _aiMeters = [];
    private readonly List<HitStage> _crossed = [];
    private readonly GunneryCombatRandom _armRandom;

    /// <summary>Builds a module.</summary>
    /// <param name="world">The gun table, prototype names and hit meshes.</param>
    /// <param name="playerAircraftKey">The player's aircraft key (<c>p51</c> …), the table alias for the player.</param>
    /// <param name="masterSeed">The session seed the <c>Gunnery</c> stream is derived from.</param>
    /// <param name="sink">The kernel-side consequences.</param>
    public GunneryModule(GunneryWorld world, string? playerAircraftKey, ulong masterSeed, IGunneryKillSink sink)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _playerKey = playerAircraftKey;
        _random = new GunneryRandom(masterSeed);
        _armRandom = new GunneryCombatRandom(_random);
    }

    /// <summary>The three calibration knobs (set by the session; quantized).</summary>
    public GunneryKnobs Knobs { get; set; } = GunneryKnobs.Default;

    /// <summary>
    /// What the hit model counts as a surface: by default the propeller discs are air
    /// (<see cref="Model.World.PropellerDiscs"/>); <see cref="HitModelLaw.PropellersAsSurfaces"/> is the law of the
    /// earliest precise logs.  Set by the session before the first step.
    /// </summary>
    public HitModelLaw HitModel { get; set; } = HitModelLaws.Current;

    /// <summary>The AI ammunition factor's default, ‰: every AI battery starts with 3 × its real belts.</summary>
    public const int DefaultAiAmmoFactorPermille = 3000;

    /// <summary>
    /// The AI ammunition factor, ‰ (<c>--ai-ammo-factor</c>; more ammunition so the AI does not squander its
    /// belts too quickly): every AI battery's real per-gun magazines are
    /// multiplied by it at installation, ALWAYS from the full real belt (the kernel's own shot count never shortens
    /// it).  <see langword="null"/> = the law the earliest precise logs replay with: factor 1, and a battery
    /// installed after a mid-sortie switch capped at the kernel's remaining shots × N.  A change mid-sortie
    /// (<see cref="SetAiAmmoFactor"/>) rescales every AI magazine's remaining rounds by new/old.  The player's
    /// magazines are never scaled.
    /// </summary>
    public int? AiAmmoFactorPermille { get; private set; } = DefaultAiAmmoFactorPermille;

    /// <summary>Census: AI batteries installed afresh because their pool object now carries another
    /// aircraft.</summary>
    public long AiBatteriesReinstalled { get; private set; }

    /// <summary>
    /// Sets the AI ammunition factor; with a module already flying, every AI magazine's remaining rounds are rescaled
    /// by new/old (rounded per gun), batteries installed later start from the full real belt × the new factor.
    /// </summary>
    /// <param name="permille">The factor, ‰ (clamped ≥ 0), or null for the earliest law (only a replay of an old log asks for it, before the first step).</param>
    public void SetAiAmmoFactor(int? permille)
    {
        int? next = permille is int p ? Math.Max(0, p) : null;
        int old = AiAmmoFactorPermille ?? 1000;
        AiAmmoFactorPermille = next;
        int now = next ?? 1000;
        if (old == now || old <= 0)
        {
            return;
        }

        foreach (BatteryEntry entry in _batteries)
        {
            if (!entry.IsPlayer && !entry.Synthetic)
            {
                entry.Battery.RescaleRemaining(now / (double)old);
            }
        }
    }

    /// <summary>The neutral toughness, ‰: no factor (the law of a log without the
    /// field).</summary>
    public const int NeutralToughnessPermille = 1000;

    /// <summary>
    /// The <c>prop-toughness</c> knob's DEFAULT, ‰: <b>0.5</b> — bullet damage dealt TO a WW2 prop-era prototype is
    /// halved, i.e. twice the health.  The host applies it (option and row); the module and the session start NEUTRAL
    /// (<see cref="NeutralToughnessPermille"/>), so a session nobody configured flies without toughness.
    /// </summary>
    public const int DefaultPropToughnessPermille = 500;

    /// <summary>
    /// The <c>prop-toughness</c> knob, ‰ (set by the session): the factor on every bullet's damage dealt to a
    /// prototype the gun table marks <c>"era": "ww2-prop"</c> (<see cref="GunneryTable.Toughness"/>), AI and player
    /// victims alike.  At 1000 every factor is exactly 1.0 and the damage law is byte-identical to the untoughened one.
    /// </summary>
    public int PropToughnessPermille { get; set; } = NeutralToughnessPermille;

    /// <summary>
    /// The toughness factor of a victim at the current knob; 1.0 for an unknown one.  An AI victim is named by its
    /// engagement prototype; the PLAYER by the aircraft key it flies (<c>p51</c> → the P-51D row): the player's
    /// engagement block carries no engagement prototype (its <c>+0x00</c> word is the player's own record, e.g.
    /// 0xEF22 in mission 4), so the prototype map cannot name it.
    /// </summary>
    /// <param name="prototype">The victim's engagement-block <c>+0x00</c> word.</param>
    /// <param name="isPlayer">Whether the victim is the player.</param>
    public double ToughnessOf(ushort prototype, bool isPlayer) =>
        _world.Table.Toughness(
            isPlayer ? _playerKey : _world.PrototypeNames.GetValueOrDefault(prototype), PropToughnessPermille);

    /// <summary>The hit-region knobs (factor and threshold scales per subsystem; set by the session).</summary>
    public GunneryRegionKnobs RegionKnobs { get; set; } = GunneryRegionKnobs.Default;

    /// <summary>
    /// The <c>model-scale</c> knob, ‰ (<see cref="Model.World.ModelScale"/>; set by the session): a candidate whose
    /// class is in <see cref="ModelScaleClasses"/> is hit-tested at its hit model's scale × this factor about its
    /// class's ground-contact point <c>(0, −[class+0x2C], 0)</c>, <see cref="PivotPose"/>, and a shooter whose class
    /// is in the set fires from its muzzle offset × this factor about the same pivot — the same scale and pivot the
    /// renderer draws it at.  1000 = the shipped size, the computation unchanged.  Under
    /// <see cref="ModelScaleLaw"/> = <see cref="Model.World.ModelScaleLaw.GroundFade"/> the model scales about its own
    /// origin plus the world-space ground shift <see cref="GroundDownOf"/>.
    /// </summary>
    public int ModelScalePermille { get; set; } = Model.World.ModelScale.DefaultPermille;

    /// <summary>
    /// Where a scaled model pivots (set by the session from the log header; a new session's is
    /// <see cref="Model.World.ModelScaleLaw.GroundFade"/>).  Irrelevant at the default scale.
    /// </summary>
    public Model.World.ModelScaleLaw ModelScaleLaw { get; set; } = Model.World.ModelScaleLaw.GroundFade;

    /// <summary>
    /// The world-space vertical shift (world units, positive = down) the object's scaled model takes THIS step
    /// (<see cref="Model.World.ModelScale.GroundShift"/> from its pool Y): the hit pose and its muzzles both read it,
    /// and the renderer computes the same function of the same pool Y.  0 unless the law is ground-fade and the class
    /// is scaled.
    /// </summary>
    /// <param name="objectRef">The pool object.</param>
    public double GroundDownOf(ushort objectRef) => _groundDown.TryGetValue(objectRef, out double down) ? down : 0.0;

    /// <summary>The classes <see cref="ModelScalePermille"/> applies to (null = none: every class at its shipped
    /// size).</summary>
    public Model.World.ModelScaleClasses? ModelScaleClasses { get; set; }

    /// <summary>The <c>model-scale</c> factor a class record is posed at: exactly 1 unless the class is
    /// scaled.</summary>
    /// <param name="classRef">The class record's DGROUP offset.</param>
    public double ModelScaleOf(ushort classRef) =>
        ModelScalePermille != Model.World.ModelScale.DefaultPermille && ModelScaleClasses is { } classes && classes.Contains(classRef)
            ? Model.World.ModelScale.Factor(ModelScalePermille)
            : 1.0;

    /// <summary>The internal hit regions and their law.</summary>
    public HitRegionTable Regions => _world.Regions;

    /// <summary>The player's per-subsystem meters.</summary>
    public PlayerSubsystemMeters PlayerMeters => _playerMeters;

    /// <summary>Every AI victim's located damage, by pool object.</summary>
    public IReadOnlyDictionary<ushort, AiVictimMeters> AiMeters => _aiMeters;

    // The AI σ table is a knob, GunneryKnobs.AiAimSigmaMilliMrad (1/1000 mrad, recorded in the session header, live
    // rows per level).  The player's σ is 0: the player's aim error is the player's own.

    /// <summary>
    /// The AI-aim law (<see cref="AiAimLaw"/>): under <see cref="AiAimLaw.Scaled"/> the AI's σ is multiplied by
    /// <see cref="AiAimFactor"/> = <c>f^k</c> (the gun's own σ never is).  A Core session starts
    /// <see cref="AiAimLaw.Unscaled"/> (the law of a log without the field); the host opens a live sortie under
    /// <see cref="AiAimLaws.Current"/> = <see cref="AiAimLaw.Lead"/>: σ scaled as before AND the rounds born along
    /// the module's ballistic lead toward the engagement's target, <see cref="LeadAim"/>.
    /// </summary>
    public AiAimLaw AiAim { get; set; } = AiAimLaw.Unscaled;

    /// <summary>The AI-aim law's exponent k, ‰ (<c>ai-aim-scale-exponent</c>; default 1000 = 1.0).</summary>
    public int AiAimScaleExponentPermille { get; set; } = AiAimLaws.DefaultExponentPermille;

    /// <summary>The factor on the AI's σ this step: 1 unless scaled and off the shipped size.</summary>
    public double AiAimFactor => AiAimLaws.Factor(AiAim, ModelScalePermille, AiAimScaleExponentPermille);

    /// <summary>
    /// A HEADLESS CALIBRATION INSTRUMENT that bears rounds of its own each step (the census gunner,
    /// <see cref="IGunneryInstrument"/>).  Null on every live and every recorded sortie; the host sets it only for
    /// the <c>--gunner</c> census, which refuses to record (its rounds are not inputs, so a log could not replay
    /// them).
    /// </summary>
    public IGunneryInstrument? Instrument { get; set; }

    /// <summary>
    /// A census door: told every bullet's flight segment each step and its end (expired, ground, or the victim it
    /// struck).  Read-only by contract; null on every live and recorded sortie.
    /// </summary>
    public IGunneryBulletObserver? BulletObserver { get; set; }

    /// <summary>The module's world (gun table, prototype names, hit meshes), for the census instruments.</summary>
    public GunneryWorld World => _world;

    private readonly List<InstrumentRound> _instrumentRounds = [];

    /// <summary>Whether a round striking the ground plane lights a (smaller) flash.</summary>
    public bool GroundHits { get; init; } = true;

    /// <summary>The live bullets, in birth order.</summary>
    public IReadOnlyList<Bullet> Bullets => _bullets;

    /// <summary>The sparks still burning.</summary>
    public IReadOnlyList<Spark> Sparks => _sparks;

    /// <summary>The last <see cref="MaxHitRecords"/> hits (polygon + model point, for the census and the location table).</summary>
    public IReadOnlyList<GunneryHitRecord> HitRecords => _hits;

    /// <summary>The running census.</summary>
    public PreciseGunneryCensus Census { get; } = new();

    /// <summary>The batteries the module knows, in creation order.</summary>
    public IReadOnlyList<BatteryEntry> Batteries => _batteries;

    /// <summary>The Gunnery stream (tests).</summary>
    public GunneryRandom Random => _random;

    /// <summary>
    /// Called by the session when the module is installed.  At step 0 every battery starts with its real full
    /// magazines; installed MID-sortie (a live switch from classic), every magazine is capped at what the game still
    /// had, so switching back and forth never refills a gun.
    /// </summary>
    /// <param name="mission">The session.</param>
    public void Attach(MissionSession mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        _attachedAtStart = mission.Frames == 0;
        CombatRegisters registers = mission.Combat.Registers;
        _baseFired = registers.Word(PlayerCombatOffsets.GunRoundsFired);
        _baseHits = registers.Word(EngagementFireResolver.GunRoundsDgroupOffset);
        EnsurePlayerBatteries(mission);
        Mirror(mission);
    }

    /// <summary>Advances the module by one step.  Call right after the combat frame.</summary>
    /// <param name="mission">The session.</param>
    public void Step(MissionSession mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        CombatRegisters registers = mission.Combat.Registers;
        PoolArena arena = mission.Combat.Arena;
        ICombatStaticData statics = mission.Combat.StaticData;
        int dt = Math.Max(1, (int)unchecked((short)registers.Word(MissionSession.SceneFrameDt)));
        long now = GunneryRounds.FrameTime(registers);
        double prev = now - dt;

        GunneryCandidates.Read(registers, arena, _candidates);
        _nowPositions.Clear();
        _groundDown.Clear();
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            _nowPositions[c.ObjectRef] = Feet(c.Position);

            // Once per object per step, from the step's own pool Y (what is drawn is what is hit).
            double scale = ModelScaleOf(c.ClassRef);
            if (scale != 1.0 && ModelScaleLaw == Model.World.ModelScaleLaw.GroundFade)
            {
                _groundDown[c.ObjectRef] = Model.World.ModelScale.GroundShift(
                    scale, statics.Word(c.ClassRef + Model.World.ModelScale.GroundClearanceOffset), c.Position.Y);
            }
        }

        EnsurePlayerBatteries(mission);
        EnsureAiBatteries(registers, arena, statics);

        foreach (BurstTokenDetector.BurstToken token in _detector.Detect(registers, arena))
        {
            Census.TokensSeen++;
            HandleToken(registers, arena, statics, token, now);
        }

        bool triggerHeld = registers.Byte(TriggerWord) != 0;
        bool unlimited = registers.Byte(PlayerCombatOffsets.CheatUnlimitedAmmo) != 0;
        foreach (BatteryEntry entry in _batteries)
        {
            bool ownerLive = arena.Covers(entry.Owner, 0x18)
                             && (new CombatObjectView(arena, entry.Owner).Flags & CombatSceneObjects.ActiveFlag) != 0;
            if (!ownerLive || (entry.IsPlayer && !triggerHeld))
            {
                entry.Battery.Release(prev);
            }

            if (!entry.Battery.Firing)
            {
                continue;
            }

            _births.Clear();
            entry.Battery.Fire(prev, now, entry.IsPlayer && unlimited, _births);
            foreach (Birth birth in _births)
            {
                BearBullet(registers, arena, statics, entry, birth, prev, dt);
            }

            if (!entry.IsPlayer && !entry.Synthetic)
            {
                Census.AiRoundsFired += _births.Count;
            }
        }

        // The census instrument's own rounds (never on a live or recorded sortie: Instrument is null there).
        if (Instrument is { } instrument)
        {
            _instrumentRounds.Clear();
            instrument.Bear(mission, this, prev, now, _instrumentRounds);
            foreach (InstrumentRound round in _instrumentRounds)
            {
                BearInstrumentRound(statics, round);
            }
        }

        while (_bullets.Count > MaxLiveBullets)
        {
            _bullets.RemoveAt(0);
            Census.RoundsDropped++;
        }

        FlyBullets(mission, registers, arena, statics, now, prev, dt);
        BurnTick(registers, arena, statics, dt);

        // The collision law, after the bullets (they crossed the poses of this step's start), before the mirror.
        if (Collision == CollisionLaw.Mesh)
        {
            Collide(registers, arena, statics, now);
            RememberPoses(arena, statics);
        }

        Mirror(mission);

        // The positions this step ended at are the next step's start.
        _lastPositions.Clear();
        foreach ((ushort obj, Vec3D at) in _nowPositions)
        {
            _lastPositions[obj] = at;
        }

        foreach (BatteryEntry entry in _batteries)
        {
            if (!_lastPositions.ContainsKey(entry.Owner) && arena.Covers(entry.Owner, 0x18))
            {
                _lastPositions[entry.Owner] = Feet(new CombatObjectView(arena, entry.Owner).Position);
            }
        }

        for (int i = _sparks.Count - 1; i >= 0; i--)
        {
            if (now - _sparks[i].BornTick >= SparkTicks)
            {
                _sparks.RemoveAt(i);
            }
        }

        Census.Flying = _bullets.Count;
    }

    /// <summary>
    /// Applies ONE hit whose crossing is already known (a model-space point on <paramref name="victimRef"/>), through
    /// exactly the path a flying bullet's crossing takes (<c>ApplyHit</c>: classification, damage, carry, the
    /// location law, the kernel hand-offs).  The census tools' and the tests' door: the simulation itself reaches
    /// <c>ApplyHit</c> only from the bullets' flight.  Call between steps.
    /// </summary>
    /// <param name="mission">The session.</param>
    /// <param name="shooterRef">The shooter's pool object.</param>
    /// <param name="weaponClassRef">The weapon class the bullet was fired as.</param>
    /// <param name="victimRef">The struck object (must be a live candidate).</param>
    /// <param name="modelPoint">Where on it, in its model space.</param>
    /// <returns>False when the victim is not a live candidate.</returns>
    public bool Strike(MissionSession mission, ushort shooterRef, ushort weaponClassRef, ushort victimRef, Vec3D modelPoint) =>
        Strike(mission, shooterRef, weaponClassRef, victimRef, modelPoint, null);

    /// <summary>
    /// <see cref="Strike(MissionSession, ushort, ushort, ushort, Vec3D)"/> with a PATH inside: the round entered at
    /// <paramref name="modelPoint"/> and left (or stopped) at <paramref name="exitModelPoint"/>, model space; under
    /// the critical-path law the most critical region along it is damaged.  Null = no path (the entry alone, a
    /// surface hit).
    /// </summary>
    /// <param name="mission">The session.</param>
    /// <param name="shooterRef">The shooter's pool object.</param>
    /// <param name="weaponClassRef">The weapon class the bullet was fired as.</param>
    /// <param name="victimRef">The struck object (must be a live candidate).</param>
    /// <param name="modelPoint">The entry, in its model space.</param>
    /// <param name="exitModelPoint">The path's far end, model space, or null.</param>
    /// <returns>False when the victim is not a live candidate.</returns>
    public bool Strike(MissionSession mission, ushort shooterRef, ushort weaponClassRef, ushort victimRef, Vec3D modelPoint, Vec3D? exitModelPoint)
    {
        ArgumentNullException.ThrowIfNull(mission);
        CombatRegisters registers = mission.Combat.Registers;
        PoolArena arena = mission.Combat.Arena;
        GunneryCandidates.Read(registers, arena, _candidates);
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            if (c.ObjectRef != victimRef)
            {
                continue;
            }

            Bullet b = new Bullet { Id = ++_nextBulletId, Owner = shooterRef, WeaponClassRef = weaponClassRef, RollsPerBurst = 1.0 };
            MeshCrossing crossing = new MeshCrossing(0.0, -1, 0, modelPoint, Feet(c.Position), 0.0);
            double scale = _world.HitMesh(c.ClassRef, HitModel)?.WorldScale ?? 1.0;
            double modelScale = ModelScaleOf(c.ClassRef);
            if (modelScale != 1.0)
            {
                scale *= modelScale;   // The path length in world units at the posed size
            }

            InsidePath path = exitModelPoint is { } exit
                ? new InsidePath(modelPoint, exit, 0.0, 1.0, Exited: true, Grazed: false, (exit - modelPoint).Length * scale)
                : new InsidePath(modelPoint, modelPoint, 0.0, 0.0, Exited: false, Grazed: true, 0.0);
            ApplyHit(mission, registers, arena, mission.Combat.StaticData, b, c, crossing, path, GunneryRounds.FrameTime(registers));
            return true;
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------------- collision

    /// <summary>
    /// A step's displacement above this (world units) is a TELEPORT (a recycled pool slot, a respawn, a test placing
    /// an object), never a flight: the object is not swept that step.  ~3 × the fastest aircraft's step (Mach 2.2 at
    /// 2,400 ft/s × 1/12 s ≈ 200 ft).
    /// </summary>
    public const double MaxSweepFeet = 600.0;

    private readonly Dictionary<ushort, CollisionMemo> _lastPoses = [];
    private readonly Dictionary<ushort, (ushort Block, ushort Prototype, long Tick)> _firstSeen = [];   // census only (never folded)
    private readonly SortedSet<uint> _placedOverlapping = [];   // pairs (lo << 16 | hi) placed interpenetrating: exempt until apart
    private readonly List<CollisionParty> _parties = [];

    private readonly record struct CollisionMemo(BodyPose Pose, ushort ClassRef, ushort Block, ushort Prototype);

    private sealed class CollisionParty
    {
        public GunneryCandidates.Candidate C;
        public MeshHitModel Model = null!;
        public string Basename = string.Empty;
        public double Scale;
        public BodyPose Now;
        public BodyPose? Prev;
        public bool Aircraft;
        public bool Dies;
    }

    /// <summary>
    /// The collision law (set by the session from the log header; <see cref="CollisionLaw.Original"/> for every log
    /// without a <c>collision</c> field, and for a module nobody configured).  Under <see cref="CollisionLaw.Mesh"/>
    /// the module tests every live aircraft pair on its hit model each step and both parties die, and the session
    /// gates the original's asymmetric proximity kill off (<c>EngagementNodeContext.ProximityKillSuppressed</c>).
    /// </summary>
    public CollisionLaw Collision { get; set; } = CollisionLaw.Original;

    /// <summary>The <c>collision-scenery</c> knob: aircraft die against the theater's solid scenery (mesh law
    /// only).</summary>
    public bool SceneryCollisions { get; set; } = true;

    /// <summary>
    /// The <c>collision-ai-ai</c> knob (mesh law only): ON (the default) an AI ↔ AI collision kills both;
    /// OFF it is detected and counted (<see cref="CollisionCensus.AiAiExempt"/>) but kills neither.  A pair with the
    /// player, and AI ↔ scenery, are unchanged either way.  "AI" = every party that is not the player (the truck
    /// included).
    /// </summary>
    public bool AiAiCollisions
    {
        get => _aiAiCollisions;
        set
        {
            if (value != _aiAiCollisions)
            {
                _aiAiExemptContact.Clear();   // a switch starts afresh: no encounter carries across it
            }

            _aiAiCollisions = value;
        }
    }

    private bool _aiAiCollisions = true;

    private readonly SortedSet<uint> _aiAiExemptContact = [];   // Exempted AI pairs in contact: one count until apart

    /// <summary>The theater's solid scenery (set by the session), or null (no scenery collision).</summary>
    public CollisionScenery? Scenery { get; set; }

    /// <summary>The collision census.</summary>
    public CollisionCensus Collisions { get; } = new();

    /// <summary>The object the player collided with (0: none, or scenery — see
    /// <see cref="PlayerCollisionScenery"/>).</summary>
    public ushort PlayerCollisionRef { get; private set; }

    /// <summary>The scenery class the player flew into, or null.</summary>
    public string? PlayerCollisionScenery { get; private set; }

    /// <summary>Whether the player has died in a collision this sortie.</summary>
    public bool PlayerCollided { get; private set; }

    /// <summary>
    /// The test door: remembers every live aircraft's CURRENT hit pose as its previous one (what a step's end does),
    /// so a test can move objects and call <see cref="CollideNow"/>.  Call between steps.
    /// </summary>
    /// <param name="mission">The session.</param>
    public void RememberCollisionPoses(MissionSession mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        ReadCollisionCandidates(mission);
        RememberPoses(mission.Combat.Arena, mission.Combat.StaticData);
    }

    /// <summary>
    /// The test door: runs the collision pass on the CURRENT pool poses against the remembered ones, exactly as a
    /// step does (whatever the law), then remembers the current poses.  Call between steps.
    /// </summary>
    /// <param name="mission">The session.</param>
    public void CollideNow(MissionSession mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        ReadCollisionCandidates(mission);
        CombatRegisters registers = mission.Combat.Registers;
        Collide(registers, mission.Combat.Arena, mission.Combat.StaticData, GunneryRounds.FrameTime(registers));
        RememberPoses(mission.Combat.Arena, mission.Combat.StaticData);
    }

    private void ReadCollisionCandidates(MissionSession mission)
    {
        GunneryCandidates.Read(mission.Combat.Registers, mission.Combat.Arena, _candidates);
        _nowPositions.Clear();
        _groundDown.Clear();
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            _nowPositions[c.ObjectRef] = Feet(c.Position);
            double scale = ModelScaleOf(c.ClassRef);
            if (scale != 1.0 && ModelScaleLaw == Model.World.ModelScaleLaw.GroundFade)
            {
                _groundDown[c.ObjectRef] = Model.World.ModelScale.GroundShift(
                    scale, mission.Combat.StaticData.Word(c.ClassRef + Model.World.ModelScale.GroundClearanceOffset), c.Position.Y);
            }
        }
    }

    /// <summary>The hit pose of a candidate at a position: its attitude, the model-scale pivot law — the gunnery pose.</summary>
    private BodyPose HitPose(in GunneryCandidates.Candidate c, ICombatStaticData statics, Vec3D position, double modelScale)
    {
        BodyPose pose = BodyPose.FromBam(position, c.Heading, c.Pitch, c.Roll);
        if (modelScale != 1.0)
        {
            pose = ModelScaleLaw == Model.World.ModelScaleLaw.BodyPivot
                ? PivotPose(in pose, modelScale, statics.Word(c.ClassRef + Model.World.ModelScale.GroundClearanceOffset))
                : GroundShiftedPose(in pose, GroundDownOf(c.ObjectRef));
        }

        return pose;
    }

    private void RememberPoses(PoolArena arena, ICombatStaticData statics)
    {
        _lastPoses.Clear();
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            BodyPose pose = HitPose(in c, statics, Feet(c.Position), ModelScaleOf(c.ClassRef));
            _lastPoses[c.ObjectRef] = new CollisionMemo(pose, c.ClassRef, c.EngagementBlockRef, arena.Word(c.EngagementBlockRef));
        }
    }

    /// <summary>Whether the player can be a collision party now (the gates the bullets' player damage honours, plus alive).</summary>
    private static bool PlayerCollidable(CombatRegisters registers) =>
        registers.Byte(EngagementFireResolver.PlayerDamageSuppressDgroupOffset) == 0
        && registers.Byte(PlayerCombatOffsets.CheatInvincible) == 0
        && registers.Byte(PlayerCombatOffsets.AircraftLoadAck) == 0
        && registers.Byte(PlayerCombatOffsets.InputMode) == 0
        && registers.Byte(PlayerEject.PlayerNotFlyingFlag) == 0
        && registers.Byte(PlayerEject.PlayerSlotDestroyedFlag) == 0;

    private void Collide(CombatRegisters registers, PoolArena arena, ICombatStaticData statics, long now)
    {
        _parties.Clear();
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            if (_world.HitMesh(c.ClassRef, HitModel) is not { } mesh)
            {
                continue;
            }

            MeshHitModel model;
            try
            {
                model = MeshHitTester.ModelFor(mesh, HitModel);
            }
            catch (ArgumentException)
            {
                continue;
            }

            bool alive = c.IsPlayer
                ? PlayerCollidable(registers)
                : new EngagementBlockView(arena, c.EngagementBlockRef).HitPoints > 0;
            if (!alive)
            {
                continue;
            }

            double scale = ModelScaleOf(c.ClassRef);
            Vec3D at = _nowPositions[c.ObjectRef];
            CollisionParty party = new CollisionParty
            {
                C = c,
                Model = model,
                Basename = mesh.Basename,
                Scale = scale,
                Now = HitPose(in c, statics, at, scale),
                Aircraft = !string.Equals(mesh.Basename, "truck", StringComparison.Ordinal),
            };

            ushort prototype = arena.Word(c.EngagementBlockRef);
            if (!_firstSeen.TryGetValue(c.ObjectRef, out (ushort Block, ushort Prototype, long Tick) seen)
                || seen.Block != c.EngagementBlockRef || seen.Prototype != prototype)
            {
                _firstSeen[c.ObjectRef] = (c.EngagementBlockRef, prototype, now);
            }

            if (_lastPoses.TryGetValue(c.ObjectRef, out CollisionMemo memo)
                && memo.ClassRef == c.ClassRef && memo.Block == c.EngagementBlockRef && memo.Prototype == prototype
                && (party.Now.Position - memo.Pose.Position).Length <= MaxSweepFeet)
            {
                party.Prev = memo.Pose;
            }
            else
            {
                Collisions.SweepsSkipped++;   // first step after a spawn, a recycled slot, or a teleport: not swept
            }

            _parties.Add(party);
        }

        // ── the placement exemption: a pair whose spheres already meet on the step one of them is PLACED (spawned, its slot
        //    recycled, or teleported — no previous pose) was put there interpenetrating by the mission (mission 6 spawns two
        //    P-47s at one point, mission 30 two MiG-15s 100 ft apart, mission 29 four F-86s at one point); it is
        //    exempt until its spheres first part, then an ordinary pair.  Pairs with a vanished party are
        //    dropped.
        for (int i = 0; i < _parties.Count; i++)
        {
            for (int j = i + 1; j < _parties.Count; j++)
            {
                CollisionParty a = _parties[i], b = _parties[j];
                if ((a.Prev is null || b.Prev is null)
                    && CollisionTester.SpheresMeet(a.Now.Position, a.Now.Position, b.Now.Position, b.Now.Position,
                        CollisionTester.Reach(a.Model, a.Scale) + CollisionTester.Reach(b.Model, b.Scale)))
                {
                    _placedOverlapping.Add(PairKey(a.C.ObjectRef, b.C.ObjectRef));
                }
            }
        }

        if (_placedOverlapping.Count > 0 || _aiAiExemptContact.Count > 0)
        {
            HashSet<ushort> present = [.. _parties.Select(p => p.C.ObjectRef)];
            _placedOverlapping.RemoveWhere(k => !present.Contains((ushort)(k >> 16)) || !present.Contains((ushort)(k & 0xFFFF)));
            _aiAiExemptContact.RemoveWhere(k => !present.Contains((ushort)(k >> 16)) || !present.Contains((ushort)(k & 0xFFFF)));
        }

        // ── aircraft ↔ aircraft: every pair with at least one aircraft (a truck is a party, never alone), both ways ──
        List<(CollisionParty A, CollisionParty B, CollisionContact Contact)> pairs = [];
        for (int i = 0; i < _parties.Count; i++)
        {
            CollisionParty a = _parties[i];
            if (a.Prev is not { } aPrev)
            {
                continue;
            }

            for (int j = i + 1; j < _parties.Count; j++)
            {
                CollisionParty b = _parties[j];
                if (b.Prev is not { } bPrev || (!a.Aircraft && !b.Aircraft))
                {
                    continue;
                }

                double radius = CollisionTester.Reach(a.Model, a.Scale) + CollisionTester.Reach(b.Model, b.Scale);
                bool meet = CollisionTester.SpheresMeet(aPrev.Position, a.Now.Position, bPrev.Position, b.Now.Position, radius);
                uint key = PairKey(a.C.ObjectRef, b.C.ObjectRef);
                if (_placedOverlapping.Contains(key))
                {
                    if (meet)
                    {
                        Collisions.PlacementExempt++;
                        continue;
                    }

                    _placedOverlapping.Remove(key);
                }

                bool exemptPair = !AiAiCollisions && !a.C.IsPlayer && !b.C.IsPlayer;
                if (!meet)
                {
                    if (exemptPair)
                    {
                        _aiAiExemptContact.Remove(key);   // apart: the next crossing is a new encounter
                    }

                    continue;
                }

                Collisions.PairsTested++;
                BodyPose bStart = new BodyPose(bPrev.Position, b.Now.Frame);
                BodyPose aStart = new BodyPose(aPrev.Position, a.Now.Frame);
                bool ab = CollisionTester.Sweep(a.Model, a.Scale, aPrev, a.Now, b.Model, b.Scale, bStart, b.Now.Position - bPrev.Position, out CollisionContact cab);
                bool ba = CollisionTester.Sweep(b.Model, b.Scale, bPrev, b.Now, a.Model, a.Scale, aStart, a.Now.Position - aPrev.Position, out CollisionContact cba);
                if (ab || ba)
                {
                    if (exemptPair)
                    {
                        // collision-ai-ai off: detected, counted, nobody dies.
                        Collisions.AiAiExemptSteps++;
                        if (_aiAiExemptContact.Add(key))
                        {
                            Collisions.AiAiExempt++;
                        }

                        continue;
                    }

                    CollisionContact contact = ab && (!ba || cab.T <= cba.T) ? cab : cba;
                    pairs.Add((a, b, contact));
                }
            }
        }

        foreach ((CollisionParty a, CollisionParty b, CollisionContact contact) in pairs)
        {
            Collisions.AircraftCollisions++;
            if (a.C.IsPlayer || b.C.IsPlayer)
            {
                Collisions.PlayerAircraftCollisions++;
            }
            else
            {
                Collisions.AiAiCollisions++;
            }

            Collisions.Events.Add(new CollisionEvent(
                now, a.C.ObjectRef, b.C.ObjectRef, null, contact.PointName, contact.WorldPoint,
                now - Math.Max(_firstSeen[a.C.ObjectRef].Tick, _firstSeen[b.C.ObjectRef].Tick), a.Basename, b.Basename));
            Die(arena, statics, a, b.C.ObjectRef, null, contact.WorldPoint);
            Die(arena, statics, b, a.C.ObjectRef, null, contact.WorldPoint);
        }

        // ── aircraft ↔ scenery ──────────────────────────────────────────────────────────────────────────────────────
        if (!SceneryCollisions || Scenery is not { } scenery)
        {
            return;
        }

        foreach (CollisionParty a in _parties)
        {
            if (a.Dies || !a.Aircraft || a.Prev is not { } aPrev)
            {
                continue;
            }

            double reach = CollisionTester.Reach(a.Model, a.Scale);
            Vec3D p0 = aPrev.Position, p1 = a.Now.Position;
            double low = Math.Min(p0.Y, p1.Y) - reach;
            CollisionSceneryInstance? struck = null;
            CollisionContact best = default;
            foreach (CollisionSceneryInstance s in scenery.Instances)
            {
                if (low > s.TopY || HorizontalDistance(p0, p1, s.CentreX, s.CentreZ) > s.RadiusXz + reach)
                {
                    continue;
                }

                Collisions.SceneryTested++;
                if (CollisionTester.Sweep(a.Model, a.Scale, aPrev, a.Now, s.Model, 1.0, s.Pose, Vec3D.Zero, out CollisionContact contact)
                    && (struck is null || contact.T < best.T))
                {
                    struck = s;
                    best = contact;
                }
            }

            if (struck is null)
            {
                continue;
            }

            Collisions.SceneryCollisions++;
            if (a.C.IsPlayer)
            {
                Collisions.PlayerSceneryCollisions++;
            }

            Collisions.SceneryByClass[struck.Basename] = Collisions.SceneryByClass.GetValueOrDefault(struck.Basename) + 1;
            Collisions.Events.Add(new CollisionEvent(
                now, a.C.ObjectRef, 0, struck.Basename, best.PointName, best.WorldPoint, now - _firstSeen[a.C.ObjectRef].Tick, a.Basename));
            Die(arena, statics, a, 0, struck.Basename, best.WorldPoint);
        }
    }

    private void Die(PoolArena arena, ICombatStaticData statics, CollisionParty party, ushort otherRef, string? scenery, Vec3D at)
    {
        if (party.Dies)
        {
            return;   // already killed by an earlier collision this step
        }

        party.Dies = true;
        if (party.C.IsPlayer)
        {
            PlayerCollided = true;
            PlayerCollisionRef = otherRef;
            PlayerCollisionScenery = scenery;
            _sink.PlayerCollision(otherRef);
            return;
        }

        // An indestructible prototype (the +0x09 = 0xFF sentinel, image@0x0BDD8) does not die; the other party still does.
        ushort prototype = arena.Word(party.C.EngagementBlockRef);
        if (statics.Byte(prototype + 0x09) == 0xFF)
        {
            return;
        }

        new EngagementBlockView(arena, party.C.EngagementBlockRef).HitPoints = 0;
        Collisions.AiDeaths++;
        CombatPosition impact = new CombatPosition(
            (int)Math.Round(at.X * 256.0), (int)Math.Round(at.Y * 256.0), (int)Math.Round(at.Z * 256.0));
        _sink.CollisionKill(party.C.ObjectRef, otherRef, impact);
    }

    private static uint PairKey(ushort a, ushort b) => a < b ? ((uint)a << 16) | b : ((uint)b << 16) | a;

    private static double HorizontalDistance(Vec3D a, Vec3D b, double x, double z)
    {
        double dx = b.X - a.X, dz = b.Z - a.Z;
        double len2 = (dx * dx) + (dz * dz);
        double t = len2 > 0.0 ? Math.Clamp((((x - a.X) * dx) + ((z - a.Z) * dz)) / len2, 0.0, 1.0) : 0.0;
        double ex = a.X + (dx * t) - x, ez = a.Z + (dz * t) - z;
        return Math.Sqrt((ex * ex) + (ez * ez));
    }

    // ------------------------------------------------------------------------------------------------ batteries

    private void EnsurePlayerBatteries(MissionSession mission)
    {
        CombatRegisters registers = mission.Combat.Registers;
        ushort player = registers.PlayerObjectRef;
        if (player == 0 || _playerKey is null || _seenOwners.Contains(player))
        {
            return;
        }

        _seenOwners.Add(player);
        foreach ((int slot, BatterySpec spec) in _world.Table.Batteries(_playerKey).OrderBy(p => p.Key))
        {
            int gameAmmo = registers.Word(PlayerCombatOffsets.WeaponSlotAmmo + (slot * 2));
            BatteryEntry entry = NewEntry(player, 0, slot, spec, true, tracerEvery: 5, weaponClassRef: 0);
            if (!_attachedAtStart && spec.TotalRounds > 0)
            {
                entry.Battery.ScaleMagazines(Math.Min(1.0, gameAmmo / (double)spec.TotalRounds));
            }
        }
    }

    private void EnsureAiBatteries(CombatRegisters registers, PoolArena arena, ICombatStaticData statics)
    {
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            if (c.IsPlayer)
            {
                continue;
            }

            ushort prototype = arena.Word(c.EngagementBlockRef);
            if (_seenOwners.Contains(c.ObjectRef))
            {
                // A pool object that now carries ANOTHER aircraft (its engagement block or prototype changed: the
                // slot was recycled for a reinforcement) gets its own full belts, not the dead occupant's leftovers.
                // The earliest law (factor null) kept the old batteries.
                if (AiAmmoFactorPermille is null
                    || !_aiInstalledAs.TryGetValue(c.ObjectRef, out (ushort Block, ushort Prototype) was)
                    || (was.Block == c.EngagementBlockRef && was.Prototype == prototype))
                {
                    continue;
                }

                _batteries.RemoveAll(e => e.Owner == c.ObjectRef && !e.IsPlayer);
                AiBatteriesReinstalled++;
            }

            _seenOwners.Add(c.ObjectRef);
            _aiInstalledAs[c.ObjectRef] = (c.EngagementBlockRef, prototype);
            if (!_world.PrototypeNames.TryGetValue(prototype, out string? name))
            {
                continue;
            }

            for (int slot = 0; slot < 4; slot++)
            {
                ushort weaponClass = statics.Word(prototype + 0x0E + (2 * slot));
                if (weaponClass == 0 || !GunneryAcquisitionGate.IsGunClass(statics, weaponClass)
                    || _world.Table.Battery(name, slot) is not { } spec)
                {
                    continue;
                }

                WeaponClassView weapon = new WeaponClassView(statics, weaponClass);
                BatteryEntry entry = NewEntry(c.ObjectRef, prototype, slot, spec, false, weapon.AmmoPerShot, weaponClass);
                if (AiAmmoFactorPermille is int factor)
                {
                    // The full real belt × the factor, whatever the kernel's shot count says (the mirror overwrites
                    // that byte from this magazine every step: the module is the authority, the byte its mirror).
                    entry.Battery.SetMagazineFactor(factor / 1000.0);
                }
                else if (!_attachedAtStart && spec.TotalRounds > 0)
                {
                    int shots = arena.Byte((ushort)(c.EngagementBlockRef + AiSlotAmmoBlockOffset + slot));
                    entry.Battery.ScaleMagazines(Math.Min(1.0, shots * weapon.AmmoPerShot / (double)spec.TotalRounds));
                }

                Census.AiBatteriesInstalled++;
                Census.AiRoundsInstalled += entry.Battery.TotalRounds;
            }
        }
    }

    private BatteryEntry NewEntry(
        ushort owner, ushort prototype, int slot, BatterySpec spec, bool isPlayer, int tracerEvery, ushort weaponClassRef)
    {
        Battery battery = new Battery(spec, Math.Max(1, tracerEvery), TickClock.TicksPerSecond) { WeaponClassRef = weaponClassRef };
        BatteryEntry entry = new BatteryEntry(
            owner, prototype, slot, isPlayer, battery,
            ReinforcementOdds.RollsPerOriginalBurst(spec.RoundsPerSecond, TickClock.TicksPerSecond),
            Synthetic: false);
        _batteries.Add(entry);
        return entry;
    }

    private BatteryEntry? Find(ushort owner, int slot)
    {
        foreach (BatteryEntry entry in _batteries)
        {
            if (entry.Owner == owner && entry.Slot == slot)
            {
                return entry;
            }
        }

        return null;
    }

    private void HandleToken(
        CombatRegisters registers, PoolArena arena, ICombatStaticData statics, BurstTokenDetector.BurstToken token, long now)
    {
        if (!GunneryAcquisitionGate.IsGunClass(statics, token.WeaponClassRef))
        {
            Census.GuidedTokens++;
            return;
        }

        if (!arena.Covers(token.Owner, 0x18))
        {
            Census.UnmappedTokens++;
            return;
        }

        CombatObjectView owner = new CombatObjectView(arena, token.Owner);
        bool isPlayer = token.Owner == registers.PlayerObjectRef;
        if (isPlayer)
        {
            Census.TokensByPlayer++;
        }

        BatteryEntry? entry = null;
        if (isPlayer)
        {
            entry = Find(token.Owner, registers.Word(PlayerCombatOffsets.SelectedWeaponSlot));
        }
        else if (owner.CarriesEngagement)
        {
            // The AI's slot: the first of the prototype's slots carrying this class that still has rounds (two FW-190
            // slots share class 5; image@0x07FD1 names the descriptor at [[0xED54] + 0x0E + 2·slot]).
            ushort prototype = arena.Word(owner.EngagementBlockRef);
            for (int slot = 0; slot < 4 && entry is null; slot++)
            {
                if (statics.Word(prototype + 0x0E + (2 * slot)) == token.WeaponClassRef
                    && Find(token.Owner, slot) is { } candidate
                    && candidate.Battery.TotalRounds > 0)
                {
                    entry = candidate;
                }
            }

            for (int slot = 0; slot < 4 && entry is null; slot++)
            {
                if (statics.Word(prototype + 0x0E + (2 * slot)) == token.WeaponClassRef)
                {
                    entry = Find(token.Owner, slot);
                }
            }
        }

        entry ??= SyntheticEntry(statics, token, isPlayer, registers);

        // The token's muzzle and aim, carried in the owner's BODY frame so the rounds the battery bears until the
        // next token follow the aircraft's attitude.  For the player the aim is the nose (the request passes the
        // player's own heading/elevation, image@0x034B2..0x034D7); for the AI it is the kernel's aim (GuidanceAngles
        // + the bias, image@0x08270..0x082C1) — keeps the AI's aim.  Under the lead law this aim is only the
        // FALLBACK: the rounds go along the module's ballistic lead toward AiTarget (LeadAim).
        BodyFrame frame = OwnerFrame(owner, token.Owner, arena);
        Vec3D ownerAt = Feet(owner.Position);
        entry.Battery.MuzzleBody = frame.ToLocal(Feet(token.Position) - ownerAt);

        // The muzzle offset is an OBJECT-RELATIVE length: it scales with the drawn model (model-scale), so the rounds
        // still leave the drawn gun ports.  The token's own position is the kernel's and is untouched.
        double muzzleScale = ModelScaleOf(owner.ClassRef);
        if (muzzleScale != 1.0 && ModelScaleLaw == Model.World.ModelScaleLaw.BodyPivot)
        {
            // And about the same ground-contact pivot as the drawn and hit model: the muzzle moves down the body's up
            // axis by (1 − f) × the shooter class's clearance with it (the body-pivot law only — a log without
            // modelScaleLaw).
            entry.Battery.MuzzleBody = (entry.Battery.MuzzleBody * muzzleScale)
                + new Vec3D(0.0, -Model.World.ModelScale.PivotDrop(muzzleScale, statics.Word(owner.ClassRef + Model.World.ModelScale.GroundClearanceOffset)), 0.0);
        }
        else if (muzzleScale != 1.0)
        {
            // About the model's own origin (the body offset × f); the world-space ground shift is added at the
            // round's birth (BearBullet), from the owner's step value, so it never rotates with the aircraft.
            entry.Battery.MuzzleBody = entry.Battery.MuzzleBody * muzzleScale;
        }

        entry.Battery.AimBody = frame.ToLocal(DirectionOf(token.Heading, token.Elevation));
        entry.Battery.WeaponClassRef = token.WeaponClassRef;

        // Whom the AI's engagement fired at, and the kernel's spray offset inside this token's heading (census for
        // every law; the lead law aims through them).  Read from the owner's engagement block, which the node pass
        // restored after the shot (image@0x02316).
        if (!isPlayer && owner.CarriesEngagement)
        {
            ushort block = owner.EngagementBlockRef;
            entry.AiTarget = arena.Covers(block, AcquisitionTargetBlockOffset + 2) ? arena.Word((ushort)(block + AcquisitionTargetBlockOffset)) : (ushort)0;
            entry.AiSprayUnits = KernelSprayUnits(statics, arena, block, token.WeaponClassRef);
            if (entry.AiSprayUnits != 0)
            {
                Census.AiSprayTokens++;
            }
        }
        else
        {
            entry.AiTarget = 0;
            entry.AiSprayUnits = 0;
        }

        entry.LeadSolvedAt = -1;
        WeaponClassView tokenClass = new WeaponClassView(statics, token.WeaponClassRef);
        entry.Battery.UseGameRoundsPerBurst(tokenClass.AmmoPerShot);
        entry.Battery.MirrorsMuzzle = (tokenClass.ClassFlags & 0x20) == 0;
        entry.Battery.Pull(now);

        // The token has said everything it has to say (owner, slot, muzzle, aim, the trigger): it is retired now, as a
        // scoring tracer is in classic, so it never holds a faction live-shot place for its 4-s life.
        _sink.RetireToken(token.Record);
        Census.TokensRetired++;
        if (entry.Synthetic)
        {
            Census.UnmappedTokens++;
        }
    }

    /// <summary>
    /// A token from a (owner, slot) the table has no battery for: one gun firing the game's own N rounds per window at
    /// the class's own speed, in vacuum, with an unlimited magazine (the kernel's own accounting stays in charge).
    /// </summary>
    private BatteryEntry SyntheticEntry(
        ICombatStaticData statics, BurstTokenDetector.BurstToken token, bool isPlayer, CombatRegisters registers)
    {
        int slot = isPlayer ? registers.Word(PlayerCombatOffsets.SelectedWeaponSlot) : -1 - token.WeaponClassRef;
        if (Find(token.Owner, slot) is { } known)
        {
            return known;
        }

        WeaponClassView weapon = new WeaponClassView(statics, token.WeaponClassRef);
        int n = Math.Max(1, (int)weapon.AmmoPerShot);
        GunSpec gun = new GunSpec(
            "game", "the game's own class", Math.Max(1, (int)weapon.InitialSpeed), n * TickClock.TicksPerSecond / Battery.WindowTicks * 60.0,
            0.04, 0.04, 0.0, 0.0015, 0.0);
        BatterySpec spec = new BatterySpec("game", slot, gun, 1, [int.MaxValue / 4], null);
        Battery battery = new Battery(spec, n, TickClock.TicksPerSecond) { WeaponClassRef = token.WeaponClassRef };
        BatteryEntry entry = new BatteryEntry(token.Owner, 0, slot, isPlayer, battery, n, Synthetic: true);
        _batteries.Add(entry);
        return entry;
    }

    // ------------------------------------------------------------------------------------------------ births

    private void BearBullet(
        CombatRegisters registers, PoolArena arena, ICombatStaticData statics, BatteryEntry entry, Birth birth, double prev, int dt)
    {
        CombatObjectView owner = new CombatObjectView(arena, entry.Owner);
        Vec3D ownerNow = Feet(owner.Position);
        Vec3D ownerPrev = _lastPositions.TryGetValue(entry.Owner, out Vec3D p) ? p : ownerNow;
        double dtSeconds = dt / TickClock.TicksPerSecond;
        double f = Math.Clamp((birth.Tick - prev) / dt, 0.0, 1.0);
        Vec3D ownerAt = ownerPrev + ((ownerNow - ownerPrev) * f);
        Vec3D ownerVelocity = (ownerNow - ownerPrev) / dtSeconds;

        BodyFrame frame = OwnerFrame(owner, entry.Owner, arena);
        Vec3D muzzle = ownerAt + frame.ToWorld(entry.Battery.MuzzleFor(birth.Gun));

        // The shooter's world-space ground shift this step (0 unless scaled under the ground-fade law): the step's
        // cached value, or — a shooter that is not a candidate this step — the same function of the same pool Y.
        double down = _groundDown.TryGetValue(entry.Owner, out double cached)
            ? cached
            : ModelScaleLaw == Model.World.ModelScaleLaw.GroundFade
                ? Model.World.ModelScale.GroundShift(
                    ModelScaleOf(owner.ClassRef), statics.Word(owner.ClassRef + Model.World.ModelScale.GroundClearanceOffset), owner.Position.Y)
                : 0.0;
        if (down != 0.0)
        {
            muzzle = new Vec3D(muzzle.X, muzzle.Y - down, muzzle.Z);
        }
        Vec3D aim = Normalize(frame.ToWorld(entry.Battery.AimBody));
        GunSpec gun = entry.Battery.Spec.Gun;
        long lifetime = Math.Max(1, (int)statics.Byte(entry.Battery.WeaponClassRef + 0x1F)) * (long)GunneryRounds.TicksPerMasterFrame;

        // The difficulty word [0xF10E] 0..3 indexes both AI knobs (σ_AI and the lead fraction λ).
        int difficulty = Math.Clamp((int)registers.Byte(LifecycleOffsets.DifficultyLevel), 0, DifficultyTable.LevelCount - 1);
        if (!entry.IsPlayer)
        {
            // Census for every law: whom the AI's rounds are fired at.
            if (entry.AiTarget == 0)
            {
                Census.AiRoundsNoTarget++;
            }
            else if (entry.AiTarget == registers.PlayerObjectRef)
            {
                Census.AiRoundsAtPlayer++;
            }
            else
            {
                Census.AiRoundsAtAi++;
            }

            // The lead law: the rounds go along the module's own ballistic solution toward that target, the kernel's
            // spray walk on top; the kernel's aim (above) is the fallback.  WHETHER and at WHOM stay the kernel's.
            if (AiAim.Leads())
            {
                aim = LeadAim(entry, frame, muzzle, ownerNow, ownerVelocity, birth.Tick, prev + dt, dtSeconds, gun, lifetime, aim,
                    Knobs.AiLeadFractionMilli[difficulty]);
            }
        }

        // The ONE die: a Gaussian angular error per axis, σ = the gun's dispersion (+ the AI's aim error).
        double sigma = gun.DispersionSigmaRad;
        if (!entry.IsPlayer)
        {
            // The knob's table, 1/1000 mrad: milli / 1000.0 is exactly the old table's mrad value for every
            // whole-mrad entry (4000 / 1000.0 == 4.0), so the old table's σ is reproduced bit for bit.
            double ai = AiAimSigmaRadians(Knobs, difficulty);

            // The AI-aim law: σ_AI × f^k (exactly 1, and no arithmetic, unless scaled and off the shipped size).
            double aimFactor = AiAimFactor;
            if (aimFactor != 1.0)
            {
                ai *= aimFactor;
            }

            sigma = Math.Sqrt((sigma * sigma) + (ai * ai));
        }

        Vec3D u = aim.Cross(frame.Up);
        u = u.LengthSquared < 1e-12 ? frame.Right : Normalize(u);
        Vec3D v = u.Cross(aim);
        double ea = _random.NextGaussian() * sigma;
        double eb = _random.NextGaussian() * sigma;
        Vec3D direction = Normalize(aim + (u * ea) + (v * eb));

        _bullets.Add(new Bullet
        {
            Id = ++_nextBulletId,
            Position = muzzle,
            Velocity = LaunchVelocity(direction, gun, ownerVelocity),
            Tick = birth.Tick,
            ExpiryTick = (long)Math.Round(birth.Tick) + lifetime,
            Owner = entry.Owner,
            WeaponClassRef = entry.Battery.WeaponClassRef,
            Slot = entry.Slot,
            IsTracer = birth.IsTracer,
            DragPerFoot = gun.SeaLevelDragPerFoot,
            RollsPerBurst = entry.RollsPerBurst,
        });
        Census.RoundsBorn++;
        if (birth.IsTracer)
        {
            Census.TracersBorn++;
        }

        if (entry.IsPlayer)
        {
            _playerRealFired++;
        }
    }

    /// <summary>
    /// The direction an AI round is born along under <see cref="AiAimLaw.Lead"/> (before scatter): the module's own
    /// ballistic lead toward the engagement's target, solved once per battery per step at the step's end and shifted
    /// to the birth's own tick, plus the kernel's spray yaw; <paramref name="kernelAim"/> when there is no target or
    /// no solution.  a solved round is then mixed with the kernel's aim by the level's lead fraction
    /// (<see cref="MixLead"/>; λ 1000 ‰ = the lead exactly, 0 = the kernel's aim exactly).
    /// </summary>
    private Vec3D LeadAim(
        BatteryEntry entry, BodyFrame frame, Vec3D muzzle, Vec3D ownerNow,
        Vec3D ownerVelocity, double birthTick, double nowTick, double dtSeconds, GunSpec gun, long lifetimeTicks, Vec3D kernelAim,
        int leadFractionMilli)
    {
        ushort target = entry.AiTarget;
        bool known = target != 0 && target != entry.Owner && _nowPositions.ContainsKey(target);
        if (entry.LeadSolvedAt != (long)nowTick)
        {
            entry.LeadSolvedAt = (long)nowTick;
            Vec3D? targetNow = null;
            Vec3D targetVelocity = Vec3D.Zero;
            if (known)
            {
                Vec3D at = _nowPositions[target];
                targetVelocity = _lastPositions.TryGetValue(target, out Vec3D targetLast) ? (at - targetLast) / dtSeconds : Vec3D.Zero;

                // The drawn (and hit) model's origin: the ground-fade shift moves it down the world's Y axis.
                if (_groundDown.TryGetValue(target, out double targetDown) && targetDown != 0.0)
                {
                    at = new Vec3D(at.X, at.Y - targetDown, at.Z);
                }

                targetNow = at;
            }

            // The battery's first gun at the step's end (each birth's own muzzle aims at the same corrected point).
            Vec3D muzzleNow = ownerNow + frame.ToWorld(entry.Battery.MuzzleFor(0));
            if (_groundDown.TryGetValue(entry.Owner, out double ownDown) && ownDown != 0.0)
            {
                muzzleNow = new Vec3D(muzzleNow.X, muzzleNow.Y - ownDown, muzzleNow.Z);
            }

            AiLeadStep step = SolveAiLead(muzzleNow, ownerVelocity, targetNow, targetVelocity, gun, lifetimeTicks / TickClock.TicksPerSecond, kernelAim);
            entry.LeadValid = step.Outcome == AiLeadOutcome.Solved;
            entry.LeadAimPoint = step.AimPoint;
            entry.LeadTargetVelocity = targetVelocity;
            entry.LeadOutcome = step.Outcome;
            if (step.Outcome == AiLeadOutcome.Deviated)
            {
                Census.AiLeadDeviated++;
            }
        }

        Vec3D? direction = entry.LeadValid
            ? AiLeadDirection(entry.LeadAimPoint, entry.LeadTargetVelocity, (birthTick - nowTick) / TickClock.TicksPerSecond, muzzle, entry.AiSprayUnits)
            : null;
        if (direction is { } led)
        {
            Census.AiLeadRounds++;

            // The lead fraction.  The spray walk is already inside `led` (AiLeadDirection yaws the solved direction)
            // and the kernel's aim carries its own spray from the token, so the two yawed directions mix.
            if (leadFractionMilli > 0 && leadFractionMilli < 1000)
            {
                Census.AiLeadPartial++;
            }

            return MixLead(kernelAim, led, leadFractionMilli);
        }

        if (entry.LeadOutcome == AiLeadOutcome.NoTarget)
        {
            Census.AiLeadNoTarget++;
        }
        else
        {
            Census.AiLeadNoSolution++;
        }

        return kernelAim;
    }

    /// <summary>
    /// σ_AI in radians at a difficulty word (clamped to 0..3) from the knob's table (1/1000 mrad), BEFORE the
    /// <c>scaled</c> factor: <c>milli / 1000.0 / 1000.0</c>, which for a whole-mrad entry is exactly the old table's <c>mrad /
    /// 1000.0</c> (4000 / 1000.0 == 4.0 exactly).
    /// </summary>
    /// <param name="knobs">The knobs.</param>
    /// <param name="difficultyWord">The difficulty word <c>[0xF10E]</c>.</param>
    public static double AiAimSigmaRadians(GunneryKnobs knobs, int difficultyWord) =>
        knobs.AiAimSigmaMilliMrad[difficultyWord] / 1000.0 / 1000.0;

    /// <summary>
    /// The lead fraction's mix of two unit directions: <c>normalize(kernelAim + λ (lead − kernelAim))</c>, λ =
    /// <paramref name="leadFractionMilli"/> / 1000 — a lerp of unit vectors renormalised (the solve's
    /// <see cref="LeadMaxDeviationDegrees"/> gate keeps the chord short enough that lerp ≈ slerp).  NO arithmetic at
    /// the ends: λ ≥ 1000 returns <paramref name="lead"/> itself (the full lead, bit for bit), λ ≤ 0 returns
    /// <paramref name="kernelAim"/> itself (the <c>scaled</c> law's direction, bit for bit).
    /// </summary>
    /// <param name="kernelAim">The kernel's aim (unit).</param>
    /// <param name="lead">The lead direction (unit).</param>
    /// <param name="leadFractionMilli">λ, 1/1000.</param>
    public static Vec3D MixLead(Vec3D kernelAim, Vec3D lead, int leadFractionMilli)
    {
        if (leadFractionMilli >= 1000)
        {
            return lead;
        }

        if (leadFractionMilli <= 0)
        {
            return kernelAim;
        }

        double lambda = leadFractionMilli / 1000.0;
        Vec3D mixed = kernelAim + ((lead - kernelAim) * lambda);
        return mixed.LengthSquared < 1e-12 ? lead : Normalize(mixed);
    }

    /// <summary>
    /// The lead law's step solve: the module's own <see cref="LeadSolver"/> (two corrections) from the muzzle to the
    /// target on a straight-line prediction, judged: no target → <see cref="AiLeadOutcome.NoTarget"/>; the round does
    /// not reach it or the residual miss is above <see cref="LeadConvergenceFeet"/> →
    /// <see cref="AiLeadOutcome.NoSolution"/>; more than <see cref="LeadMaxDeviationDegrees"/> off the kernel's aim →
    /// <see cref="AiLeadOutcome.Deviated"/>; else <see cref="AiLeadOutcome.Solved"/> with the corrected aim point.
    /// Every outcome but the last fires along the kernel's aim.
    /// </summary>
    /// <param name="muzzle">The muzzle at the solve, feet.</param>
    /// <param name="shooterVelocity">The shooter's velocity, ft/s.</param>
    /// <param name="target">The target's (drawn) origin at the solve, feet; null = no target.</param>
    /// <param name="targetVelocity">Its velocity, ft/s.</param>
    /// <param name="gun">The gun.</param>
    /// <param name="lifeSeconds">The round's life, seconds.</param>
    /// <param name="kernelAim">The kernel's aim (unit).</param>
    public static AiLeadStep SolveAiLead(
        Vec3D muzzle, Vec3D shooterVelocity, Vec3D? target, Vec3D targetVelocity, GunSpec gun, double lifeSeconds, Vec3D kernelAim)
    {
        if (target is not { } at)
        {
            return new AiLeadStep(AiLeadOutcome.NoTarget, Vec3D.Zero, default);
        }

        LeadSolution solution = LeadSolver.Solve(muzzle, shooterVelocity, at, targetVelocity, Vec3D.Zero, gun, lifeSeconds);
        if (!solution.Reaches || solution.MissFeet > LeadConvergenceFeet)
        {
            return new AiLeadStep(AiLeadOutcome.NoSolution, Vec3D.Zero, solution);
        }

        if (solution.Direction.Dot(kernelAim) < Math.Cos(LeadMaxDeviationDegrees * Math.PI / 180.0))
        {
            return new AiLeadStep(AiLeadOutcome.Deviated, Vec3D.Zero, solution);
        }

        return new AiLeadStep(AiLeadOutcome.Solved, solution.AimPoint, solution);
    }

    /// <summary>
    /// One birth's direction under a solved step: from its own muzzle to the corrected aim point moved with the
    /// target by the birth's offset from the solve, then turned by the kernel's spray (<see cref="YawBy"/>); null
    /// when the muzzle sits on the aim point.
    /// </summary>
    /// <param name="aimPoint">The step's corrected aim point, feet.</param>
    /// <param name="targetVelocity">The target's velocity, ft/s.</param>
    /// <param name="secondsFromSolve">The birth's time minus the solve's (≤ 0 inside the step), seconds.</param>
    /// <param name="muzzle">The birth's muzzle, feet.</param>
    /// <param name="sprayUnits">The kernel's spray offset, heading units.</param>
    public static Vec3D? AiLeadDirection(Vec3D aimPoint, Vec3D targetVelocity, double secondsFromSolve, Vec3D muzzle, int sprayUnits)
    {
        Vec3D d = aimPoint + (targetVelocity * secondsFromSolve) - muzzle;
        if (d.LengthSquared < 1e-12)
        {
            return null;
        }

        d = Normalize(d);
        return sprayUnits == 0 ? d : YawBy(d, sprayUnits);
    }

    /// <summary>
    /// The kernel's per-shot spray offset (heading units) inside an AI shot's heading, recomputed from the bytes the
    /// shot left behind.  <c>image@0x0829D..0x082C1</c>: when the class has <c>+0x24</c> bit <c>0x20</c> (a LEADING
    /// weapon) and <c>+0x0B == 4</c> (a four-shot burst), <c>heading += (sbyte)[0x0F7C + ([0xED59] &amp; 3)] ×
    /// (sbyte)[0x0F77 + [0xED6A]]</c> (one-operand <c>imul r/m8</c>), both tables constant (zero writers image-wide).
    /// <c>[0xED6A]</c> is read BEFORE the shot's bookkeeping, which then decrements it unless the slot's shot count
    /// reached 0 (<c>image@0x083DD..0x083F1</c>); so the counter the shot used is the block's <c>+0x16</c> + 1, or
    /// <c>+0x16</c> itself when the slot is empty.
    /// </summary>
    /// <param name="statics">DGROUP.</param>
    /// <param name="arena">The pool.</param>
    /// <param name="block">The shooter's engagement block.</param>
    /// <param name="weaponClassRef">The shot's weapon class descriptor.</param>
    public static int KernelSprayUnits(ICombatStaticData statics, PoolArena arena, ushort block, ushort weaponClassRef)
    {
        ArgumentNullException.ThrowIfNull(statics);
        ArgumentNullException.ThrowIfNull(arena);
        if ((statics.Byte(weaponClassRef + 0x24) & 0x20) == 0 || statics.Byte(weaponClassRef + 0x0B) != 4
            || !arena.Covers(block, BurstLeftBlockOffset + 1))
        {
            return 0;
        }

        int tier = arena.Byte((ushort)(block + SlotFlagsBlockOffset)) & 3;
        int slot = arena.Byte((ushort)(block + TypeSlotBlockOffset)) & 3;
        int left = arena.Byte((ushort)(block + BurstLeftBlockOffset));
        int shot = arena.Byte((ushort)(block + AiSlotAmmoBlockOffset + slot)) == 0 ? left : left + 1;
        sbyte gain = unchecked((sbyte)statics.Byte(SprayGainTable + tier));
        sbyte phase = unchecked((sbyte)statics.Byte(SprayPhaseTable + (shot & 0xFF)));
        return gain * phase;
    }

    /// <summary>
    /// A direction turned about the world's vertical axis by <paramref name="headingUnits"/> heading units, the same
    /// turn adding them to a heading word makes (<see cref="DirectionOf"/>(h + Δ, e) for <see cref="DirectionOf"/>(h,
    /// e)).
    /// </summary>
    /// <param name="direction">The direction.</param>
    /// <param name="headingUnits">The turn, heading units (2880 to the circle).</param>
    public static Vec3D YawBy(Vec3D direction, int headingUnits)
    {
        if (headingUnits == 0)
        {
            return direction;
        }

        Vec3D f0 = DirectionOf(0, 0);
        Vec3D f1 = DirectionOf(unchecked((short)headingUnits), 0);
        double theta = Math.Atan2(f0.Cross(f1).Y, f0.Dot(f1));
        double c = Math.Cos(theta);
        double sn = Math.Sin(theta);
        return new Vec3D((direction.X * c) + (direction.Z * sn), direction.Y, (-direction.X * sn) + (direction.Z * c));
    }

    private void BearInstrumentRound(ICombatStaticData statics, in InstrumentRound round)
    {
        long lifetime = Math.Max(1, (int)statics.Byte(round.WeaponClassRef + 0x1F)) * (long)GunneryRounds.TicksPerMasterFrame;
        _bullets.Add(new Bullet
        {
            Id = ++_nextBulletId,
            Position = round.Muzzle,
            Velocity = round.Velocity,
            Tick = round.Tick,
            ExpiryTick = (long)Math.Round(round.Tick) + lifetime,
            Owner = round.Owner,
            WeaponClassRef = round.WeaponClassRef,
            Slot = -1,
            IsTracer = round.IsTracer,
            DragPerFoot = round.DragPerFoot,
            RollsPerBurst = round.RollsPerBurst,
        });
        Census.RoundsBorn++;
        Census.InstrumentRoundsBorn++;
        if (round.IsTracer)
        {
            Census.TracersBorn++;
        }
    }

    // ------------------------------------------------------------------------------------------------ flight

    private void FlyBullets(
        MissionSession mission, CombatRegisters registers, PoolArena arena, ICombatStaticData statics, long now, double prev, int dt)
    {
        double radius = Knobs.BulletRadiusFeet;
        IGunneryBulletObserver? observer = BulletObserver;   // A census door; null on every live sortie
        int write = 0;
        for (int i = 0; i < _bullets.Count; i++)
        {
            Bullet b = _bullets[i];
            if (now >= b.ExpiryTick)
            {
                Census.RoundsExpired++;
                observer?.Flew(b, b.Position, b.Position, 0, ended: true);
                continue;
            }

            double seconds = (now - b.Tick) / TickClock.TicksPerSecond;
            Vec3D from = b.Position;
            Vec3D velocity = b.Velocity;
            Vec3D to = from;
            Ballistics.Fly(ref to, ref velocity, seconds, b.DragPerFoot);

            if (seconds > 0.0 && TryHit(registers, statics, b, from, to, prev, dt, radius, out GunneryCandidates.Candidate victim, out MeshCrossing crossing, out InsidePath path))
            {
                ApplyHit(mission, registers, arena, statics, b, victim, crossing, path, now);
                observer?.Flew(b, from, crossing.WorldPoint, victim.ObjectRef, ended: true);
                continue;
            }

            if (to.Y <= 0.0)
            {
                Census.RoundsGround++;
                if (GroundHits)
                {
                    double t = from.Y > to.Y ? from.Y / (from.Y - to.Y) : 0.0;
                    Vec3D at = from + ((to - from) * t);
                    _sparks.Add(new Spark(
                        at.X, DeferredEffectPool.MinimumY / 256.0, at.Z, now, _sparkSequence++, Ground: true, Victim: 0, Scale: GunneryRounds.GroundFlashScale));
                }

                observer?.Flew(b, from, to, 0, ended: true);
                continue;
            }

            observer?.Flew(b, from, to, 0, ended: false);
            b.Position = to;
            b.Velocity = velocity;
            b.Tick = now;
            _bullets[write++] = b;
        }

        _bullets.RemoveRange(write, _bullets.Count - write);
    }

    private bool TryHit(
        CombatRegisters registers, ICombatStaticData statics, Bullet b, Vec3D from, Vec3D to, double prev, int dt, double radius,
        out GunneryCandidates.Candidate victim, out MeshCrossing crossing, out InsidePath path)
    {
        victim = default;
        crossing = default;
        path = default;
        MeshHitModel? bestModel = null;
        BodyPose bestPose = default;
        Vec3D bestMove = Vec3D.Zero;
        double bestScale = 1.0;
        bool playerShot = b.Owner == registers.PlayerObjectRef;
        bool? shooterTeam = GunneryCandidates.ShooterTeam(_candidates, b.Owner);
        double f0 = Math.Clamp((b.Tick - prev) / dt, 0.0, 1.0);
        bool any = false;
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            if (!GunneryCandidates.Admissible(in c, b.Owner, playerShot, shooterTeam)
                || _world.HitMesh(c.ClassRef, HitModel) is not { } mesh)
            {
                continue;
            }

            MeshHitModel model;
            try
            {
                model = MeshHitTester.ModelFor(mesh, HitModel);
            }
            catch (ArgumentException)
            {
                continue;   // a mesh the hit model refuses (never the law's own: shipped, or HitModelConditioning's)
            }

            Vec3D end = _nowPositions[c.ObjectRef];
            Vec3D displacement = _lastPositions.TryGetValue(c.ObjectRef, out Vec3D last) ? end - last : Vec3D.Zero;
            Vec3D start = end - (displacement * (1.0 - f0));
            Vec3D move = displacement * (1.0 - f0);

            // The cheap pre-reject: the hit model's own box (the class record's box, to the foot) as a sphere about
            // the object, grown by the bullet radius and the victim's motion — rotation-free, so it never loses a
            // crossing the box's cardinal-only law would (image@0x28A20..0x28AC6).  It is sized at the posed
            // scale (model-scale), the same factor TryCross poses the model at.
            double modelScale = ModelScaleOf(c.ClassRef);
            BodyPose pose = BodyPose.FromBam(start, c.Heading, c.Pitch, c.Roll);

            // The model pivots about its class's ground-contact point (0, −clearance, 0), not its origin: the posed
            // origin moves down the body's up axis by (1 − f) × clearance (Model.World.ModelScale.PivotDrop), exactly
            // as the renderer draws it.  Skipped outright at f = 1.  Under the ground-fade law the model is posed
            // about its own origin and the pose moves DOWN the world's Y by the step's ground shift (GroundDownOf),
            // the same the renderer draws; the body pivot stays the law of a log without modelScaleLaw.
            if (modelScale != 1.0)
            {
                pose = ModelScaleLaw == Model.World.ModelScaleLaw.BodyPivot
                    ? PivotPose(in pose, modelScale, statics.Word(c.ClassRef + Model.World.ModelScale.GroundClearanceOffset))
                    : GroundShiftedPose(in pose, GroundDownOf(c.ObjectRef));
            }

            double reach = (Math.Max(Corner(model.Min), Corner(model.Max)) * MeshHitTester.PosedScale(model, modelScale)) + radius + move.Length;
            if (SegmentPointDistance(from, to - move, pose.Position) > reach)
            {
                continue;
            }

            if (MeshHitTester.TryCross(model, in pose, from, to, move, radius, out MeshCrossing hit, modelScale)
                && (!any || hit.T < crossing.T))
            {
                any = true;
                victim = c;
                crossing = hit;
                bestModel = model;
                bestPose = pose;
                bestMove = move;
                bestScale = modelScale;
            }
        }

        // The path inside the struck model, entry → exit (or the step's end), under the critical-path law only.
        if (any && HitModel.UsesCriticalPath())
        {
            path = MeshHitTester.PathInside(bestModel!, in bestPose, from, to, bestMove, in crossing, bestScale, HitModel.UsesLastExit());
        }

        return any;

        static double Corner(Vec3D v) => v.Length;
    }

    // ------------------------------------------------------------------------------------------------ damage

    private void ApplyHit(
        MissionSession mission,
        CombatRegisters registers,
        PoolArena arena,
        ICombatStaticData statics,
        Bullet b,
        GunneryCandidates.Candidate c,
        MeshCrossing crossing,
        InsidePath path,
        long now)
    {
        Census.Hits++;
        Census.HitsPerVictim[c.ObjectRef] = Census.HitsPerVictim.GetValueOrDefault(c.ObjectRef) + 1;
        if (crossing.Grazed)
        {
            Census.Grazes++;
        }

        bool attackerIsPlayer = b.Owner == registers.PlayerObjectRef;

        // WHERE it struck: the first region (file order) containing the crossing's model point, else fuselage.
        string? basename = _world.HitMesh(c.ClassRef, HitModel)?.Basename;
        HitSubsystem subsystem;
        int engine;
        HitSubsystem entrySubsystem;
        if (HitModel.UsesCriticalPath())
        {
            // The most critical subsystem along the path inside takes the damage; the spark stays at the entry.
            PathClassification located = Regions.ClassifyPath(basename, crossing.ModelPoint, in path, HitModel);
            (subsystem, engine, entrySubsystem) = (located.Chosen, located.Engine, located.Entry);
            Census.CountPath(in path, in located);
        }
        else
        {
            (subsystem, engine) = Regions.Classify(basename, crossing.ModelPoint, HitModel);
            entrySubsystem = subsystem;
        }

        Census.CountLocated(c.ObjectRef, subsystem, attackerIsPlayer, c.IsPlayer);
        Vec3D w = crossing.WorldPoint;
        CombatPosition impact = new CombatPosition(
            (int)Math.Round(w.X * 256.0), (int)Math.Round(w.Y * 256.0), (int)Math.Round(w.Z * 256.0));
        _sparks.Add(new Spark(w.X, w.Y, w.Z, now, _sparkSequence++, Ground: false, Victim: c.ObjectRef, Scale: b.IsTracer ? 0.0 : 0.5));

        ushort prototype = arena.Word(c.EngagementBlockRef);
        EngagementBlockView block = new EngagementBlockView(arena, c.EngagementBlockRef);
        int paid = 0;
        bool kill = false;
        if (attackerIsPlayer)
        {
            _playerRealHits++;
            Census.HitsByPlayer++;
        }

        if (statics.Byte(prototype + 0x09) == 0xFF)                     // image@0x0BDD8 — the sentinel prototype
        {
            Census.NoDamage++;
        }
        else if (c.IsPlayer)
        {
            Census.HitsOnPlayer++;
            paid = HitPlayer(mission, registers, statics, b, prototype, c.ObjectRef, now, subsystem);
        }
        else
        {
            (paid, kill) = HitEngagement(registers, statics, b, c, block, prototype, impact, attackerIsPlayer, now, subsystem, engine, basename);
        }

        // The impact sound, once per victim per burst window; the player's own hits sound through the feedback
        // cluster instead, as the resolver's PlayerWasDamaged suppression does (image@0x0C0C7).
        if (!c.IsPlayer && !kill && Stamp(_soundStamp, c.ObjectRef, now))
        {
            _sink.ImpactSound(impact);
        }

        if (_hits.Count >= MaxHitRecords)
        {
            _hits.RemoveAt(0);
        }

        _hits.Add(new GunneryHitRecord(
            now, b.Owner, c.ObjectRef, c.ClassRef, crossing.PolygonIndex, crossing.ModelPoint, crossing.WorldPoint,
            crossing.Grazed, b.IsTracer, paid, kill, subsystem, engine, entrySubsystem, path.LengthWorld));
    }

    private int HitPlayer(
        MissionSession mission, CombatRegisters registers, ICombatStaticData statics, Bullet b, ushort prototype, ushort victimRef, long now,
        HitSubsystem subsystem)
    {
        // The resolver's own player gates that are not dice (image@0x0BE8D..0x0BE98) and the roulette's three
        // suppression gates (image@0x0F74E..0x0F763).  The fire-authority bit is NOT one of them.
        if (registers.Byte(EngagementFireResolver.PlayerDamageSuppressDgroupOffset) != 0
            || registers.Byte(PlayerCombatOffsets.CheatInvincible) != 0
            || registers.Byte(PlayerCombatOffsets.AircraftLoadAck) != 0
            || registers.Byte(PlayerCombatOffsets.InputMode) != 0)
        {
            Census.NoDamage++;
            return 0;
        }

        int paid = PayDamage(statics, b, prototype, victimRef, victimIsPlayer: true, out double damage);

        // The located meters and the ORIGINAL arms they dispatch, before the accumulator's own ceiling.
        LocatedPlayerDamage(registers, statics, subsystem, damage, now);
        if (paid <= 0)
        {
            return 0;
        }

        Census.DamagePaid[victimRef] = Census.DamagePaid.GetValueOrDefault(victimRef) + paid;
        short accumulated = unchecked((short)(registers.Word(PlayerCombatOffsets.PlayerDamageAccum) + paid));
        registers.SetWord(PlayerCombatOffsets.PlayerDamageAccum, unchecked((ushort)accumulated));   // image@0x0F766
        if (Stamp(_soundStamp, victimRef, now))
        {
            _sink.PlayerHitFeedback((short)paid);
        }

        short ceiling = unchecked((short)registers.Word(PlayerCombatOffsets.DamageCeiling));
        if (accumulated > ceiling && !_structuralFailed)
        {
            _structuralFailed = true;
            Census.PlayerStructuralFailures++;
            Census.PlayerArmsFired.Add((now, 23));
            _sink.PlayerStructuralFailure((short)paid, _armRandom);
        }

        _ = mission;
        return paid;
    }

    private (int Paid, bool Kill) HitEngagement(
        CombatRegisters registers,
        ICombatStaticData statics,
        Bullet b,
        GunneryCandidates.Candidate c,
        EngagementBlockView block,
        ushort prototype,
        CombatPosition impact,
        bool attackerIsPlayer,
        long now,
        HitSubsystem subsystem,
        int engine,
        string? basename)
    {
        // image@0x0BF04..0x0BF14 — every hit on a live contact starts an engagement (VM mode 4), damage or not.
        Census.EngagementReactions++;
        _sink.EngagementReaction(c.ObjectRef, b.Owner);

        // image@0x0BF19..0x0BF32 — an AI shot on a prototype without +0x0C bit 3 never deals damage.
        if (!attackerIsPlayer && (statics.Byte(prototype + 0x0C) & 0x08) == 0)
        {
            Census.NoDamage++;
            return (0, false);
        }

        if (block.HitPoints == 0)                                       // image@0x0BF38 — already dead
        {
            Census.NoDamage++;
            return (0, false);
        }

        int paid = PayDamage(statics, b, prototype, c.ObjectRef, victimIsPlayer: false, out double damage);
        int remaining = Math.Max(0, block.HitPoints - paid);

        // The AI location law: a dead pilot or the last engine out is a kill whatever the HP; a burning engine or
        // tank starts the damage smoke now and drains HP every step (BurnTick).
        AiVictimMeters meters = AiMetersFor(c.ObjectRef, basename, block.Offset, prototype);
        AiLocationOutcome located = AiLocationLaw.Add(meters, subsystem, engine, damage, Regions, RegionKnobs);
        if (subsystem is HitSubsystem.Engine or HitSubsystem.Fuel)
        {
            meters.LastAttacker = b.Owner;
            meters.LastWeaponClass = b.WeaponClassRef;
            meters.LastRolls = b.RollsPerBurst;
        }

        bool locatedKill = located.PilotKilled || located.AllEnginesOut;
        if (locatedKill && remaining > 0)
        {
            paid = block.HitPoints;
            remaining = 0;
            if (located.PilotKilled)
            {
                Census.AiPilotKills++;
            }
            else
            {
                Census.AiEngineKills++;
            }
        }

        if (located.StartedBurning)
        {
            Census.AiBurningStarts++;
        }

        Census.DamagePaid[c.ObjectRef] = Census.DamagePaid.GetValueOrDefault(c.ObjectRef) + (block.HitPoints - remaining);
        if (paid > 0)
        {
            block.HitPoints = (byte)remaining;
        }

        if (remaining == 0 && (paid > 0 || locatedKill))
        {
            Census.Kills++;
            if (attackerIsPlayer)
            {
                Census.KillsByPlayer++;
            }

            _sink.Kill(c.ObjectRef, b.Owner, b.WeaponClassRef, impact, b.RollsPerBurst);
            return (paid, true);
        }

        // image@0x0BF55..0x0BF9D — below HALF the prototype's initial hit points the damage smoke starts, once.
        byte half = unchecked((byte)(statics.Byte(prototype + 0x09) >> 1));
        if (remaining < half || meters.BurningSources > 0)
        {
            StartSmoke(block);
        }

        if (Stamp(_advisoryStamp, c.ObjectRef, now))
        {
            _sink.Advisory(b.Owner, c.ObjectRef);
        }

        if (attackerIsPlayer)
        {
            Census.ReinforcementRolls++;
            _sink.ContactReinforcement(c.ObjectRef, b.Owner, b.RollsPerBurst);
        }

        return (paid, false);
    }

    private int PayDamage(ICombatStaticData statics, Bullet b, ushort prototype, ushort victimRef, bool victimIsPlayer, out double damage)
    {
        WeaponClassView weapon = new WeaponClassView(statics, b.WeaponClassRef);
        damage = GunneryDamage.PerBullet(
            weapon.DamageScale, weapon.DamageMultiplier, weapon.AmmoPerShot, statics.Byte(prototype + 0x0A), Knobs);

        // × toughness(victim): one more factor, after the power hand, for AI and player victims alike; skipped when
        // it is exactly 1 (every jet, and the props at 1000 ‰), so the untoughened law is bit-for-bit unchanged.
        double toughness = ToughnessOf(prototype, victimIsPlayer);
        if (toughness != 1.0)
        {
            damage *= toughness;
        }

        int carry = _carry.GetValueOrDefault(victimRef);
        int paid = GunneryDamage.Pay(ref carry, GunneryDamage.ToQ8(damage));
        _carry[victimRef] = carry;
        return paid;
    }

    // ---------------------------------------------------------------------------------------------------- location law

    /// <summary>
    /// The player as victim: the located bullet feeds its subsystem's meter, and every ladder stage it carries the
    /// meter across dispatches the ORIGINAL arm (or the pilot-killed effect) once, by location and threshold — no
    /// weighted roll.
    /// </summary>
    /// <remarks>
    /// Two of the roulette's own entry gates are kept because they are facts about the AIRCRAFT, not dice
    /// (<c>target_hit_check @image@0x0FC09</c>): a zero WEIGHT in the aircraft's table (<c>image@0x0FC11</c>) means the
    /// aircraft has no such system (no radar, no second station …) and the arm is skipped; the lifetime budget
    /// <c>gate &amp; 3</c> against <c>[0xF1E0 + arm]</c> (<c>image@0x0FC1C..0x0FC2B</c>) caps the arm across the
    /// location ladder AND the original roulette a missile hit still runs.  The two SEVERITY gates (bit 6 "damage ≥ 10",
    /// bit 7 "accumulated ≥ ceiling", <c>image@0x0FC2D..0x0FC48</c>) are the roulette's own escalation device; the
    /// ladder's thresholds replace them, so they are not applied.
    /// </remarks>
    private void LocatedPlayerDamage(CombatRegisters registers, ICombatStaticData statics, HitSubsystem subsystem, double damage, long now)
    {
        _playerMeters.Add(subsystem, damage, Regions, RegionKnobs, _crossed);
        foreach (HitStage stage in _crossed)
        {
            short word = (short)Math.Clamp((int)Math.Ceiling(damage), 0, 0xFF);
            switch (stage.Effect)
            {
                case "pilotKilled":
                    Census.PlayerPilotKills++;
                    Census.PlayerArmsFired.Add((now, -1));
                    _sink.PlayerPilotKilled();
                    break;

                case "gunsDamaged":
                    if (GunStation(registers, statics) is int station && ArmAvailable(registers, statics, 12 + station))
                    {
                        Census.PlayerArmsFired.Add((now, 12 + station));
                        _sink.PlayerArm(12 + station, word, _armRandom);
                        ReadBackMagazines(registers);
                    }
                    else
                    {
                        Census.PlayerArmsSkipped++;
                    }

                    break;

                default:
                    if (ArmAvailable(registers, statics, stage.Arm))
                    {
                        Census.PlayerArmsFired.Add((now, stage.Arm));
                        _sink.PlayerArm(stage.Arm, word, _armRandom);
                    }
                    else
                    {
                        Census.PlayerArmsSkipped++;
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Whether the aircraft's own damage table (<c>[0xBD0E]</c>) lets an arm fire: a non-zero weight
    /// (<c>image@0x0FC11</c>) and an unspent lifetime budget <c>gate &amp; 3</c> (<c>image@0x0FC1C..0x0FC2B</c>).
    /// </summary>
    private static bool ArmAvailable(CombatRegisters registers, ICombatStaticData statics, int arm)
    {
        if (arm is < 0 or > 23)
        {
            return false;
        }

        int entry = registers.Word(PlayerCombatOffsets.EffectWeightTablePtr) + (arm * PlayerDamageRoulette.EffectEntryBytes);
        if (statics.Byte(entry) == 0)
        {
            return false;
        }

        return registers.Byte(PlayerCombatOffsets.EffectHitCounts + arm) < (statics.Byte(entry + 1) & 3);
    }

    /// <summary>The first weapon station whose class is a GUN (guided bit clear, <c>image@0x0FA2A..0x0FA46</c>), or null.</summary>
    private static int? GunStation(CombatRegisters registers, ICombatStaticData statics)
    {
        for (int station = 0; station < 3; station++)
        {
            ushort weaponClass = registers.Word(PlayerCombatOffsets.RouletteWeaponClass + (station * 2));
            if (weaponClass != 0 && (statics.Byte(weaponClass + 0x24) & WeaponFireScheduler.GuidedBit) == 0)
            {
                return station;
            }
        }

        return null;
    }

    /// <summary>
    /// After a GUNS DAMAGED arm (<c>image@0x0FA21..0x0FA96</c>) halved or wiped a station's ammunition word, the real
    /// magazines follow it (the word is otherwise overwritten from them every step — precision inside, integer outside).
    /// </summary>
    private void ReadBackMagazines(CombatRegisters registers)
    {
        foreach (BatteryEntry entry in _batteries)
        {
            if (!entry.IsPlayer || entry.Synthetic)
            {
                continue;
            }

            int before = entry.Battery.TotalRounds;
            int word = registers.Word(PlayerCombatOffsets.WeaponSlotAmmo + (entry.Slot * 2));
            if (before > 0 && word < before)
            {
                entry.Battery.ScaleMagazines(word / (double)before);
            }
        }
    }

    /// <summary>
    /// A victim's meters — fresh when the pool object now carries a different engagement block or prototype (the slot
    /// was recycled for a new aircraft), so a dead pilot or a fire never passes to the next occupant.
    /// </summary>
    private AiVictimMeters AiMetersFor(ushort victim, string? basename, ushort blockRef, ushort prototype)
    {
        if (!_aiMeters.TryGetValue(victim, out AiVictimMeters? meters) || meters.BlockRef != blockRef || meters.Prototype != prototype)
        {
            meters = new AiVictimMeters(Regions.EngineCount(basename)) { BlockRef = blockRef, Prototype = prototype };
            _aiMeters[victim] = meters;
        }

        return meters;
    }

    /// <summary>
    /// The damage-smoke latch (<c>image@0x0BF55..0x0BF9D</c>): bit 3 of the block's <c>+0x0F</c> load state, set
    /// once, the smoke row attached with the variant byte drawn from the <c>Gunnery</c> stream.  Note: the
    /// variant is the emitter row's <c>+0x02</c> CLASSIFIER (<c>image@0x0B52B</c>), which only steers the row LRU;
    /// the puff kind is the row's <c>+0x01</c> = 1 (<c>image@0x0B5F7</c>, dark grey) for both variants — the damage
    /// smoke has no fire look.
    /// </summary>
    private void StartSmoke(EngagementBlockView block)
    {
        if ((block.LoadState & 0x08) != 0)
        {
            return;
        }

        Census.SmokeStarts++;
        byte variant = (_random.NextByte() & 1) == 1 ? (byte)1 : (byte)2;
        _sink.DamageSmoke(block.OwnerObjectRef, variant);
        block.LoadState = unchecked((byte)(block.LoadState | 0x08));
    }

    /// <summary>
    /// Every burning engine or tank drains a deterministic tranche of HP each step
    /// (<see cref="AiRegionLaw.BurnPercentPerSecond"/>, <c>hypothesis</c>), paid through the victim's own carry;
    /// the point that empties the byte is a kill credited to the last shooter who fed the fire.
    /// </summary>
    private void BurnTick(CombatRegisters registers, PoolArena arena, ICombatStaticData statics, int dt)
    {
        if (_aiMeters.Count == 0)
        {
            return;
        }

        double seconds = dt / TickClock.TicksPerSecond;
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            if (c.IsPlayer || !_aiMeters.TryGetValue(c.ObjectRef, out AiVictimMeters? meters) || meters.BurningSources == 0)
            {
                continue;
            }

            EngagementBlockView block = new EngagementBlockView(arena, c.EngagementBlockRef);
            ushort prototype = arena.Word(c.EngagementBlockRef);
            if (meters.BlockRef != c.EngagementBlockRef || meters.Prototype != prototype)
            {
                continue;   // the slot holds another aircraft now; its meters start fresh on its first hit
            }

            if (block.HitPoints == 0 || statics.Byte(prototype + 0x09) == 0xFF)
            {
                continue;
            }

            int q8 = AiLocationLaw.BurnQ8(statics.Byte(prototype + 0x09), meters.BurningSources, seconds, Regions);
            int carry = _carry.GetValueOrDefault(c.ObjectRef);
            int paid = GunneryDamage.Pay(ref carry, q8);
            _carry[c.ObjectRef] = carry;
            if (paid <= 0)
            {
                continue;
            }

            int remaining = Math.Max(0, block.HitPoints - paid);
            Census.BurnPointsPaid += block.HitPoints - remaining;
            Census.DamagePaid[c.ObjectRef] = Census.DamagePaid.GetValueOrDefault(c.ObjectRef) + (block.HitPoints - remaining);
            block.HitPoints = (byte)remaining;
            if (remaining == 0)
            {
                Census.Kills++;
                Census.AiBurnKills++;
                bool byPlayer = meters.LastAttacker == registers.PlayerObjectRef;
                if (byPlayer)
                {
                    Census.KillsByPlayer++;
                }

                _sink.Kill(c.ObjectRef, meters.LastAttacker, meters.LastWeaponClass, c.Position, meters.LastRolls);
            }
        }
    }

    private static bool Stamp(Dictionary<ushort, long> stamps, ushort victim, long now)
    {
        if (stamps.TryGetValue(victim, out long last) && now - last < GunneryRounds.BurstWindowTicks)
        {
            return false;
        }

        stamps[victim] = now;
        return true;
    }

    // ------------------------------------------------------------------------------------------------ mirrors

    /// <summary>
    /// Precision inside, integer outside: every known slot's ammunition word is overwritten with the real total —
    /// the player's <c>[0xED2C + 2·slot]</c> (read by the HUD, the debrief and the kernel's ammo gate
    /// <c>image@0x03443..0x03457</c>, decremented by the kernel at <c>image@0x034DE..0x03504</c>), and an AI's per-slot
    /// SHOT count, engagement block <c>+0x12 + slot</c> (<c>[0xED66 + slot]</c> in the node scratch, decremented once
    /// per AI shot at <c>image@0x083DD..0x083E3</c> and refused at 0 at <c>image@0x08182</c>/<c>0x08319</c>), as the
    /// tokens the remaining rounds are worth (one token = one window's worth of real rounds, M; above one byte 254/255 with
    /// the true parity; the earliest law saturated at 255).  The module's magazine is the authority, the byte its
    /// display/gate mirror: it reads 0 only when the battery is empty.  The
    /// player's accuracy words are the real rounds fired and hit.
    /// </summary>
    private void Mirror(MissionSession mission)
    {
        CombatRegisters registers = mission.Combat.Registers;
        PoolArena arena = mission.Combat.Arena;
        foreach (BatteryEntry entry in _batteries)
        {
            if (entry.Synthetic)
            {
                continue;
            }

            int total = entry.Battery.TotalRounds;
            if (entry.IsPlayer)
            {
                registers.SetWord(PlayerCombatOffsets.WeaponSlotAmmo + (entry.Slot * 2), (ushort)Math.Min(0xFFFF, total));
            }
            else if (arena.Covers(entry.Owner, 0x18))
            {
                CombatObjectView owner = new CombatObjectView(arena, entry.Owner);
                if (owner.CarriesEngagement && arena.Word(owner.EngagementBlockRef) == entry.Prototype)
                {
                    int tokens = total <= 0 ? 0 : (int)Math.Min(int.MaxValue / 4, Math.Ceiling(total / entry.RollsPerBurst));
                    if (tokens > 255)
                    {
                        // The byte is a mirror the kernel GATES on (0 = no ammo, image@0x08182/0x08319) and whose
                        // PARITY it reads (bit 0 = which side the shot leads from, image@0x0827D).  Above one byte (a
                        // 3× belt is up to ~450 windows), it reads 254/255 with the true count's parity: never 0
                        // while rounds remain, still alternating per shot.  The earliest law (factor null) saturated
                        // at 255.
                        tokens = AiAmmoFactorPermille is null ? 255 : 254 + (tokens & 1);
                    }

                    arena.SetByte((ushort)(owner.EngagementBlockRef + AiSlotAmmoBlockOffset + entry.Slot), (byte)tokens);
                }
            }
        }

        if (_playerKey is not null)
        {
            registers.SetWord(PlayerCombatOffsets.GunRoundsFired, unchecked((ushort)(_baseFired + _playerRealFired)));
            registers.SetWord(EngagementFireResolver.GunRoundsDgroupOffset, unchecked((ushort)(_baseHits + _playerRealHits)));
        }
    }

    // ------------------------------------------------------------------------------------------------ helpers

    /// <summary>
    /// A round's velocity at the muzzle: the gun's REAL muzzle
    /// velocity along the scattered direction PLUS the shooter's own velocity vector.
    /// </summary>
    /// <param name="direction">The scattered unit direction.</param>
    /// <param name="gun">The gun.</param>
    /// <param name="ownerVelocity">The shooter's velocity over the step, ft/s.</param>
    public static Vec3D LaunchVelocity(Vec3D direction, GunSpec gun, Vec3D ownerVelocity)
    {
        ArgumentNullException.ThrowIfNull(gun);
        return (direction * gun.MuzzleVelocityFps) + ownerVelocity;
    }

    /// <summary>The kernel's shot direction for a heading/elevation word pair — the renderer's frame forward.</summary>
    /// <param name="heading">The heading word.</param>
    /// <param name="elevation">The elevation word (a negative short is a negative angle).</param>
    public static Vec3D DirectionOf(short heading, short elevation) =>
        BodyPose.FromDegrees(Vec3D.Zero, Degrees(heading), Degrees(elevation), 0.0).Frame.Forward;

    private static double Degrees(short word) =>
        (((word % 2880) + 2880) % 2880) * CombatSceneObjects.DegreesPerUnit;

    private static BodyFrame OwnerFrame(CombatObjectView owner, ushort ownerRef, PoolArena arena) =>
        BodyPose.FromBam(
            Vec3D.Zero,
            unchecked((ushort)owner.Heading),
            unchecked((ushort)owner.Elevation),
            arena.Word((ushort)(ownerRef + 0x16))).Frame;

    /// <summary>
    /// A pose moved so a model posed at <paramref name="modelScale"/> pivots about its class's ground-contact point
    /// <c>(0, −clearance, 0)</c>: the origin goes down the body's up axis by
    /// <see cref="Model.World.ModelScale.PivotDrop"/>.
    /// </summary>
    /// <param name="pose">The object's pose (origin at its pool position).</param>
    /// <param name="modelScale">The model-scale factor.</param>
    /// <param name="groundClearanceQ8">The class record's <c>+0x2C</c> word.</param>
    public static BodyPose PivotPose(in BodyPose pose, double modelScale, int groundClearanceQ8)
    {
        if (modelScale == 1.0)
        {
            return pose;
        }

        double drop = Model.World.ModelScale.PivotDrop(modelScale, groundClearanceQ8);
        return new BodyPose(pose.Position - (pose.Frame.Up * drop), pose.Frame);
    }

    /// <summary>
    /// A pose moved DOWN the world's Y axis by <paramref name="down"/> world units (the ground-fade law's
    /// <see cref="Model.World.ModelScale.GroundShift"/>), its frame unchanged: the model still rotates about its own
    /// origin.
    /// </summary>
    /// <param name="pose">The object's pose.</param>
    /// <param name="down">The shift, world units (positive = down).</param>
    public static BodyPose GroundShiftedPose(in BodyPose pose, double down) =>
        down == 0.0 ? pose : new BodyPose(new Vec3D(pose.Position.X, pose.Position.Y - down, pose.Position.Z), pose.Frame);

    private static Vec3D Feet(CombatPosition p) => new(p.X / 256.0, p.Y / 256.0, p.Z / 256.0);

    private static Vec3D Normalize(Vec3D v)
    {
        double length = v.Length;
        return length > 0.0 ? v / length : new Vec3D(0, 0, 1);
    }

    private static double SegmentPointDistance(Vec3D a, Vec3D b, Vec3D p)
    {
        Vec3D d = b - a;
        double len2 = d.LengthSquared;
        double t = len2 > 0.0 ? Math.Clamp((p - a).Dot(d) / len2, 0.0, 1.0) : 0.0;
        return (a + (d * t) - p).Length;
    }

    /// <summary>
    /// Folds the module's whole state into a checkpoint hash — bullets, batteries, carries, latches, stamps, the
    /// stream — so a precise recording's checkpoints localise a divergence.  Called only when the module exists.
    /// </summary>
    /// <param name="hash">The checkpoint hash.</param>
    public void AppendTo(IncrementalHash hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        byte[] buffer = new byte[8];
        void Put(double value)
        {
            BitConverter.TryWriteBytes(buffer, value);
            hash.AppendData(buffer);
        }

        (ulong s0, ulong s1, ulong s2, ulong s3) = _random.State;
        Put(BitConverter.UInt64BitsToDouble(s0));
        Put(BitConverter.UInt64BitsToDouble(s1));
        Put(BitConverter.UInt64BitsToDouble(s2));
        Put(BitConverter.UInt64BitsToDouble(s3));
        Put(_random.HasSpare ? _random.Spare : double.NaN);
        Put(_bullets.Count);
        foreach (Bullet b in _bullets)
        {
            Put(b.Id);
            Put(b.Position.X);
            Put(b.Position.Y);
            Put(b.Position.Z);
            Put(b.Velocity.X);
            Put(b.Velocity.Y);
            Put(b.Velocity.Z);
            Put(b.Tick);
            Put(b.ExpiryTick);
            Put(b.Owner);
            Put(b.WeaponClassRef);
            Put(b.IsTracer ? 1 : 0);
        }

        Put(_batteries.Count);
        foreach (BatteryEntry entry in _batteries)
        {
            Put(entry.Owner);
            Put(entry.Slot);
            entry.Battery.AppendTo(Put);
        }

        foreach ((ushort victim, int carry) in _carry.OrderBy(p => p.Key))
        {
            Put(victim);
            Put(carry);
        }

        foreach ((ushort victim, long stamp) in _soundStamp.OrderBy(p => p.Key))
        {
            Put(victim);
            Put(stamp);
        }

        foreach ((ushort victim, long stamp) in _advisoryStamp.OrderBy(p => p.Key))
        {
            Put(victim);
            Put(stamp);
        }

        Put(_structuralFailed ? 1 : 0);
        Put(_playerRealFired);
        Put(_playerRealHits);

        // The located state.
        _playerMeters.AppendTo(Put);
        foreach (int v in RegionKnobs.Values)
        {
            Put(v);
        }

        foreach ((ushort victim, AiVictimMeters meters) in _aiMeters.OrderBy(p => p.Key))
        {
            Put(victim);
            meters.AppendTo(Put);
        }

        // The hit-model law and the AI ammunition factor, folded only when they are not the earliest laws, so an
        // earliest-law log's checkpoints are the hashes it recorded.
        if (HitModel != HitModelLaw.PropellersAsSurfaces)
        {
            Put(1000 + (int)HitModel);
        }

        if (AiAmmoFactorPermille is int factor)
        {
            Put(factor);
        }

        // The model scale, folded only off its default, so every earlier log's checkpoints are the hashes it
        // recorded; the ground-fade law folds in its own band, so a body-pivot log's checkpoints stay the hashes it
        // recorded and a ground-fade sortie cannot replay under the body pivot unnoticed.
        if (ModelScalePermille != Model.World.ModelScale.DefaultPermille)
        {
            Put((ModelScaleLaw == Model.World.ModelScaleLaw.GroundFade ? 3_000_000 : 2_000_000) + ModelScalePermille);
        }

        // The prop-era toughness, folded only off neutral (its own band), so every earlier log's checkpoints are the
        // hashes it recorded.
        if (PropToughnessPermille != NeutralToughnessPermille)
        {
            Put(4_000_000 + PropToughnessPermille);
        }

        // The AI-aim law, folded only when scaled (its own band), so every earlier log's checkpoints are the hashes
        // it recorded.
        if (AiAim == AiAimLaw.Scaled)
        {
            Put(6_000_000 + AiAimScaleExponentPermille);
        }
        else if (AiAim == AiAimLaw.Lead)
        {
            Put(7_000_000 + AiAimScaleExponentPermille);   // The lead law, its own band
        }

        // The two AI difficulty tables, folded only off the first ladder's frozen values (their own band), so every earlier log's
        // checkpoints are the hashes it recorded.
        if (Knobs.AiAimSigmaMilliMrad != DifficultyTable.G3eAiAimSigmaMilliMrad)
        {
            Put(8_000_000);
            foreach (int v in Knobs.AiAimSigmaMilliMrad.ToArray())
            {
                Put(v);
            }
        }

        if (Knobs.AiLeadFractionMilli != DifficultyTable.G3eAiLeadFractionMilli)
        {
            Put(8_100_000);
            foreach (int v in Knobs.AiLeadFractionMilli.ToArray())
            {
                Put(v);
            }
        }

        // The collision law, folded only under the mesh law (its own band), so every earlier log's checkpoints are
        // the hashes it recorded: the scenery switch, the remembered poses and the collisions so far.
        if (Collision == CollisionLaw.Mesh)
        {
            Put(5_000_000 + (SceneryCollisions ? 1 : 0));
            foreach ((ushort obj, CollisionMemo memo) in _lastPoses.OrderBy(p => p.Key))
            {
                Put(obj);
                Put(memo.Pose.Position.X);
                Put(memo.Pose.Position.Y);
                Put(memo.Pose.Position.Z);
                Put(memo.Pose.Frame.Forward.X);
                Put(memo.Pose.Frame.Forward.Y);
                Put(memo.Pose.Frame.Forward.Z);
                Put(memo.Pose.Frame.Up.X);
                Put(memo.Pose.Frame.Up.Y);
                Put(memo.Pose.Frame.Up.Z);
            }

            Put(_placedOverlapping.Count);
            foreach (uint key in _placedOverlapping)
            {
                Put(key);
            }

            Put(Collisions.AircraftCollisions);
            Put(Collisions.SceneryCollisions);
            Put(PlayerCollisionRef);

            // The collision-ai-ai knob, folded only when OFF (on = the default, its hashes unchanged).
            if (!AiAiCollisions)
            {
                Put(5_100_000);
                Put(Collisions.AiAiExempt);
                Put(_aiAiExemptContact.Count);
                foreach (uint key in _aiAiExemptContact)
                {
                    Put(key);
                }
            }
        }
    }
}

/// <summary>One aircraft's one weapon slot, as the module fires it.</summary>
/// <param name="Owner">The shooter's pool object.</param>
/// <param name="Prototype">Its engagement prototype (0 for the player).</param>
/// <param name="Slot">The game's weapon slot.</param>
/// <param name="IsPlayer">Whether the shooter is the player.</param>
/// <param name="Battery">The fire control.</param>
/// <param name="RollsPerBurst">M (<see cref="ReinforcementOdds"/>): the battery's real rounds per 64-tick window.</param>
/// <param name="Synthetic">True for a slot the table has no battery for (the game's own N per window, not mirrored).</param>
public sealed record BatteryEntry(
    ushort Owner, ushort Prototype, int Slot, bool IsPlayer, Battery Battery, double RollsPerBurst, bool Synthetic)
{
    /// <summary>
    /// The object the AI's engagement was attacking when its last token was fired: the engagement block's
    /// <c>+0x1B</c> acquisition target (<c>[0xED6F]</c> in the node scratch, the <c>AiShotRequest.TargetRef</c> the
    /// kernel fires at, <c>image@0x083B0</c>); 0 = none (the player's batteries, an AI without an engagement block).
    /// </summary>
    public ushort AiTarget { get; internal set; }

    /// <summary>
    /// The kernel's per-shot SPRAY offset of the last token, heading units (2880 to the turn): the <c>(sbyte)[0x0F7C
    /// + tier] × (sbyte)[0x0F77 + shot]</c> product <c>image@0x082A9..0x082BE</c> adds to the guidance heading
    /// (<see cref="GunneryModule.KernelSprayUnits"/>).  Kept on top of the ballistic lead under
    /// <see cref="AiAimLaw.Lead"/>; already inside the token's own aim under the older laws.
    /// </summary>
    public int AiSprayUnits { get; internal set; }

    /// <summary>The step (frame tick) <see cref="LeadAimPoint"/> was solved for; −1 = never.</summary>
    internal long LeadSolvedAt { get; set; } = -1;

    /// <summary>Whether the step's solve gave a usable solution.</summary>
    internal bool LeadValid { get; set; }

    /// <summary>The step's corrected aim point at the step's end, feet.</summary>
    internal Vec3D LeadAimPoint { get; set; }

    /// <summary>The target's velocity over the step, ft/s (shifts the aim point to each birth's own tick).</summary>
    internal Vec3D LeadTargetVelocity { get; set; }

    /// <summary>How the step's solve came out.</summary>
    internal AiLeadOutcome LeadOutcome { get; set; }
}

/// <summary>How an AI battery's lead solve came out (<see cref="GunneryModule.SolveAiLead"/>).</summary>
public enum AiLeadOutcome
{
    /// <summary>No engagement target, or the target is not a live candidate: the kernel's aim.</summary>
    NoTarget = 0,

    /// <summary>The round does not reach the target, or the solver did not converge: the kernel's aim.</summary>
    NoSolution = 1,

    /// <summary>The solution points too far off the kernel's own aim: the kernel's aim.</summary>
    Deviated = 2,

    /// <summary>The ballistic lead.</summary>
    Solved = 3,
}

/// <summary>One step's lead solve for an AI battery.</summary>
/// <param name="Outcome">How it came out.</param>
/// <param name="AimPoint">The corrected aim point (feet) when <see cref="AiLeadOutcome.Solved"/>.</param>
/// <param name="Solution">The solver's own answer (its best guess, also when not used).</param>
public readonly record struct AiLeadStep(AiLeadOutcome Outcome, Vec3D AimPoint, LeadSolution Solution);

/// <summary>One live bullet: world FEET, ft/s, frame-time ticks.</summary>
public sealed class Bullet
{
    /// <summary>A running id (birth order).</summary>
    public int Id { get; internal set; }

    /// <summary>Where it is at <see cref="Tick"/>, feet.</summary>
    public Vec3D Position { get; internal set; }

    /// <summary>Its velocity, ft/s.</summary>
    public Vec3D Velocity { get; internal set; }

    /// <summary>The frame-time tick its state is at (fractional while newborn).</summary>
    public double Tick { get; internal set; }

    /// <summary>The tick it expires at (the class's <c>+0x1F</c> master frames after birth).</summary>
    public long ExpiryTick { get; internal set; }

    /// <summary>The shooter.</summary>
    public ushort Owner { get; internal set; }

    /// <summary>The kernel weapon class it was fired as (its hit power and lifetime).</summary>
    public ushort WeaponClassRef { get; internal set; }

    /// <summary>The weapon slot.</summary>
    public int Slot { get; internal set; }

    /// <summary>Whether it is a tracer of its belt (a renderer property).</summary>
    public bool IsTracer { get; internal set; }

    /// <summary>Its drag constant, per foot at sea level.</summary>
    public double DragPerFoot { get; internal set; }

    /// <summary>M of the battery that fired it.</summary>
    public double RollsPerBurst { get; internal set; }
}

/// <summary>One spark (the <c>explosio</c> fork-0 flash).</summary>
/// <param name="X">World X, feet.</param>
/// <param name="Y">World Y.</param>
/// <param name="Z">World Z.</param>
/// <param name="BornTick">The tick it was lit at.</param>
/// <param name="Sequence">The debris ring's orientation seed.</param>
/// <param name="Ground">A ground strike.</param>
/// <param name="Victim">The struck object, 0 for the ground.</param>
/// <param name="Scale">The draw scale override: 0 = the full flash (a tracer's hit), 0.5 = half (an ordinary round, the ground).</param>
public readonly record struct Spark(double X, double Y, double Z, long BornTick, byte Sequence, bool Ground, ushort Victim, double Scale)
{
    /// <summary>The flash's age on the effect clock.</summary>
    /// <param name="nowTick">The current frame time.</param>
    public int AgeAt(long nowTick) => (int)Math.Clamp(nowTick - BornTick, 0, GunneryModule.SparkTicks);
}

/// <summary>One scoring bullet, for the census and the location table.</summary>
/// <param name="Tick">When.</param>
/// <param name="Owner">The shooter.</param>
/// <param name="Victim">The struck object.</param>
/// <param name="VictimClass">Its class record.</param>
/// <param name="Polygon">The record index of the polygon hit (<see cref="MeshCrossing.PolygonIndex"/>).</param>
/// <param name="ModelPoint">The hit point in the victim's model space.</param>
/// <param name="WorldPoint">The hit point in the world, feet.</param>
/// <param name="Grazed">A capsule graze rather than a crossing.</param>
/// <param name="Tracer">Whether the bullet was a tracer.</param>
/// <param name="Paid">Whole points this bullet paid.</param>
/// <param name="Kill">Whether it was the killing bullet.</param>
/// <param name="Subsystem">the region it struck (<see cref="HitRegionTable.Classify"/>).</param>
/// <param name="Engine">which engine, for <see cref="HitSubsystem.Engine"/>; -1 otherwise.</param>
/// <param name="EntrySubsystem">the entry point's subsystem (= <paramref name="Subsystem"/> before the critical-path
/// law).</param>
/// <param name="PathLengthFeet">the path inside the aircraft, feet (0 before the critical-path law, or for a
/// graze).</param>
public readonly record struct GunneryHitRecord(
    long Tick, ushort Owner, ushort Victim, ushort VictimClass, int Polygon, Vec3D ModelPoint, Vec3D WorldPoint,
    bool Grazed, bool Tracer, int Paid, bool Kill, HitSubsystem Subsystem = HitSubsystem.Fuselage, int Engine = -1,
    HitSubsystem EntrySubsystem = HitSubsystem.Fuselage, double PathLengthFeet = 0.0);

/// <summary>Precise gunnery — what the module did.</summary>
public sealed class PreciseGunneryCensus
{
    /// <summary>AI batteries installed (real table batteries; a recycled pool object counts again).</summary>
    public long AiBatteriesInstalled { get; internal set; }

    /// <summary>The rounds they were installed with (real belts × the AI ammunition factor).</summary>
    public long AiRoundsInstalled { get; internal set; }

    /// <summary>Rounds the AI's real batteries have fired.</summary>
    public long AiRoundsFired { get; internal set; }

    /// <summary>AI rounds born while the battery's engagement was attacking the player (every law).</summary>
    public long AiRoundsAtPlayer { get; internal set; }

    /// <summary>AI rounds born while the battery's engagement was attacking another (non-player) object.</summary>
    public long AiRoundsAtAi { get; internal set; }

    /// <summary>AI rounds born with no engagement target (no block, or <c>+0x1B</c> = 0).</summary>
    public long AiRoundsNoTarget { get; internal set; }

    /// <summary>AI tokens whose heading carried a non-zero kernel spray offset (<c>image@0x0829D</c>).</summary>
    public long AiSprayTokens { get; internal set; }

    /// <summary>Lead law — AI rounds born along the ballistic lead.</summary>
    public long AiLeadRounds { get; internal set; }

    /// <summary>Lead law — AI rounds born along the kernel's aim: no target, or the target is not a
    /// candidate.</summary>
    public long AiLeadNoTarget { get; internal set; }

    /// <summary>Lead law — AI rounds born along the kernel's aim: the solver did not converge or
    /// reach.</summary>
    public long AiLeadNoSolution { get; internal set; }

    /// <summary>
    /// Lead law — of <see cref="AiLeadRounds"/>, the rounds born under a PARTIAL lead fraction (0 &lt; λ &lt;
    /// 1): mixed with the kernel's aim (<see cref="GunneryModule.MixLead"/>).
    /// </summary>
    public long AiLeadPartial { get; internal set; }

    /// <summary>Lead law — solves rejected for pointing more than
    /// <see cref="GunneryModule.LeadMaxDeviationDegrees"/> off the kernel's aim.</summary>
    public long AiLeadDeviated { get; internal set; }

    /// <summary>New spawn-table shots seen (burst tokens, every class).</summary>
    public long TokensSeen { get; internal set; }

    /// <summary>Gun tokens the player's trigger produced.</summary>
    public long TokensByPlayer { get; internal set; }

    /// <summary>Gun tokens retired once read (<c>combat_spawn_depart</c>).</summary>
    public long TokensRetired { get; internal set; }

    /// <summary>Tokens of guided classes (left to the kernel).</summary>
    public long GuidedTokens { get; internal set; }

    /// <summary>Gun tokens with no table battery (the game's own rate was used).</summary>
    public long UnmappedTokens { get; internal set; }

    /// <summary>Rounds born.</summary>
    public long RoundsBorn { get; internal set; }

    /// <summary>Of <see cref="RoundsBorn"/>, the census instrument's
    /// (<see cref="GunneryModule.Instrument"/>).</summary>
    public long InstrumentRoundsBorn { get; internal set; }

    /// <summary>Tracer rounds born.</summary>
    public long TracersBorn { get; internal set; }

    /// <summary>Rounds in the air after the last step.</summary>
    public int Flying { get; internal set; }

    /// <summary>Rounds that timed out.</summary>
    public long RoundsExpired { get; internal set; }

    /// <summary>Rounds that reached the ground plane.</summary>
    public long RoundsGround { get; internal set; }

    /// <summary>Rounds dropped for the live cap.</summary>
    public long RoundsDropped { get; internal set; }

    /// <summary>Rounds that crossed a model.</summary>
    public long Hits { get; internal set; }

    /// <summary>…of them by the player.</summary>
    public long HitsByPlayer { get; internal set; }

    /// <summary>…of them on the player.</summary>
    public long HitsOnPlayer { get; internal set; }

    /// <summary>…of them capsule grazes.</summary>
    public long Grazes { get; internal set; }

    /// <summary>Hits that dealt no damage (a sentinel prototype, a dead victim, a gate).</summary>
    public long NoDamage { get; internal set; }

    /// <summary>VM mode-4 reactions raised.</summary>
    public long EngagementReactions { get; internal set; }

    /// <summary>Reinforcement-on-contact rolls made (player hits).</summary>
    public long ReinforcementRolls { get; internal set; }

    /// <summary>Damage smokes started.</summary>
    public long SmokeStarts { get; internal set; }

    /// <summary>Kills by bullets.</summary>
    public long Kills { get; internal set; }

    /// <summary>…of them by the player.</summary>
    public long KillsByPlayer { get; internal set; }

    /// <summary>The player's structural failures (arm 23).</summary>
    public long PlayerStructuralFailures { get; internal set; }

    /// <summary>Hits per struck object.</summary>
    public Dictionary<ushort, int> HitsPerVictim { get; } = [];

    /// <summary>Whole points paid per struck object.</summary>
    public Dictionary<ushort, int> DamagePaid { get; } = [];

    /// <summary>Hits by subsystem, every victim (indexed by <see cref="HitSubsystem"/>).</summary>
    public long[] HitsBySubsystem { get; } = new long[HitRegionTable.SubsystemCount];

    /// <summary>The player's hits by the subsystem they struck.</summary>
    public long[] PlayerHitsBySubsystem { get; } = new long[HitRegionTable.SubsystemCount];

    /// <summary>Hits ON the player by the subsystem they struck.</summary>
    public long[] HitsOnPlayerBySubsystem { get; } = new long[HitRegionTable.SubsystemCount];

    /// <summary>Hits by subsystem per struck object.</summary>
    public Dictionary<ushort, int[]> HitsBySubsystemPerVictim { get; } = [];

    /// <summary>Every arm the location law dispatched on the player, in order (tick, arm; -1 = pilot
    /// killed).</summary>
    public List<(long Tick, int Arm)> PlayerArmsFired { get; } = [];

    /// <summary>Ladder stages whose arm the aircraft's table refused (weight 0 or budget spent).</summary>
    public long PlayerArmsSkipped { get; internal set; }

    /// <summary>The player's pilot killed by a located hit.</summary>
    public long PlayerPilotKills { get; internal set; }

    /// <summary>AI victims killed through the cockpit.</summary>
    public long AiPilotKills { get; internal set; }

    /// <summary>AI victims killed by their last engine going out.</summary>
    public long AiEngineKills { get; internal set; }

    /// <summary>AI victims finished by a fire's drain.</summary>
    public long AiBurnKills { get; internal set; }

    /// <summary>Engines or tanks set burning.</summary>
    public long AiBurningStarts { get; internal set; }

    /// <summary>HP the fires drained.</summary>
    public long BurnPointsPaid { get; internal set; }

    /// <summary>critical-path hits counted (true crossings and grazes; under that law only).</summary>
    public long PathHits { get; internal set; }

    /// <summary>Of <see cref="PathHits"/>, the grazes (no path inside).</summary>
    public long PathGrazes { get; internal set; }

    /// <summary>Of the true crossings, those whose exit was found within the step (the rest ended the step
    /// inside).</summary>
    public long PathExits { get; internal set; }

    /// <summary>The summed path length inside over the true crossings, feet.</summary>
    public double PathFeet { get; internal set; }

    /// <summary>The longest path inside, feet.</summary>
    public double PathFeetMax { get; internal set; }

    /// <summary>Hits whose damaged subsystem lies deeper than (is more critical than) the entry's.</summary>
    public long PathDeeper { get; internal set; }

    /// <summary>critical-path hits by their ENTRY subsystem (the damaged one is
    /// <see cref="HitsBySubsystem"/>).</summary>
    public long[] EntryBySubsystem { get; } = new long[HitRegionTable.SubsystemCount];

    /// <summary>The mean path inside over the true crossings, feet (0 when none).</summary>
    public double PathFeetMean => PathHits - PathGrazes > 0 ? PathFeet / (PathHits - PathGrazes) : 0.0;

    /// <summary>The share of critical-path hits that reached a deeper subsystem than the entry, 0..1.</summary>
    public double PathDeeperShare => PathHits > 0 ? PathDeeper / (double)PathHits : 0.0;

    /// <summary>Counts one critical-path hit.</summary>
    internal void CountPath(in InsidePath path, in PathClassification located)
    {
        PathHits++;
        EntryBySubsystem[(int)located.Entry]++;
        if (located.Deeper)
        {
            PathDeeper++;
        }

        if (path.Grazed)
        {
            PathGrazes++;
            return;
        }

        if (path.Exited)
        {
            PathExits++;
        }

        PathFeet += path.LengthWorld;
        PathFeetMax = Math.Max(PathFeetMax, path.LengthWorld);
    }

    /// <summary>Counts one located hit.</summary>
    /// <param name="victim">The struck object.</param>
    /// <param name="subsystem">Where.</param>
    /// <param name="byPlayer">The player fired it.</param>
    /// <param name="onPlayer">It struck the player.</param>
    internal void CountLocated(ushort victim, HitSubsystem subsystem, bool byPlayer, bool onPlayer)
    {
        int i = (int)subsystem;
        HitsBySubsystem[i]++;
        if (byPlayer)
        {
            PlayerHitsBySubsystem[i]++;
        }

        if (onPlayer)
        {
            HitsOnPlayerBySubsystem[i]++;
        }

        if (!HitsBySubsystemPerVictim.TryGetValue(victim, out int[]? row))
        {
            row = new int[HitRegionTable.SubsystemCount];
            HitsBySubsystemPerVictim[victim] = row;
        }

        row[i]++;
    }
}
